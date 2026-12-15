/* main.cpp — GhostDeck firmware entry point for the WT32-SC01 Plus.
 *
 * Boot flow:
 *   hal_init() -> load WiFi creds from NVS
 *     - creds present  -> connect (blocking, timeout) -> deck_init()
 *     - no creds       -> on-device WiFi setup screen -> deck_init()
 *   loop(): lv_timer_handler() + deck_loop()
 *
 * Reconfigure WiFi later: tap "WiFi Setup" on the deck's Stato page, or the
 * "WiFi Setup" button on the connecting screen. */

#include <Arduino.h>
#include <WiFi.h>
#include "config.h"
#include "hal.h"
#include "wifi_prov.h"
#include "agent_discover.h"
#include "pairing.h"
#include "deck.h"
#include "splash.h"

static const int BOOT_BTN_PIN = 0; /* WT32-SC01 Plus BOOT button */

enum Mode { MODE_BOOT, MODE_WIFI_SETUP, MODE_CONNECTING, MODE_AGENT_MISSING, MODE_PAIRING, MODE_DECK };
static Mode g_mode = MODE_BOOT;

/* ------------------------------------------------------------------ */
/* WiFi setup screen callbacks                                         */
/* ------------------------------------------------------------------ */

static char g_ssid[64]  = {0};
static char g_pass[128] = {0};
static uint32_t g_attempt_ms = 0;
static lv_obj_t* g_conn_scr = nullptr;
static lv_obj_t* g_conn_lbl = nullptr;
static lv_obj_t* g_conn_btn_lbl = nullptr;

static void start_deck(); /* forward: used by the retry button callback */

static void conn_setup_click(lv_event_t* e) {
    (void)e;
    if (g_mode == MODE_AGENT_MISSING) start_deck();   /* "Riprova" button */
    else g_deck_reconfig_wifi = true;                 /* "WiFi Setup" button */
}

/* "Connecting..." screen with non-blocking retries (see loop()). Saved
 * credentials are never abandoned: only the user can reopen WiFi setup. */
static void start_connecting() {
    g_mode = MODE_CONNECTING;
    if (!g_conn_scr) {
        g_conn_scr = lv_obj_create(NULL);
        lv_obj_set_style_bg_color(g_conn_scr, lv_color_hex(0x0f172a), LV_PART_MAIN);
        g_conn_lbl = lv_label_create(g_conn_scr);
        lv_label_set_text_fmt(g_conn_lbl, "Connessione a %s...", g_ssid);
        lv_obj_set_style_text_color(g_conn_lbl, lv_color_hex(0xe2e8f0), LV_PART_MAIN);
        lv_obj_align(g_conn_lbl, LV_ALIGN_CENTER, 0, -30);
        lv_obj_t* b = lv_button_create(g_conn_scr);
        lv_obj_align(b, LV_ALIGN_CENTER, 0, 40);
        g_conn_btn_lbl = lv_label_create(b);
        lv_label_set_text(g_conn_btn_lbl, "WiFi Setup");
        lv_obj_add_event_cb(b, conn_setup_click, LV_EVENT_CLICKED, NULL);
    } else {
        lv_label_set_text_fmt(g_conn_lbl, "Connessione a %s...", g_ssid);
        lv_label_set_text(g_conn_btn_lbl, "WiFi Setup");
    }
    lv_screen_load(g_conn_scr);
    wifi_begin_connect(g_ssid, g_pass);
    g_attempt_ms = millis();
}

/* WiFi is up: find the agent (UDP discovery, NVS cache as fallback) and start
 * the deck. On total failure show a retry screen instead of the deck. */
/* manual = the user asked for it (Associa button): do not jump back to the deck
 * on our own for a couple of minutes, the same time the PIN stays valid. */
static uint32_t s_manual_until = 0;

static void start_pairing(bool manual) {
    s_manual_until = manual ? millis() + 120000 : 0;
    g_mode = MODE_PAIRING;
    pairing_show([]() { g_deck_reconfig_wifi = true; });
}

static void start_deck() {
    Serial.println("[main] discovering GhostDeck agent...");
    /* load the pairing and cached endpoint first: discovery needs the device id */
    bool cached = agent_creds_load();
    bool found  = agent_discover(3000);
    if (!found && g_agent_unknown) {
        /* an agent answers but does not know this deck (another account, or revoked) */
        Serial.println("[main] agent does not know this deck: asking for the PIN");
        start_pairing(false);
        return;
    }
    if (!found && !cached) {
        Serial.println("[main] agent not found (no reply, no cached credentials)");
        g_mode = MODE_AGENT_MISSING;
        if (g_conn_lbl) lv_label_set_text(g_conn_lbl,
            "Agent GhostDeck non trovato.\nAvvia il PC con GhostDeck Agent, poi riprova.");
        if (g_conn_btn_lbl) lv_label_set_text(g_conn_btn_lbl, "Riprova");
        if (g_conn_scr) lv_screen_load(g_conn_scr);
        return;
    }
    Serial.printf("[main] agent endpoint: %s:%u\n", g_agent_host, (unsigned)g_agent_port);
    if (!agent_paired()) {
        Serial.println("[main] deck not paired: asking for the PIN");
        start_pairing(false);
        return;
    }
    g_mode = MODE_DECK;
    deck_init();
}

static void wifi_setup_done(bool ok, void* user) {
    (void)user;
    if (ok) {
        Serial.println("[main] WiFi connected, starting deck");
        start_deck();
    } else {
        Serial.println("[main] WiFi setup cancelled");
        if (wifi_creds_load(g_ssid, sizeof(g_ssid), g_pass, sizeof(g_pass)) && g_ssid[0]) {
            if (g_conn_scr) { lv_obj_delete(g_conn_scr); g_conn_scr = nullptr; }
            start_connecting();
        } else {
            wifi_setup_build(wifi_setup_done, NULL);
        }
    }
}

static void start_wifi_setup() {
    g_mode = MODE_WIFI_SETUP;
    if (!wifi_is_connected()) WiFi.disconnect();  /* a pending connect breaks scan */
    deck_overlay_visible(false);
    wifi_setup_build(wifi_setup_done, NULL);
}

/* Tear the deck down and reopen WiFi provisioning (Stato page / BOOT hold). */
static void reconfigure_wifi() {
    Serial.println("[main] reconfiguring WiFi");
    deck_deinit();
    start_wifi_setup();
}

/* ------------------------------------------------------------------ */
/* NOTE: no BOOT-button (GPIO 0) long-press detection.                */
/*                                                                     */
/* GPIO 0 is shared between the BOOT button (to GND) and the LCD's RS */
/* (D/C) line, which the LCD_CAM peripheral drives. When the bus is   */
/* idle RS sits LOW, so gpio_get_level(0) reads 0 whether or not the  */
/* button is pressed — a level check cannot tell them apart, and any  */
/* "hold BOOT" logic false-triggers ~2 s after every boot (this was   */
/* the bug that kept reopening WiFi setup and killing the initial     */
/* connect via WiFi.disconnect()). Reconfigure WiFi with the "WiFi    */
/* Setup" button on the connecting screen / Stato page instead.       */
/* ------------------------------------------------------------------ */

/* ------------------------------------------------------------------ */
/* Setup                                                               */
/* ------------------------------------------------------------------ */

void setup() {
    Serial.begin(115200);
    delay(200);
    Serial.println("\n[main] GhostDeck firmware booting");

    hal_init();

    /* Splash screen (~2 s) while WiFi/deck come up. writePixels ends with the
     * data phase so RS (GPIO0) is left HIGH, same as a normal flush. */
    lcd->startWrite();
    lcd->setAddrWindow(0, 0, SPLASH_W, SPLASH_H);
    lcd->writePixels(splash_img, (int32_t)(SPLASH_W * SPLASH_H), true);
    lcd->endWrite();
    delay(2000);

    if (wifi_creds_load(g_ssid, sizeof(g_ssid), g_pass, sizeof(g_pass)) && g_ssid[0]) {
        Serial.printf("[main] connecting to saved SSID '%s'\n", g_ssid);
        start_connecting();
    } else {
        Serial.println("[main] no stored credentials, opening setup screen");
        start_wifi_setup();
    }
}

/* Turn the backlight off when the agent has been gone for a while. The WiFi
 * setup screen never goes dark; a touch keeps any screen on for a while. */
static void update_screen() {
    static uint32_t last_online = millis();
    static uint32_t wake_until  = 0;
    uint32_t now = millis();

    /* setup and pairing screens never go dark */
    if (g_mode == MODE_WIFI_SETUP || g_mode == MODE_PAIRING || (g_mode == MODE_DECK && deck_online())) last_online = now;
    if (hal_take_touch()) wake_until = now + SCREEN_WAKE_MS;

    hal_screen_set(now - last_online < SCREEN_OFF_AFTER_MS || (int32_t)(wake_until - now) > 0);
}

/* Without cached credentials nothing else retries: do it here, so the deck
 * comes back by itself when the PC is switched on. */
static void retry_missing_agent() {
    static uint32_t last_try = 0;
    if (millis() - last_try < AGENT_RETRY_MS) return;
    last_try = millis();
    if (agent_discover(1500)) start_deck();
}

static void handle_pairing() {
    char pin[8];
    if (!pairing_take_pin(pin)) return;
    pairing_set_status("Verifica in corso...");
    PairResult r = agent_pair(pin);
    if (r == PAIR_UNREACHABLE && agent_discover(2000)) r = agent_pair(pin);  /* the PC may have a new IP */
    if (r == PAIR_OK) {
        g_mode = MODE_DECK;
        deck_init();
    } else if (r == PAIR_BAD_PIN) {
        pairing_set_status("PIN errato o scaduto");
    } else {
        pairing_set_status("PC non raggiungibile");
    }
}

/* While the PIN screen is up, keep looking for an agent that knows this deck:
 * after a reboot, or when the Windows account on the PC changes back. */
static void rejoin_known_agent() {
    static uint32_t last_try = 0;
    if ((int32_t)(s_manual_until - millis()) > 0 || !pairing_idle()) return;
    if (millis() - last_try < 10000) return;
    last_try = millis();
    if (agent_discover(1000)) {
        Serial.println("[main] a known agent is back: leaving the PIN screen");
        g_mode = MODE_DECK;
        deck_init();
    }
}

void loop() {
    if (g_mode == MODE_DECK && g_deck_unpaired) {
        /* The agent answering now rejected our token. Not necessarily revoked: it can
         * be another Windows account. Nothing is deleted; discover again, which picks
         * the right pairing or asks for a PIN. */
        g_deck_unpaired = false;
        static uint32_t last_reauth = 0;
        bool again = millis() - last_reauth < 30000;
        last_reauth = millis();
        deck_deinit();
        if (again) start_pairing(false); else start_deck();
    }
    if (g_mode == MODE_DECK && g_deck_repair) {
        g_deck_repair = false;
        deck_deinit();
        start_pairing(true);
    }

    if (g_deck_reconfig_wifi) {
        g_deck_reconfig_wifi = false;
        reconfigure_wifi();
    }

    lv_timer_handler();

    if (g_mode == MODE_CONNECTING) {
        if (wifi_is_connected()) {
            Serial.println("[main] WiFi connected");
            start_deck();
        } else if (millis() - g_attempt_ms > WIFI_CONNECT_TIMEOUT_MS) {
            Serial.printf("[main] retry (status=%d)\n", (int)WiFi.status());
            WiFi.disconnect();
            delay(100);
            wifi_begin_connect(g_ssid, g_pass);
            g_attempt_ms = millis();
        }
    }

    if (g_mode == MODE_DECK) deck_loop();
    if (g_mode == MODE_AGENT_MISSING) retry_missing_agent();
    if (g_mode == MODE_PAIRING) { handle_pairing(); rejoin_known_agent(); }

    update_screen();

    delay(5);
}
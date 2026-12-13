/* wifi.cpp — WiFi credentials (NVS) + on-device provisioning screen.
 *
 * Two-screen provisioning flow:
 *   Screen 1: scan for networks and pick one from the list.
 *   Screen 2: enter the password for the selected network, then connect.
 * Credentials are saved to NVS so subsequent boots connect automatically.
 * Reconfigure later via the Stato page button / BOOT long-press (main.cpp). */

#include "wifi_prov.h"
#include "config.h"

#include <WiFi.h>
#include <Preferences.h>
#include <nvs_flash.h>
#include <string.h>
#include <stdlib.h>
#include <stdio.h>
#include <stdint.h>

/* ---------------------------------------------------------------------------
 * Credential storage (NVS namespace "ghostwifi"). */
static Preferences s_prefs;

/* Make sure the NVS partition is initialised before any Preferences use.
 * Arduino's WiFi stack normally does this, but being explicit guarantees the
 * partition exists even if something else consumed it first; on a corrupted /
 * version-mismatched partition we erase and retry once. */
static bool wifi_nvs_ensure() {
  esp_err_t err = nvs_flash_init();
  if (err == ESP_ERR_NVS_NO_FREE_PAGES || err == ESP_ERR_NVS_NEW_VERSION_FOUND) {
    Serial.println("[wifi] NVS partition corrupt, erasing...");
    nvs_flash_erase();
    err = nvs_flash_init();
  }
  if (err != ESP_OK) {
    Serial.printf("[wifi] nvs_flash_init failed: %s\n", esp_err_to_name(err));
    return false;
  }
  return true;
}

bool wifi_creds_load(char* ssid, size_t ssid_sz, char* pass, size_t pass_sz) {
  if (!wifi_nvs_ensure()) return false;
  if (!s_prefs.begin(WIFI_NVS_NAMESPACE, true)) {  /* read-only */
    Serial.println("[wifi] NVS open (read) failed");
    return false;
  }
  bool has = s_prefs.isKey(WIFI_NVS_SSID);
  if (has) {
    String s = s_prefs.getString(WIFI_NVS_SSID, "");
    String p = s_prefs.getString(WIFI_NVS_PASS, "");
    strncpy(ssid, s.c_str(), ssid_sz - 1); ssid[ssid_sz - 1] = 0;
    strncpy(pass, p.c_str(), pass_sz - 1); pass[pass_sz - 1] = 0;
    Serial.printf("[wifi] creds loaded: ssid=%s\n", ssid);
  } else {
    Serial.println("[wifi] no creds in NVS");
  }
  s_prefs.end();
  return has;
}

void wifi_creds_save(const char* ssid, const char* pass) {
  if (!wifi_nvs_ensure()) return;
  if (!s_prefs.begin(WIFI_NVS_NAMESPACE, false)) {
    Serial.println("[wifi] NVS open (write) failed");
    return;
  }
  size_t n1 = s_prefs.putString(WIFI_NVS_SSID, ssid);
  size_t n2 = s_prefs.putString(WIFI_NVS_PASS, pass);
  s_prefs.end();
  Serial.printf("[wifi] creds saved: ssid=%s (%u+%u bytes)\n", ssid,
                (unsigned)n1, (unsigned)n2);
}

/* ---------------------------------------------------------------------------
 * Connection primitives. */
bool wifi_is_connected(void) { return WiFi.status() == WL_CONNECTED; }

void wifi_begin_connect(const char* ssid, const char* pass) {
  WiFi.mode(WIFI_STA);
  WiFi.setSleep(false);  /* modem sleep adds 100-300 ms latency */
  WiFi.setScanMethod(WIFI_ALL_CHANNEL_SCAN);       /* mesh / multi-AP: */
  WiFi.setSortMethod(WIFI_CONNECT_AP_BY_SIGNAL);   /* pick the best one */
  WiFi.setAutoReconnect(true);
  WiFi.begin(ssid, pass);
}

bool wifi_wait_connected(uint32_t timeout_ms) {
  uint32_t start = millis();
  while (WiFi.status() != WL_CONNECTED && (millis() - start) < timeout_ms) {
    delay(100);  /* yields + feeds the task watchdog */
  }
  return WiFi.status() == WL_CONNECTED;
}

/* ---------------------------------------------------------------------------
 * Provisioning state (single instance, file-static).
 *
 * Screen 1 (s_scr_list): scan button + scrollable network list + status.
 * Screen 2 (s_scr_pass): SSID label + password textarea + keyboard + buttons.
 * Screen 2 is built on demand when a network is tapped and torn down on Back,
 * so only one on-screen keyboard exists at a time. */
static lv_obj_t* s_scr_list     = nullptr;
static lv_obj_t* s_list         = nullptr;
static lv_obj_t* s_status       = nullptr;

static lv_obj_t* s_scr_pass     = nullptr;
static lv_obj_t* s_ssid_label   = nullptr;
static lv_obj_t* s_pass_ta      = nullptr;
static lv_obj_t* s_pass_status  = nullptr;
static lv_obj_t* s_kb           = nullptr;

static wifi_done_cb_t s_done_cb   = nullptr;
static void*          s_done_user = nullptr;

static char s_selected_ssid[33] = "";
static int  s_kb_mode = 0;

static char s_scan_ssids[WIFI_SCAN_MAX][33];
static int  s_scan_rssi[WIFI_SCAN_MAX];
static int  s_scan_count = 0;

static void set_status(const char* txt) {
  if (s_status) {
    lv_label_set_text(s_status, txt);
    lv_refr_now(NULL);  /* force an immediate redraw before any blocking call */
  }
}

static void set_pass_status(const char* txt) {
  if (s_pass_status) {
    lv_label_set_text(s_pass_status, txt);
    lv_refr_now(NULL);
  }
}

/* ---- keyboard mode cycle -------------------------------------------------- */
static void apply_kb_mode(void) {
  if (!s_kb) return;
  static const lv_keyboard_mode_t modes[] = {
    LV_KEYBOARD_MODE_TEXT_LOWER,
    LV_KEYBOARD_MODE_TEXT_UPPER,
    LV_KEYBOARD_MODE_SPECIAL,
    LV_KEYBOARD_MODE_NUMBER,
  };
  lv_keyboard_set_mode(s_kb, modes[s_kb_mode & 3]);
}

static void on_kbmode_click(lv_event_t* e) {
  (void)e;
  s_kb_mode = (s_kb_mode + 1) & 3;
  apply_kb_mode();
}

/* ---- screen 2 (password) -------------------------------------------------- */
static void build_password_screen(void);

/* ---- list button click: pick the tapped network, open the password screen - */
static void on_net_click(lv_event_t* e) {
  int idx = (int)(intptr_t)lv_event_get_user_data(e);
  if (idx < 0 || idx >= s_scan_count) return;
  strncpy(s_selected_ssid, s_scan_ssids[idx], sizeof(s_selected_ssid) - 1);
  s_selected_ssid[sizeof(s_selected_ssid) - 1] = 0;
  build_password_screen();
}

/* ---- scan button: blocking scan, then repopulate the list ---------------- */
static void on_scan_click(lv_event_t* e) {
  (void)e;
  set_status("Scanning...");
  int n = WiFi.scanNetworks();
  if (n < 0) n = 0;
  if (n > WIFI_SCAN_MAX) n = WIFI_SCAN_MAX;
  s_scan_count = n;
  for (int i = 0; i < n; ++i) {
    String s = WiFi.SSID(i);
    strncpy(s_scan_ssids[i], s.c_str(), 32);
    s_scan_ssids[i][32] = 0;
    s_scan_rssi[i] = WiFi.RSSI(i);
  }
  /* Rebuild the list. */
  if (s_list) {
    lv_obj_clean(s_list);
    for (int i = 0; i < n; ++i) {
      char label[48];
      snprintf(label, sizeof(label), "%s  (%d dBm)", s_scan_ssids[i], s_scan_rssi[i]);
      lv_obj_t* btn = lv_button_create(s_list);
      lv_obj_set_width(btn, LV_PCT(100));
      lv_obj_set_height(btn, 36);
      lv_obj_t* lbl = lv_label_create(btn);
      lv_label_set_text_fmt(lbl, LV_SYMBOL_WIFI "  %s", label);
      lv_obj_center(lbl);
      lv_obj_add_event_cb(btn, on_net_click, LV_EVENT_CLICKED, (void*)(intptr_t)i);
    }
  }
  char st[48];
  snprintf(st, sizeof(st), "%d network(s) found", n);
  set_status(st);
}

/* ---- back button: tear down screen 2, return to the network list ---------- */
static void on_back_click(lv_event_t* e) {
  (void)e;
  /* auto_del=true deletes the previously-active screen (screen 2). */
  lv_screen_load_anim(s_scr_list, LV_SCREEN_LOAD_ANIM_MOVE_RIGHT, ANIM_MS, 0, true);
  s_scr_pass    = nullptr;
  s_ssid_label  = nullptr;
  s_pass_ta     = nullptr;
  s_pass_status = nullptr;
  s_kb          = nullptr;
}

/* ---- connect button: save creds, connect, report -------------------------- */
static void on_connect_click(lv_event_t* e) {
  (void)e;
  if (s_selected_ssid[0] == 0) {
    set_pass_status("Pick a network first");
    return;
  }
  char pass[64] = "";
  if (s_pass_ta) {
    strncpy(pass, lv_textarea_get_text(s_pass_ta), sizeof(pass) - 1);
  }
  char st[80];
  snprintf(st, sizeof(st), "Connecting to %s...", s_selected_ssid);
  set_pass_status(st);

  wifi_begin_connect(s_selected_ssid, pass);
  bool ok = wifi_wait_connected(WIFI_CONNECT_TIMEOUT_MS);
  if (ok) {
    wifi_creds_save(s_selected_ssid, pass);  /* only known-good creds */
    snprintf(st, sizeof(st), "Connected! %s", WiFi.localIP().toString().c_str());
    set_pass_status(st);
    delay(600);  /* let the user see the confirmation */
    if (s_done_cb) s_done_cb(true, s_done_user);
  } else {
    set_pass_status("Connection failed — retry or go back");
  }
}

/* ---- cancel button (only when reconfiguring with existing credentials) ---- */
static void on_cancel_click(lv_event_t* e) {
  (void)e;
  if (s_done_cb) s_done_cb(false, s_done_user);
}

/* ---------------------------------------------------------------------------
 * Build screen 2 (password entry) and slide it in over the network list. */
static void build_password_screen(void) {
  s_scr_pass = lv_obj_create(NULL);
  lv_obj_set_size(s_scr_pass, SCREEN_W, SCREEN_H);
  lv_obj_set_style_bg_color(s_scr_pass, lv_color_hex(0x0f172a), LV_PART_MAIN);

  /* Selected SSID, prominent at the top. */
  s_ssid_label = lv_label_create(s_scr_pass);
  lv_label_set_text_fmt(s_ssid_label, LV_SYMBOL_WIFI "  %s", s_selected_ssid);
  lv_obj_set_style_text_color(s_ssid_label, lv_color_hex(0xe2e8f0), LV_PART_MAIN);
  lv_obj_set_style_text_font(s_ssid_label, &lv_font_montserrat_20, LV_PART_MAIN);
  lv_obj_align(s_ssid_label, LV_ALIGN_TOP_MID, 0, 12);

  /* Password textarea. */
  s_pass_ta = lv_textarea_create(s_scr_pass);
  lv_obj_set_size(s_pass_ta, LV_PCT(88), 40);
  lv_textarea_set_placeholder_text(s_pass_ta, "password");
  lv_textarea_set_one_line(s_pass_ta, true);
  lv_obj_align(s_pass_ta, LV_ALIGN_TOP_MID, 0, 52);

  /* Button row: Back / keyboard-mode / Connect. */
  lv_obj_t* row = lv_obj_create(s_scr_pass);
  lv_obj_set_size(row, LV_PCT(88), 44);
  lv_obj_set_style_bg_opa(row, LV_OPA_TRANSP, LV_PART_MAIN);
  lv_obj_set_style_border_width(row, 0, LV_PART_MAIN);
  lv_obj_set_flex_flow(row, LV_FLEX_FLOW_ROW);
  lv_obj_set_style_pad_column(row, 8, LV_PART_MAIN);
  lv_obj_align(row, LV_ALIGN_TOP_MID, 0, 102);

  lv_obj_t* back_btn = lv_button_create(row);
  lv_obj_set_size(back_btn, 92, 38);
  lv_obj_t* back_lbl = lv_label_create(back_btn);
  lv_label_set_text(back_lbl, LV_SYMBOL_LEFT " Back");
  lv_obj_center(back_lbl);
  lv_obj_add_event_cb(back_btn, on_back_click, LV_EVENT_CLICKED, NULL);

  lv_obj_t* mode_btn = lv_button_create(row);
  lv_obj_set_size(mode_btn, 64, 38);
  lv_obj_t* mode_lbl = lv_label_create(mode_btn);
  lv_label_set_text(mode_lbl, "abc");
  lv_obj_center(mode_lbl);
  lv_obj_add_event_cb(mode_btn, on_kbmode_click, LV_EVENT_CLICKED, NULL);

  lv_obj_t* conn_btn = lv_button_create(row);
  lv_obj_set_size(conn_btn, 128, 38);
  lv_obj_t* conn_lbl = lv_label_create(conn_btn);
  lv_label_set_text(conn_lbl, LV_SYMBOL_OK " Connect");
  lv_obj_center(conn_lbl);
  lv_obj_add_event_cb(conn_btn, on_connect_click, LV_EVENT_CLICKED, NULL);

  /* Status line (connection feedback). */
  s_pass_status = lv_label_create(s_scr_pass);
  lv_label_set_text(s_pass_status, "");
  lv_obj_set_style_text_color(s_pass_status, lv_color_hex(0x94a3b8), LV_PART_MAIN);
  lv_obj_align(s_pass_status, LV_ALIGN_TOP_MID, 0, 156);

  /* On-screen keyboard at the bottom. */
  s_kb = lv_keyboard_create(s_scr_pass);
  lv_obj_set_size(s_kb, LV_PCT(100), 120);
  lv_obj_align(s_kb, LV_ALIGN_BOTTOM_MID, 0, 0);
  lv_keyboard_set_textarea(s_kb, s_pass_ta);
  apply_kb_mode();

  /* Slide in from the right. Keep screen 1 alive so Back can return to it. */
  lv_screen_load_anim(s_scr_pass, LV_SCREEN_LOAD_ANIM_MOVE_LEFT, ANIM_MS, 0, false);
}

/* ---------------------------------------------------------------------------
 * Build screen 1 (network list) and make it active. */
void wifi_setup_build(wifi_done_cb_t done_cb, void* user) {
  s_done_cb    = done_cb;
  s_done_user  = user;
  s_scan_count = 0;
  s_selected_ssid[0] = 0;
  s_kb_mode = 0;

  s_scr_list = lv_obj_create(NULL);
  lv_obj_set_size(s_scr_list, SCREEN_W, SCREEN_H);
  lv_obj_set_style_bg_color(s_scr_list, lv_color_hex(0x0f172a), LV_PART_MAIN);

  /* Title. */
  lv_obj_t* title = lv_label_create(s_scr_list);
  lv_label_set_text(title, LV_SYMBOL_WIFI "  WiFi Setup");
  lv_obj_set_style_text_color(title, lv_color_hex(0xe2e8f0), LV_PART_MAIN);
  lv_obj_set_style_text_font(title, &lv_font_montserrat_24, LV_PART_MAIN);
  lv_obj_align(title, LV_ALIGN_TOP_MID, 0, 10);

  /* Scan button (top-right). */
  lv_obj_t* scan_btn = lv_button_create(s_scr_list);
  lv_obj_set_size(scan_btn, 110, 36);
  lv_obj_t* scan_lbl = lv_label_create(scan_btn);
  lv_label_set_text(scan_lbl, LV_SYMBOL_REFRESH " Scan");
  lv_obj_center(scan_lbl);
  lv_obj_align(scan_btn, LV_ALIGN_TOP_RIGHT, -10, 10);
  lv_obj_add_event_cb(scan_btn, on_scan_click, LV_EVENT_CLICKED, NULL);

  /* Network list: scrollable flex column (lv_list is deprecated in LVGL 9.6). */
  s_list = lv_obj_create(s_scr_list);
  lv_obj_set_size(s_list, LV_PCT(92), 200);
  lv_obj_set_flex_flow(s_list, LV_FLEX_FLOW_COLUMN);
  lv_obj_set_style_pad_row(s_list, 4, LV_PART_MAIN);
  lv_obj_set_scroll_dir(s_list, LV_DIR_VER);
  lv_obj_align(s_list, LV_ALIGN_TOP_MID, 0, 56);

  /* Status line (bottom). */
  s_status = lv_label_create(s_scr_list);
  lv_label_set_text(s_status, "Tap Scan to find networks");
  lv_obj_set_style_text_color(s_status, lv_color_hex(0x94a3b8), LV_PART_MAIN);
  lv_obj_align(s_status, LV_ALIGN_BOTTOM_MID, 0, -34);

  /* Cancel only makes sense when reconfiguring (credentials already exist). */
  char ssid_buf[33], pass_buf[64];
  if (wifi_creds_load(ssid_buf, sizeof(ssid_buf), pass_buf, sizeof(pass_buf))) {
    lv_obj_t* cancel_btn = lv_button_create(s_scr_list);
    lv_obj_set_size(cancel_btn, 110, 36);
    lv_obj_t* cancel_lbl = lv_label_create(cancel_btn);
    lv_label_set_text(cancel_lbl, LV_SYMBOL_CLOSE " Cancel");
    lv_obj_center(cancel_lbl);
    lv_obj_align(cancel_btn, LV_ALIGN_BOTTOM_MID, 0, -8);
    lv_obj_add_event_cb(cancel_btn, on_cancel_click, LV_EVENT_CLICKED, NULL);
  }

  /* Make it the active screen with a slide-in animation. */
  lv_screen_load_anim(s_scr_list, LV_SCREEN_LOAD_ANIM_MOVE_TOP, ANIM_MS, 0, false);
}
/* config.h — GhostDeck firmware constants (WT32-SC01 Plus).
 *
 * Single place to tweak the agent endpoint, WiFi provisioning behaviour and
 * UI timing. Everything here is a compile-time constant; runtime-editable
 * values (WiFi SSID/password) live in NVS, see wifi.cpp. */
#pragma once

/* ---- GhostDeck agent endpoint -------------------------------------------
 * NO IP/TOKEN hardcoded here anymore: at boot the deck broadcasts
 * AGENT_DISCOVER_MSG over UDP and the agent replies with its LAN address +
 * API token (see agent_discover.cpp). The last known endpoint is cached in
 * NVS ("ghostagent") and reused when the agent does not answer. */
#define AGENT_PORT  5189                          /* agent HTTP/WS/UDP port */
#define AGENT_DISCOVER_MSG        "GHOSTDECK_DISCOVER"
#define AGENT_DISCOVER_LOCAL_PORT 5190            /* deck's UDP source port */
/* Backlight off when the agent is unreachable (PC off or asleep). */
#define SCREEN_OFF_AFTER_MS    30000  /* without agent */
#define SCREEN_WAKE_MS         30000  /* on after a touch */
#define AGENT_RETRY_MS         30000  /* "agent not found" screen */

#define AGENT_NVS_NAMESPACE       "ghostagent"

/* ---- WiFi provisioning (NVS) --------------------------------------------
 * Credentials are stored in the "ghostwifi" NVS namespace. On first boot (or
 * when no credentials are stored) the firmware shows the on-device WiFi setup
 * screen instead of loading the deck. */
#define WIFI_NVS_NAMESPACE "ghostwifi"
#define WIFI_NVS_SSID      "ssid"
#define WIFI_NVS_PASS      "pass"
#define WIFI_CONNECT_TIMEOUT_MS 15000   /* give up + show setup after this */
#define WIFI_SCAN_MAX      24           /* cap the scanned-network list */
#define WIFI_RETRY_INTERVAL_MS 30000    /* auto-reconnect cadence when down */

/* ---- Display / LVGL ------------------------------------------------------
 * ST7796U i80 panel, landscape 480x320 after lcd.setRotation(1). */
#define SCREEN_W 480
#define SCREEN_H 320
#define LV_DRAW_BUF_LINES 40            /* partial-render buffer height */

/* ---- UI timing / gestures ------------------------------------------------ */
#define ANIM_MS          300            /* page slide + value transitions */
#define SWIPE_THRESHOLD  60             /* px of horizontal travel = swipe */
#define BOOT_LONGPRESS_MS 2000          /* hold BOOT to reopen WiFi setup */

/* ---- Layout grid ---------------------------------------------------------
 * The deck manifest declares cols/rows; tiles are placed on that grid with a
 * small margin/gap. These match the Deck Builder's visual spacing. */
#define GRID_MARGIN 8
#define GRID_GAP    8

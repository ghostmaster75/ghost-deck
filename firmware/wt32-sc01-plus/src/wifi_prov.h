/* wifi.h — WiFi credentials (NVS) + on-device provisioning screen.
 *
 * First boot (no stored credentials) shows the setup screen: scan networks,
 * pick one, type the password with the on-screen keyboard, connect. Credentials
 * are saved to NVS so subsequent boots connect automatically. Reconfigure later
 * via the gear button / BOOT long-press (main.cpp). */
#pragma once

#include <lvgl.h>

/* Invoked when the setup screen finishes: ok=true after a successful connect,
 * ok=false on cancel. `user` is passed through from wifi_setup_build. */
typedef void (*wifi_done_cb_t)(bool ok, void* user);

/* ---- Credential storage (NVS namespace "ghostwifi") ---------------------- */
bool wifi_creds_load(char* ssid, size_t ssid_sz, char* pass, size_t pass_sz);
void wifi_creds_save(const char* ssid, const char* pass);

/* ---- Connection primitives ------------------------------------------------ */
bool wifi_is_connected(void);
void wifi_begin_connect(const char* ssid, const char* pass);
/* Block until connected or timeout_ms elapses. Does NOT pump LVGL, so it is
 * safe to call from the main loop or from a widget callback. Yields via delay()
 * so the task watchdog is fed. */
bool wifi_wait_connected(uint32_t timeout_ms);

/* ---- Provisioning screen -------------------------------------------------- */
/* Build the setup screen as a new top-level screen (parent ignored, kept for
 * API symmetry) and make it active. done_cb fires on connect/cancel. */
void wifi_setup_build(wifi_done_cb_t done_cb, void* user);
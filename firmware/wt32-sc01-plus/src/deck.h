/* deck.h — GhostDeck page renderer for the WT32-SC01 Plus.
 *
 * Loads the page manifests + live values from the agent, renders the tiles on a
 * grid, keeps them updated over WebSocket (state_patch / manifest_updated), and
 * supports swipe-between-pages with a dot indicator + a breathing LED. */
#pragma once

#include <lvgl.h>

/* Fetch manifests + values from the agent and build the deck screen. Blocking
 * (does the HTTP at startup). Safe to call again to rebuild after a layout
 * change. */
void deck_init(void);

/* Periodic work: pump the WebSocket, handle pending swipes, drive the breathing
 * LED. Call from loop() while the deck is the active mode. */
void deck_loop(void);

/* Set when the agent rejected our token (revoked), or the user asked to pair again. */
extern volatile bool g_deck_unpaired;
extern volatile bool g_deck_repair;

/* True while the WebSocket to the agent is up. */
bool deck_online(void);

/* Tear down the deck screen + WS (called before rebuilding or reconfiguring). */
void deck_deinit(void);

/* Set by the gear button; consumed by the main loop to reopen WiFi setup. */
extern volatile bool g_deck_reconfig_wifi;

/* Show/hide the deck overlay (page dots + breathing LED + gear button). */
void deck_overlay_visible(bool visible);
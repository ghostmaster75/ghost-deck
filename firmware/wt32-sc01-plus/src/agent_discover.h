/* agent_discover.h — UDP discovery of the GhostDeck agent.
 *
 * The deck broadcasts "GHOSTDECK_DISCOVER" on the LAN; the agent replies with
 * {"type":"discover","host":...,"port":...,"token":...}. No IP/token is
 * hardcoded in the firmware anymore: the endpoint is discovered at boot and
 * cached in NVS ("ghostagent") as a fallback for when the agent is offline. */
#pragma once

#include <stdint.h>

/* Runtime agent endpoint — filled by agent_discover() / agent_creds_load().
 * deck.cpp uses these for every HTTP/WS call. */
extern char     g_agent_host[64];
extern uint16_t g_agent_port;
extern char     g_agent_token[64];

/* Broadcast the discovery packet and wait for the agent's reply (blocking;
 * yields via delay() so the task watchdog is fed). On success fills the
 * globals above and caches them in NVS. Returns false on timeout. */
bool agent_discover(uint32_t timeout_ms);

/* Load the last known agent endpoint from NVS into the globals. Returns false
 * when nothing is cached yet (first boot). */
bool agent_creds_load(void);
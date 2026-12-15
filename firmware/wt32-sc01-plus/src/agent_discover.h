/* agent_discover.h — UDP discovery of the GhostDeck agent.
 *
 * The deck broadcasts "GHOSTDECK_DISCOVER" on the LAN; the agent replies with
 * {"type":"discover","host":...,"port":...} (no token, ever). A paired deck sends
 * "GHOSTDECK_DISCOVER <id1,id2,...> <nonce>" and accepts only a reply carrying
 * a valid "proof" (see pair_crypto.h), so a fake agent cannot take its token.
 * Pairing: POST /api/pair with the PIN shown on the PC returns a per-device
 * token + id, kept in NVS ("ghostagent").
 *
 * A deck keeps up to AGENT_MAX_PAIRINGS pairings, one per agent instance (for
 * instance one per Windows account on the same PC). The agent that answers
 * the discovery tells which pairing it knows; that one becomes the current one. */
#pragma once

#include <stdint.h>

/* Runtime agent endpoint — filled by agent_discover() / agent_creds_load().
 * deck.cpp uses these for every HTTP/WS call. */
extern char     g_agent_host[64];
extern uint16_t g_agent_port;
extern char     g_agent_token[64];
extern char     g_agent_devid[40];   /* current pairing; empty = none */

#define AGENT_MAX_PAIRINGS 4

/* After agent_discover() returned false: an agent did answer but knows none of
 * our pairings. g_agent_host/port then point at it (RAM only), ready for a PIN. */
extern bool     g_agent_unknown;

/* True when this deck holds a token issued by the agent for it. */
bool agent_paired(void);

enum PairResult { PAIR_OK, PAIR_BAD_PIN, PAIR_UNREACHABLE };

/* Exchange the PIN for a device token (blocking HTTP). Stores it in NVS on success. */
PairResult agent_pair(const char* pin);

/* Broadcast the discovery packet and wait for the agent's reply (blocking;
 * yields via delay() so the task watchdog is fed). On success fills the
 * globals above and caches them in NVS. Returns false on timeout. */
bool agent_discover(uint32_t timeout_ms);

/* Load the last known agent endpoint from NVS into the globals. Returns false
 * when nothing is cached yet (first boot). */
bool agent_creds_load(void);
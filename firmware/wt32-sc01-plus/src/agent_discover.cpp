/* agent_discover.cpp — UDP discovery of the GhostDeck agent (see .h). */

#include "agent_discover.h"
#include "config.h"
#include "pair_crypto.h"

#include <WiFi.h>
#include <WiFiUdp.h>
#include <Preferences.h>
#include <ArduinoJson.h>
#include <HTTPClient.h>
#include <esp_random.h>
#include <string.h>
#include <stdio.h>

char     g_agent_host[64]  = {0};
uint16_t g_agent_port      = AGENT_PORT;
char     g_agent_token[64] = {0};
char     g_agent_devid[40] = {0};
bool     g_agent_unknown   = false;

struct Pairing { char devid[40]; char token[64]; };
static Pairing g_pairs[AGENT_MAX_PAIRINGS];
static int     g_pair_count = 0;
static int     g_pair_cur   = -1;

bool agent_paired() { return g_agent_devid[0] != 0 && g_agent_token[0] != 0; }

/* The globals above always mirror the current pairing. */
static void pairing_select(int idx) {
    g_pair_cur = idx;
    if (idx >= 0 && idx < g_pair_count) {
        strlcpy(g_agent_devid, g_pairs[idx].devid, sizeof(g_agent_devid));
        strlcpy(g_agent_token, g_pairs[idx].token, sizeof(g_agent_token));
    } else {
        g_pair_cur = -1;
        g_agent_devid[0] = 0;
        g_agent_token[0] = 0;
    }
}

/* ------------------------------------------------------------------ */
/* NVS cache ("ghostagent")                                            */
/* ------------------------------------------------------------------ */

/* Endpoint only: discovery must never touch the pairings. */
static void agent_endpoint_save() {
    Preferences prefs;
    if (!prefs.begin(AGENT_NVS_NAMESPACE, false)) return;
    prefs.putString("host",  g_agent_host);
    prefs.putUShort("port",  g_agent_port);
    prefs.end();
}

static void pairings_save() {
    Preferences prefs;
    if (!prefs.begin(AGENT_NVS_NAMESPACE, false)) return;
    prefs.putUChar("n", (uint8_t)g_pair_count);
    prefs.putChar("c", (int8_t)g_pair_cur);
    for (int i = 0; i < AGENT_MAX_PAIRINGS; i++) {
        char kd[4], kt[4];
        snprintf(kd, sizeof(kd), "d%d", i);
        snprintf(kt, sizeof(kt), "t%d", i);
        if (i < g_pair_count) {
            prefs.putString(kd, g_pairs[i].devid);
            prefs.putString(kt, g_pairs[i].token);
        } else {
            prefs.remove(kd);
            prefs.remove(kt);
        }
    }
    prefs.end();
}

static void pairing_add(const char* devid, const char* token) {
    int idx = -1;
    for (int i = 0; i < g_pair_count; i++)
        if (strcmp(g_pairs[i].devid, devid) == 0) idx = i;
    if (idx < 0) {
        if (g_pair_count == AGENT_MAX_PAIRINGS) {            /* full: drop the oldest */
            for (int i = 1; i < g_pair_count; i++) g_pairs[i - 1] = g_pairs[i];
            g_pair_count--;
        }
        idx = g_pair_count++;
    }
    strlcpy(g_pairs[idx].devid, devid, sizeof(g_pairs[idx].devid));
    strlcpy(g_pairs[idx].token, token, sizeof(g_pairs[idx].token));
    pairing_select(idx);
    pairings_save();
}

bool agent_creds_load() {
    Preferences prefs;
    if (!prefs.begin(AGENT_NVS_NAMESPACE, false)) return false;
    String   host = prefs.getString("host", "");
    uint16_t port = prefs.getUShort("port", AGENT_PORT);

    g_pair_count = 0;
    if (prefs.isKey("n")) {
        int n = prefs.getUChar("n", 0);
        for (int i = 0; i < n && i < AGENT_MAX_PAIRINGS; i++) {
            char kd[4], kt[4];
            snprintf(kd, sizeof(kd), "d%d", i);
            snprintf(kt, sizeof(kt), "t%d", i);
            String d = prefs.getString(kd, ""), t = prefs.getString(kt, "");
            if (d.length() == 0 || t.length() == 0) continue;
            strlcpy(g_pairs[g_pair_count].devid, d.c_str(), sizeof(g_pairs[0].devid));
            strlcpy(g_pairs[g_pair_count].token, t.c_str(), sizeof(g_pairs[0].token));
            g_pair_count++;
        }
        int cur = prefs.getChar("c", 0);
        prefs.end();
        pairing_select(cur < g_pair_count ? cur : (g_pair_count > 0 ? 0 : -1));
    } else {
        /* single pairing saved by the previous firmware ("token"/"devid"): import it */
        String t = prefs.getString("token", ""), d = prefs.getString("devid", "");
        prefs.remove("token");
        prefs.remove("devid");
        prefs.end();
        g_pair_count = 0;
        if (t.length() > 0 && d.length() > 0) pairing_add(d.c_str(), t.c_str());
        else { pairing_select(-1); pairings_save(); }
    }
    if (host.length() == 0) return false;
    strlcpy(g_agent_host, host.c_str(), sizeof(g_agent_host));
    g_agent_port = port;
    return true;
}

/* ------------------------------------------------------------------ */
/* Discovery                                                           */
/* ------------------------------------------------------------------ */

bool agent_discover(uint32_t timeout_ms) {
    if (!WiFi.isConnected()) return false;

    WiFiUDP udp;
    if (!udp.begin(AGENT_DISCOVER_LOCAL_PORT)) {
        Serial.println("[discover] UDP bind failed");
        return false;
    }

    uint32_t start     = millis();
    uint32_t last_send = 0;
    g_agent_unknown    = false;
    char     unknown_host[64] = {0};
    uint16_t unknown_port     = AGENT_PORT;

    /* Paired: challenge the agent with a fresh nonce, listing every pairing we
     * hold, and verify its proof. */
    char nonce[17] = {0};
    char msg[256];
    snprintf(nonce, sizeof(nonce), "%08x%08x", (unsigned)esp_random(), (unsigned)esp_random());
    if (g_pair_count > 0) {
        int n = snprintf(msg, sizeof(msg), "%s ", AGENT_DISCOVER_MSG);
        for (int i = 0; i < g_pair_count && n < (int)sizeof(msg) - 60; i++)
            n += snprintf(msg + n, sizeof(msg) - n, "%s%s", i ? "," : "", g_pairs[i].devid);
        snprintf(msg + n, sizeof(msg) - n, " %s", nonce);
    } else {
        snprintf(msg, sizeof(msg), "%s", AGENT_DISCOVER_MSG);
    }

    while (millis() - start < timeout_ms) {
        /* Re-broadcast every 700 ms (the first packet may be dropped). */
        if (millis() - last_send >= 700) {
            udp.beginPacket(IPADDR_BROADCAST, AGENT_PORT);
            udp.write((const uint8_t*)msg, strlen(msg));
            udp.endPacket();
            last_send = millis();
        }

        int sz = udp.parsePacket();
        if (sz > 0) {
            char buf[320] = {0};
            int  n = udp.read(buf, (int)sizeof(buf) - 1);
            if (n > 0) {
                JsonDocument doc;
                if (deserializeJson(doc, buf, (size_t)n) == DeserializationError::Ok) {
                    const char* host  = doc["host"]  | "";
                    const char* proof = doc["proof"] | "";
                    const char* id    = doc["id"]    | "";
                    uint16_t    port  = doc["port"]  | (uint16_t)AGENT_PORT;

                    int match = -1;
                    for (int i = 0; i < g_pair_count && id[0]; i++)
                        if (strcmp(g_pairs[i].devid, id) == 0) match = i;
                    if (match >= 0 && strlen(host) > 0) {
                        char expect[65], signed_msg[96];
                        snprintf(signed_msg, sizeof(signed_msg), "%s|%s|%u", nonce, host, (unsigned)port);
                        if (pair_proof(g_pairs[match].token, signed_msg, expect) && strcmp(expect, proof) == 0) {
                            pairing_select(match);
                            strlcpy(g_agent_host, host, sizeof(g_agent_host));
                            g_agent_port = port;
                            agent_endpoint_save();
                            pairings_save();
                            udp.stop();
                            Serial.printf("[discover] agent found at %s:%u\n", g_agent_host, (unsigned)g_agent_port);
                            return true;
                        }
                    }
                    /* an agent answered but cannot prove it knows us: keep it as the
                     * target for a new pairing, and keep waiting for a better one */
                    if (strlen(host) > 0 && !g_agent_unknown) {
                        Serial.println("[discover] agent does not know this deck");
                        g_agent_unknown = true;
                        unknown_port    = port;
                        strlcpy(unknown_host, host, sizeof(unknown_host));
                    }
                }
            }
        }
        delay(20);
    }

    udp.stop();
    if (g_agent_unknown) {
        /* RAM only: the cached endpoint in NVS stays as it is */
        strlcpy(g_agent_host, unknown_host, sizeof(g_agent_host));
        g_agent_port = unknown_port;
        return false;
    }
    Serial.println("[discover] no agent reply (timeout)");
    return false;
}

PairResult agent_pair(const char* pin) {
    if (g_agent_host[0] == 0) return PAIR_UNREACHABLE;

    String mac = WiFi.macAddress();
    mac.replace(":", "");
    String body = String("{\"pin\":\"") + pin + "\",\"name\":\"SC01-" + mac.substring(mac.length() - 4) + "\"}";

    HTTPClient http;
    http.setConnectTimeout(2000);
    http.setTimeout(4000);
    http.begin(String("http://") + g_agent_host + ":" + String(g_agent_port) + "/api/pair");
    http.addHeader("Content-Type", "application/json");
    int code = http.POST(body);
    String reply = code > 0 ? http.getString() : String();
    http.end();

    if (code == 403) return PAIR_BAD_PIN;
    if (code != 200) {
        Serial.printf("[pair] HTTP %d\n", code);
        return PAIR_UNREACHABLE;
    }
    JsonDocument doc;
    if (deserializeJson(doc, reply) != DeserializationError::Ok) return PAIR_UNREACHABLE;
    const char* token = doc["token"]    | "";
    const char* devid = doc["deviceId"] | "";
    if (!token[0] || !devid[0]) return PAIR_UNREACHABLE;

    pairing_add(devid, token);   /* also makes it the current pairing */
    agent_endpoint_save();
    g_agent_unknown = false;
    Serial.println("[pair] paired");
    return PAIR_OK;
}


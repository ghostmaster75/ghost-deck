/* agent_discover.cpp — UDP discovery of the GhostDeck agent (see .h). */

#include "agent_discover.h"
#include "config.h"

#include <WiFi.h>
#include <WiFiUdp.h>
#include <Preferences.h>
#include <ArduinoJson.h>
#include <string.h>
#include <stdio.h>

char     g_agent_host[64]  = {0};
uint16_t g_agent_port      = AGENT_PORT;
char     g_agent_token[64] = {0};

/* ------------------------------------------------------------------ */
/* NVS cache ("ghostagent")                                            */
/* ------------------------------------------------------------------ */

static void agent_creds_save() {
    Preferences prefs;
    if (!prefs.begin(AGENT_NVS_NAMESPACE, false)) return;
    prefs.putString("host",  g_agent_host);
    prefs.putUShort("port",  g_agent_port);
    prefs.putString("token", g_agent_token);
    prefs.end();
}

bool agent_creds_load() {
    Preferences prefs;
    if (!prefs.begin(AGENT_NVS_NAMESPACE, true)) return false;
    String  host  = prefs.getString("host",  "");
    uint16_t port = prefs.getUShort("port",  AGENT_PORT);
    String  token = prefs.getString("token", "");
    prefs.end();
    if (host.length() == 0) return false;
    strlcpy(g_agent_host,  host.c_str(),  sizeof(g_agent_host));
    g_agent_port           = port;
    strlcpy(g_agent_token, token.c_str(), sizeof(g_agent_token));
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

    while (millis() - start < timeout_ms) {
        /* Re-broadcast every 700 ms (the first packet may be dropped). */
        if (millis() - last_send >= 700) {
            udp.beginPacket(IPADDR_BROADCAST, AGENT_PORT);
            udp.write((const uint8_t*)AGENT_DISCOVER_MSG, strlen(AGENT_DISCOVER_MSG));
            udp.endPacket();
            last_send = millis();
        }

        int sz = udp.parsePacket();
        if (sz > 0) {
            char buf[256] = {0};
            int  n = udp.read(buf, (int)sizeof(buf) - 1);
            if (n > 0) {
                JsonDocument doc;
                if (deserializeJson(doc, buf, (size_t)n) == DeserializationError::Ok) {
                    const char* host  = doc["host"]  | "";
                    const char* token = doc["token"] | "";
                    uint16_t    port  = doc["port"]  | (uint16_t)AGENT_PORT;
                    if (strlen(host) > 0) {
                        strlcpy(g_agent_host,  host,  sizeof(g_agent_host));
                        g_agent_port           = port;
                        strlcpy(g_agent_token, token, sizeof(g_agent_token));
                        agent_creds_save();
                        udp.stop();
                        Serial.printf("[discover] agent found at %s:%u\n", g_agent_host, (unsigned)g_agent_port);
                        return true;
                    }
                }
            }
        }
        delay(20);
    }

    udp.stop();
    Serial.println("[discover] no agent reply (timeout)");
    return false;
}
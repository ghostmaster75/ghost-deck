/* deck.cpp — GhostDeck page renderer for the WT32-SC01 Plus.
 *
 * Loads the page manifests + live values from the agent, renders the tiles on a
 * grid, keeps them updated over WebSocket (state_patch / manifest_updated), and
 * supports swipe-between-pages with a dot indicator. A fixed "Stato" page is
 * always appended as the LAST page (connection info + WiFi Setup button). */

#include "deck.h"
#include "config.h"
#include "hal.h"
#include "wifi_prov.h"
#include "agent_discover.h"

#include <WebSocketsClient.h>
#include <ArduinoJson.h>
#include <HTTPClient.h>
#include <WiFi.h>
#include <Esp.h>
#include <vector>
#include <map>
#include <cstring>
#include <cstdlib>
#include <cctype>
#include <cmath>

volatile bool g_deck_reconfig_wifi = false;
volatile bool g_deck_unpaired      = false;
volatile bool g_deck_repair        = false;

/* ------------------------------------------------------------------ */
/* Data model                                                          */
/* ------------------------------------------------------------------ */

struct Tile {
    String id, label, kind, color, accentColor, textColor;
    String routeKey, stateKey, unit, iconKey, caption;
    String iconAlignX, iconAlignY, textAlignX, textAlignY;
    String iconDataUri;  /* data:image/bmp;base64,... (installed-app icons) */
    int  col = 0, row = 0, colSpan = 1, rowSpan = 1;
    /* Agent defaults (index.html renderStage): radius 10, fontSize 15, iconSize 32 */
    int  borderRadius = 10, iconSize = 32, fontSize = 15;
    float minVal = 0, maxVal = 100;
    int  px = 0, py = 0, pw = 0, ph = 0;  /* rendered rect, for swipe hit-test */
    lv_obj_t* obj    = nullptr;  /* tile card container (always an lv_obj)     */
    lv_obj_t* gauge  = nullptr;  /* bar/arc/led widget inside the card         */
    lv_obj_t* valLbl = nullptr;  /* value text                                 */
    lv_obj_t* capLbl = nullptr;  /* caption text (btn/led)                     */
    /* Decoded icon (kept alive: lv_image_set_src stores a POINTER to the dsc) */
    lv_image_dsc_t* iconDsc = nullptr;
    const uint8_t*  iconBuf = nullptr;
};

struct Page {
    String pageId, title;
    long version = 0;
    int  cols = 4, rows = 3;
    std::vector<Tile> tiles;
    lv_obj_t* screen = nullptr;
};

static std::vector<Page>        g_pages;
static std::map<String, String> g_values;      /* stateKey -> value (string) */
static int                      g_active_page = 0;

static WebSocketsClient g_ws;
static bool             g_ws_connected = false;
static bool             g_pending_manifest_refresh = false;
static bool             g_pending_values_refresh = false;

/* Re-discovery safety net: if the WS stays down for >20 s (e.g. the agent PC
 * got a new DHCP lease) re-run UDP discovery and reconnect to the new address. */
static uint32_t g_ws_down_since   = 0;
static uint32_t g_last_discover   = 0;

static lv_obj_t* g_overlay      = nullptr;     /* container on lv_layer_top() */
static lv_obj_t* g_dot_objs[16] = {nullptr};
static int       g_dot_count    = 0;

/* Fixed "Stato" page (always appended as the LAST page): connection status,
 * IP, RSSI, agent WS, uptime, heap + a WiFi Setup button. Label handles are
 * refreshed ~1 Hz by update_status_page(). */
static const char* STATUS_PAGE_ID = "__status";
static lv_obj_t* g_st_wifi   = nullptr;
static lv_obj_t* g_st_ip     = nullptr;
static lv_obj_t* g_st_rssi   = nullptr;
static lv_obj_t* g_st_ws     = nullptr;
static lv_obj_t* g_st_uptime = nullptr;
static lv_obj_t* g_st_heap   = nullptr;
static uint32_t  g_st_last_ms = 0;

/* Diagnostics: how many WS state_patch messages have been applied. */
static uint32_t g_patch_count   = 0;

/* ------------------------------------------------------------------ */
/* Small helpers                                                       */
/* ------------------------------------------------------------------ */

static lv_color_t hex_color(const String& hex, lv_color_t fallback) {
    if (hex.length() >= 7 && hex.charAt(0) == '#') {
        return lv_color_hex((uint32_t)strtoul(hex.c_str() + 1, nullptr, 16));
    }
    return fallback;
}

/* Agent rule: the unit span is shown ONLY when t.unit is set (no suffix
 * inference). Returns an empty string when the tile has no unit. */
static const char* unit_for(const Tile& t) {
    return t.unit.length() ? t.unit.c_str() : "";
}

static const char* icon_symbol(const String& key) {
    if (key == "play")     return LV_SYMBOL_PLAY;
    if (key == "next")     return LV_SYMBOL_NEXT;
    if (key == "mute")     return LV_SYMBOL_MUTE;
    if (key == "bolt")     return LV_SYMBOL_POWER;
    if (key == "app")      return LV_SYMBOL_DIRECTORY;
    if (key == "terminal") return LV_SYMBOL_KEYBOARD;
    return "";
}

static const lv_font_t* font_for(int size) {
    if (size >= 40) return &lv_font_montserrat_40;
    if (size >= 32) return &lv_font_montserrat_32;
    if (size >= 28) return &lv_font_montserrat_28;
    if (size >= 24) return &lv_font_montserrat_24;
    if (size >= 20) return &lv_font_montserrat_20;
    if (size >= 16) return &lv_font_montserrat_16;
    if (size >= 14) return &lv_font_montserrat_14;
    return &lv_font_montserrat_12;
}

/* Map the agent's iconAlignX/Y + textAlignX/Y ("left|center|right",
 * "top|center|bottom") to a single LVGL alignment. Mirrors mapAlignX/Y in
 * index.html (left->flex-start, right->flex-end, else center). */
static lv_align_t make_align(const String& ax, const String& ay) {
    bool left  = (ax == "left"),  right = (ax == "right");
    bool top   = (ay == "top"),   bottom = (ay == "bottom");
    if (top    && left)  return LV_ALIGN_TOP_LEFT;
    if (top    && right) return LV_ALIGN_TOP_RIGHT;
    if (bottom && left)  return LV_ALIGN_BOTTOM_LEFT;
    if (bottom && right) return LV_ALIGN_BOTTOM_RIGHT;
    if (top)    return LV_ALIGN_TOP_MID;
    if (bottom) return LV_ALIGN_BOTTOM_MID;
    if (left)   return LV_ALIGN_LEFT_MID;
    if (right)  return LV_ALIGN_RIGHT_MID;
    return LV_ALIGN_CENTER;
}

/* Uppercase a string (the agent renders .lv-header / .lv-caption uppercase). */
static String upper(String s) {
    for (auto& c : s) c = (char)toupper((unsigned char)c);
    return s;
}

static String json_to_str(JsonVariant v) {
    if (v.is<const char*>()) return String(v.as<const char*>());
    if (v.is<int>())         return String(v.as<int>());
    if (v.is<float>()) {
        /* Match the agent's JS number formatting (String(raw)): no forced
         * trailing zeros — 4.2 prints "4.2" and 0 prints "0", never
         * "4.20"/"0.00" like Arduino String(float) does. */
        char buf[24];
        snprintf(buf, sizeof(buf), "%.2f", v.as<float>());
        char* dot = strchr(buf, '.');
        if (dot) {
            char* e = buf + strlen(buf) - 1;
            while (e > dot && *e == '0') *e = '\0';
            if (e == dot) *e = '\0';  /* "4." -> "4" */
        }
        return String(buf);
    }
    return String();
}

/* ------------------------------------------------------------------ */
/* Base64 decode + BMP -> ARGB8888 (installed-app icons)               */
/*                                                                     */
/* The agent ships app icons as "data:image/bmp;base64,..." data URIs: */
/* 32x32 32bpp BGRA BMP files (14-byte file header + 40-byte           */
/* BITMAPINFOHEADER, bfOffBits=54, bottom-up rows). LVGL's built-in    */
/* BMP decoder only handles FILE sources, so we decode the BMP here    */
/* into an ARGB8888 pixel buffer and hand it to LVGL as an in-memory   */
/* lv_image_dsc_t (LV_IMAGE_SRC_VARIABLE), which lv_bin_decoder        */
/* consumes directly. LVGL ARGB8888 memory order is B,G,R,A — the same */
/* as the BMP's BGRA — so pixels are copied byte-for-byte, only the    */
/* bottom-up row order is flipped.                                     */
/* ------------------------------------------------------------------ */

static int b64_val(char c) {
    if (c >= 'A' && c <= 'Z') return c - 'A';
    if (c >= 'a' && c <= 'z') return c - 'a' + 26;
    if (c >= '0' && c <= '9') return c - '0' + 52;
    if (c == '+') return 62;
    if (c == '/') return 63;
    return -1;
}

/* Decode a base64 string into out; returns the number of bytes written. */
static size_t base64_decode(const char* in, uint8_t* out, size_t out_max) {
    size_t o = 0;
    uint32_t buf = 0;
    int bits = 0;
    for (; *in; in++) {
        char c = *in;
        if (c == '=' || c == '\n' || c == '\r' || c == ' ') continue;
        int v = b64_val(c);
        if (v < 0) continue;
        buf = (buf << 6) | (uint32_t)v;
        bits += 6;
        if (bits >= 8) {
            bits -= 8;
            if (o < out_max) out[o++] = (uint8_t)(buf >> bits);
        }
    }
    return o;
}

/* Parse a 32bpp BGRA BMP (bottom-up) into a top-down ARGB8888 buffer.
 * Returns true on success; w/h/buf are set. Caller owns buf. */
static bool bmp_to_argb8888(const uint8_t* bmp, size_t len,
                            uint8_t** buf, int* w, int* h) {
    if (len < 54) return false;
    /* BITMAPINFOHEADER at offset 14 */
    uint32_t header_size = *(const uint32_t*)(bmp + 14);
    if (header_size < 40) return false;
    int32_t  bw  = *(const int32_t*)(bmp + 18);
    int32_t  bh  = *(const int32_t*)(bmp + 22);
    uint16_t bpp = *(const uint16_t*)(bmp + 28);
    uint32_t comp = *(const uint32_t*)(bmp + 30);
    uint32_t off  = *(const uint32_t*)(bmp + 10);  /* bfOffBits */
    if (bw <= 0 || bh == 0 || bpp != 32 || comp != 0) return false;
    if (off + (size_t)bw * (size_t)(bh < 0 ? -bh : bh) * 4 > len) return false;

    int width  = (int)bw;
    int height = (bh < 0) ? (int)-bh : (int)bh;  /* negative = top-down */
    bool top_down = (bh < 0);

    uint8_t* out = (uint8_t*)malloc((size_t)width * height * 4);
    if (!out) return false;

    const uint8_t* src = bmp + off;
    size_t row_bytes = (size_t)width * 4;
    for (int y = 0; y < height; y++) {
        /* BMP rows are bottom-up unless the header height is negative */
        int src_row = top_down ? y : (height - 1 - y);
        memcpy(out + (size_t)y * row_bytes, src + (size_t)src_row * row_bytes, row_bytes);
    }
    *buf = out;
    *w = width;
    *h = height;
    return true;
}

/* Decode an agent icon data URI into a ready-to-use lv_image_dsc_t.
 * Returns nullptr on failure. The returned dsc + its pixel buffer are
 * heap-allocated and must be freed by the caller (stored in Tile). */
static lv_image_dsc_t* icon_from_data_uri(const String& uri) {
    if (!uri.startsWith("data:image/bmp;base64,")) return nullptr;
    const char* b64 = uri.c_str() + strlen("data:image/bmp;base64,");
    size_t b64_len = strlen(b64);
    /* 4 base64 chars -> 3 bytes */
    size_t cap = (b64_len / 4) * 3 + 4;
    uint8_t* raw = (uint8_t*)malloc(cap);
    if (!raw) return nullptr;
    size_t raw_len = base64_decode(b64, raw, cap);

    uint8_t* pix = nullptr;
    int w = 0, h = 0;
    bool ok = bmp_to_argb8888(raw, raw_len, &pix, &w, &h);
    free(raw);
    if (!ok) return nullptr;

    lv_image_dsc_t* dsc = (lv_image_dsc_t*)calloc(1, sizeof(lv_image_dsc_t));
    if (!dsc) { free(pix); return nullptr; }
    dsc->header.magic  = LV_IMAGE_HEADER_MAGIC;
    dsc->header.cf     = LV_COLOR_FORMAT_ARGB8888;
    dsc->header.w      = (uint16_t)w;
    dsc->header.h      = (uint16_t)h;
    dsc->header.stride = (uint16_t)(w * 4);
    /* No LV_IMAGE_FLAGS_ALLOCATED: the buffer is owned by the Tile, not by
     * LVGL, so lv_draw_buf_from_image can point at it without a copy. */
    dsc->data_size = (uint32_t)(w * h * 4);
    dsc->data      = pix;
    return dsc;
}

/* ------------------------------------------------------------------ */
/* Vector icons (SVG_ICONS from index.html) -> ARGB8888                */
/*                                                                     */
/* The agent draws its built-in icons as inline SVG (viewBox 0 0 24    */
/* 24) styled by .lv-svg-icon: fill:none, stroke:currentColor,         */
/* stroke-width:2, round caps/joins. We rasterize the exact same       */
/* geometry here so the deck shows the SAME icons as the agent preview.*/
/*                                                                     */
/* Method: the stroke is the union of capsules of half-width rr=1.0    */
/* (viewBox units) around every path segment — this reproduces round   */
/* joins and caps automatically. Each output pixel is antialiased with */
/* 4x4 supersampling (box filter): a sub-sample is "on" when its       */
/* distance to the stroke centerline is <= rr. Distances are computed  */
/* in viewBox units and compared squared (no sqrt in the hot loop).    */
/* Output is ARGB8888 (memory order B,G,R,A) in the accent color.      */
/* ------------------------------------------------------------------ */

static bool svg_icon_known(const char* key) {
    return !strcmp(key, "play")     || !strcmp(key, "next")   ||
           !strcmp(key, "mute")     || !strcmp(key, "bolt")   ||
           !strcmp(key, "app")      || !strcmp(key, "terminal");
}

/* Squared distance from (px,py) to the segment (ax,ay)-(bx,by). */
static float dist_seg_sq(float px, float py, float ax, float ay, float bx, float by) {
    float abx = bx - ax, aby = by - ay;
    float apx = px - ax, apy = py - ay;
    float ab2 = abx * abx + aby * aby;
    float t = 0.0f;
    if (ab2 > 1e-9f) {
        t = (apx * abx + apy * aby) / ab2;
        if (t < 0.0f) t = 0.0f;
        else if (t > 1.0f) t = 1.0f;
    }
    float dx = px - (ax + t * abx);
    float dy = py - (ay + t * aby);
    return dx * dx + dy * dy;
}

/* Squared distance from (x,y) to a polyline of n points; when closed the last
 * point is joined back to the first (SVG <polygon>). */
static float dist_polyline_sq(float x, float y, const float* pts, int n, bool closed) {
    float best = 1e18f;
    for (int i = 0; i + 1 < n; i++) {
        float d = dist_seg_sq(x, y, pts[2*i], pts[2*i+1], pts[2*i+2], pts[2*i+3]);
        if (d < best) best = d;
    }
    if (closed && n >= 2) {
        float d = dist_seg_sq(x, y, pts[2*(n-1)], pts[2*(n-1)+1], pts[0], pts[1]);
        if (d < best) best = d;
    }
    return best;
}

/* Squared distance from (x,y) to the boundary of a rounded rect centered at
 * (cx,cy) with half-extents (bx,by) and corner radius r (SVG <rect rx=...>).
 * Uses the standard rounded-box signed distance field; |sd| is the distance
 * to the boundary, so we return sd*sd. */
static float dist_rrect_sq(float x, float y, float cx, float cy,
                           float bx, float by, float r) {
    float dx = fabsf(x - cx) - bx + r;
    float dy = fabsf(y - cy) - by + r;
    float mx = dx > 0.0f ? dx : 0.0f;
    float my = dy > 0.0f ? dy : 0.0f;
    float outside = sqrtf(mx * mx + my * my);
    float inside  = fminf(fmaxf(dx, dy), 0.0f);
    float sd = outside + inside - r;
    return sd * sd;
}

/* Squared distance from (x,y) [viewBox units 0..24] to the stroke centerline
 * of the named icon. Geometry mirrors SVG_ICONS in index.html exactly. */
static float svg_icon_dist_sq(const char* key, float x, float y) {
    if (!strcmp(key, "play")) {
        static const float P[] = { 6,4,  20,12,  6,20 };
        return dist_polyline_sq(x, y, P, 3, true);
    }
    if (!strcmp(key, "next")) {
        static const float P[] = { 5,4,  15,12,  5,20 };
        float d = dist_polyline_sq(x, y, P, 3, true);
        float l = dist_seg_sq(x, y, 19,5,  19,19);
        return d < l ? d : l;
    }
    if (!strcmp(key, "mute")) {
        static const float P[] = { 11,5,  6,9,  2,9,  2,15,  6,15,  11,19 };
        float d  = dist_polyline_sq(x, y, P, 6, true);
        float l1 = dist_seg_sq(x, y, 23,9,  17,15);
        float l2 = dist_seg_sq(x, y, 17,9,  23,15);
        if (l1 < d) d = l1;
        if (l2 < d) d = l2;
        return d;
    }
    if (!strcmp(key, "bolt")) {
        static const float P[] = { 13,2,  3,14,  12,14,  11,22,  21,10,  12,10 };
        return dist_polyline_sq(x, y, P, 6, true);
    }
    if (!strcmp(key, "app")) {
        /* 4 rects: (3,3) (14,3) (14,14) (3,14), 7x7, rx 1 -> half 3.5, r 1 */
        float d = dist_rrect_sq(x, y,  6.5f,  6.5f, 3.5f, 3.5f, 1.0f);
        float d2 = dist_rrect_sq(x, y, 17.5f,  6.5f, 3.5f, 3.5f, 1.0f);
        float d3 = dist_rrect_sq(x, y, 17.5f, 17.5f, 3.5f, 3.5f, 1.0f);
        float d4 = dist_rrect_sq(x, y,  6.5f, 17.5f, 3.5f, 3.5f, 1.0f);
        if (d2 < d) d = d2;
        if (d3 < d) d = d3;
        if (d4 < d) d = d4;
        return d;
    }
    if (!strcmp(key, "terminal")) {
        static const float P[] = { 4,17,  10,11,  4,5 };
        float d = dist_polyline_sq(x, y, P, 3, false);
        float l = dist_seg_sq(x, y, 12,19,  20,19);
        return d < l ? d : l;
    }
    return 1e18f;  /* unknown key: nothing covered */
}

/* Rasterize the agent's SVG icon into a ready-to-use lv_image_dsc_t at
 * `size` px in the given accent color. Returns nullptr for unknown keys or
 * allocation failure. The returned dsc + its pixel buffer are heap-allocated
 * and must be freed by the caller (stored in Tile, freed by free_pages). */
static lv_image_dsc_t* svg_icon_render(const char* key, int size, lv_color_t color) {
    if (size <= 0 || !svg_icon_known(key)) return nullptr;

    const int   SS  = 4;                 /* supersampling factor (4x4) */
    const float s   = size / 24.0f;      /* viewBox -> device pixels   */
    const float rr  = 1.0f;              /* stroke half-width (viewBox) */
    const float rr2 = rr * rr;

    uint8_t* pix = (uint8_t*)malloc((size_t)size * size * 4);
    if (!pix) return nullptr;

    const uint8_t cb = color.blue, cg = color.green, cr = color.red;

    for (int py = 0; py < size; py++) {
        for (int px = 0; px < size; px++) {
            int acc = 0;
            for (int sy = 0; sy < SS; sy++) {
                for (int sx = 0; sx < SS; sx++) {
                    float fx = px + (sx + 0.5f) / SS;  /* output-pixel sample */
                    float fy = py + (sy + 0.5f) / SS;
                    float d2 = svg_icon_dist_sq(key, fx / s, fy / s);
                    if (d2 <= rr2) acc++;
                }
            }
            uint8_t a = (uint8_t)((acc * 255) / (SS * SS));
            uint8_t* p = pix + ((size_t)py * size + px) * 4;
            p[0] = cb; p[1] = cg; p[2] = cr; p[3] = a;  /* B,G,R,A */
        }
    }

    lv_image_dsc_t* dsc = (lv_image_dsc_t*)calloc(1, sizeof(lv_image_dsc_t));
    if (!dsc) { free(pix); return nullptr; }
    dsc->header.magic  = LV_IMAGE_HEADER_MAGIC;
    dsc->header.cf     = LV_COLOR_FORMAT_ARGB8888;
    dsc->header.w      = (uint16_t)size;
    dsc->header.h      = (uint16_t)size;
    dsc->header.stride = (uint16_t)(size * 4);
    dsc->data_size     = (uint32_t)size * size * 4;
    dsc->data          = pix;
    return dsc;
}

/* ------------------------------------------------------------------ */
/* Fetch manifests + values from the agent                             */
/* ------------------------------------------------------------------ */

static bool fetch_manifests() {
    if (g_agent_host[0] == 0) { Serial.println("[deck] no agent host known"); return false; }
    HTTPClient http;
    http.setConnectTimeout(2000);
    http.setTimeout(3000);
    String url = String("http://") + g_agent_host + ":" + String(g_agent_port) +
                 "/api/pages?token=" + g_agent_token;
    http.begin(url);
    int code = http.GET();
    if (code != HTTP_CODE_OK) {
        Serial.printf("[deck] /api/pages HTTP %d\n", code);
        if (code == 401) g_deck_unpaired = true;
        http.end();
        return false;
    }
    Stream* stream = http.getStreamPtr();

    /* /api/pages returns only the layout, not the whole studio state. */
    JsonDocument filter;
    filter["pages"] = true;
    JsonDocument doc;
    auto res = deserializeJson(doc, *stream, DeserializationOption::Filter(filter));
    http.end();

    if (res != DeserializationError::Ok) {
        Serial.println("[deck] manifest parse failed");
        return false;
    }

    g_pages.clear();
    JsonArray pages = doc["pages"].as<JsonArray>();
    if (pages.isNull()) return false;

    for (JsonObject p : pages) {
        Page pg;
        pg.pageId  = (p["pageId"] | "");
        pg.title   = (p["title"]  | "");
        pg.version = p["version"] | 0L;
        pg.cols    = p["cols"] | 4;
        pg.rows    = p["rows"] | 3;
        JsonArray tiles = p["tiles"].as<JsonArray>();
        if (!tiles.isNull()) {
            for (JsonObject t : tiles) {
                Tile tile;
                tile.id           = (t["id"] | "");
                tile.col          = t["col"] | 0;
                tile.row          = t["row"] | 0;
                tile.colSpan      = t["colSpan"] | 1;
                tile.rowSpan      = t["rowSpan"] | 1;
                tile.label        = (t["label"] | "");
                tile.kind         = (t["kind"] | "lv_label");
                tile.color        = (t["color"] | "");
                tile.accentColor  = (t["accentColor"] | "");
                tile.textColor    = (t["textColor"] | "");
                tile.borderRadius = t["borderRadius"] | 10;
                tile.routeKey     = (t["routeKey"] | "");
                tile.stateKey     = (t["stateKey"] | "");
                tile.unit         = (t["unit"] | "");
                tile.iconKey      = (t["iconKey"] | "");
                tile.iconSize     = t["iconSize"] | 32;
                tile.caption      = (t["caption"] | "");
                tile.fontSize     = t["fontSize"] | 15;
                tile.iconAlignX   = (t["iconAlignX"] | "");
                tile.iconAlignY   = (t["iconAlignY"] | "");
                tile.textAlignX   = (t["textAlignX"] | "");
                tile.textAlignY   = (t["textAlignY"] | "");
                tile.iconDataUri  = (t["iconDataUri"] | "");
                tile.minVal       = t["minVal"] | 0.0f;
                tile.maxVal       = t["maxVal"] | 100.0f;
                pg.tiles.push_back(tile);
            }
        }
        g_pages.push_back(pg);
    }
    Serial.printf("[deck] loaded %d page(s)\n", (int)g_pages.size());
    return !g_pages.empty();
}

static bool fetch_values() {
    if (g_agent_host[0] == 0) return false;
    String pageId = g_pages.empty() ? String("main") : g_pages[0].pageId;
    HTTPClient http;
    http.setConnectTimeout(2000);
    http.setTimeout(3000);
    String url = String("http://") + g_agent_host + ":" + String(g_agent_port) +
                 "/ui/sync?pageId=" + pageId + "&token=" + g_agent_token;
    http.begin(url);
    int code = http.GET();
    if (code != HTTP_CODE_OK) {
        Serial.printf("[deck] /ui/sync HTTP %d\n", code);
        http.end();
        return false;
    }
    Stream* stream = http.getStreamPtr();
    JsonDocument doc;
    auto res = deserializeJson(doc, *stream);
    http.end();
    if (res != DeserializationError::Ok) {
        Serial.println("[deck] values parse failed");
        return false;
    }
    JsonVariant vals = doc["patch"]["values"];
    if (vals.isNull()) return false;
    g_values.clear();
    for (JsonPair kv : vals.as<JsonObject>()) {
        g_values[String(kv.key().c_str())] = json_to_str(kv.value());
    }
    Serial.printf("[deck] loaded %d value(s)\n", (int)g_values.size());
    return true;
}

/* ------------------------------------------------------------------ */
/* Input + value updates                                               */
/* ------------------------------------------------------------------ */

static void send_input(const String& routeKey) {
    /* routeKey is "source:action" -> raw HwInputEvent JSON. */
    int sep = routeKey.indexOf(':');
    if (sep < 0) return;
    String source = routeKey.substring(0, sep);
    String action = routeKey.substring(sep + 1);

    char buf[160];
    snprintf(buf, sizeof(buf),
             "{\"source\":\"%s\",\"action\":\"%s\",\"delta\":0}",
             source.c_str(), action.c_str());

    if (g_ws_connected) {
        g_ws.sendTXT((const uint8_t*)buf, strlen(buf));
    } else {
        HTTPClient http;
        String url = String("http://") + g_agent_host + ":" + String(g_agent_port) +
                     "/hw_input?token=" + g_agent_token;
        http.setConnectTimeout(500);
        http.setTimeout(800);
        http.begin(url);
        http.addHeader("Content-Type", "application/json");
        http.POST(buf);
        http.end();
    }
}

static void btn_click_cb(lv_event_t* e) {
    if (g_suppress_click) return;
    Tile* t = (Tile*)lv_event_get_user_data(e);
    if (t && t->routeKey.length()) send_input(t->routeKey);
}

static void update_tile_value(Tile& t) {
    if (!t.obj) return;
    if (t.stateKey.length() == 0) return;
    auto it = g_values.find(t.stateKey);
    bool has = (it != g_values.end());
    String raw = has ? it->second : String("--");
    float v = atof(raw.c_str());

    if (t.kind == "lv_bar") {
        if (t.gauge) {
            lv_bar_set_range(t.gauge, (int32_t)t.minVal, (int32_t)t.maxVal);
            lv_bar_set_value(t.gauge, (int32_t)v, LV_ANIM_ON);
        }
    } else if (t.kind == "lv_arc") {
        if (t.gauge) {
            lv_arc_set_range(t.gauge, (int32_t)t.minVal, (int32_t)t.maxVal);
            lv_arc_set_value(t.gauge, (int32_t)v);
        }
    } else if (t.kind == "lv_led") {
        /* Agent: dot is accent when value > 0, else slate #475569. */
        bool active = has && v > 0;
        if (t.gauge) {
            lv_led_set_color(t.gauge,
                active ? hex_color(t.accentColor, lv_color_hex(0x38bdf8))
                       : lv_color_hex(0x475569));
        }
    }

    /* Value text (bar/arc/label) and LED caption both show raw+unit, or "--". */
    char txt[48];
    if (has) snprintf(txt, sizeof(txt), "%s%s", raw.c_str(), unit_for(t));
    else     snprintf(txt, sizeof(txt), "--");
    if (t.valLbl) lv_label_set_text(t.valLbl, txt);
    if (t.capLbl && t.kind == "lv_led") lv_label_set_text(t.capLbl, txt);
}

/* Re-render every tile on every page from the current g_values map. */
static void refresh_all_tiles() {
    for (auto& pg : g_pages)
        for (auto& t : pg.tiles)
            update_tile_value(t);
}

/* ------------------------------------------------------------------ */
/* Tile rendering                                                      */
/* ------------------------------------------------------------------ */

/* Render one tile exactly like the agent's settings-page preview
 * (index.html renderStage): a card container (.lv-widget) with the tile
 * color + radius + 1px rgba(255,255,255,0.07) border, an optional uppercase
 * header label (.lv-header, top-left), and a per-kind inner layout:
 *   lv_btn  -> large icon (BMP image or font symbol in accent) + caption
 *   lv_bar  -> value text over a 10px track with an accent indicator
 *   lv_arc  -> 54x54 ring (track rgba(255,255,255,0.12) + accent value)
 *              with the value centered inside
 *   lv_led  -> 18px dot (accent when value>0 else #475569) + value caption
 *   lv_label-> value text only
 * Missing values render "--"; the unit is shown only when t.unit is set. */
static void build_tile(lv_obj_t* screen, Tile& t, int cell_w, int cell_h) {
    int x = GRID_MARGIN + t.col * (cell_w + GRID_GAP);
    int y = GRID_MARGIN + t.row * (cell_h + GRID_GAP);
    int w = t.colSpan * cell_w + (t.colSpan - 1) * GRID_GAP;
    int h = t.rowSpan * cell_h + (t.rowSpan - 1) * GRID_GAP;
    if (w < 10) w = 10;
    if (h < 10) h = 10;
    t.px = x; t.py = y; t.pw = w; t.ph = h;  /* remember rect for swipe hit-test */

    /* Agent defaults (index.html renderStage): bg #1e293b, text #f8fafc,
     * accent #38bdf8. */
    lv_color_t bg     = hex_color(t.color,       lv_color_hex(0x1e293b));
    lv_color_t accent = hex_color(t.accentColor, lv_color_hex(0x38bdf8));
    lv_color_t fg     = hex_color(t.textColor,   lv_color_hex(0xf8fafc));

    /* Card container (.lv-widget). */
    lv_obj_t* card = lv_obj_create(screen);
    lv_obj_set_size(card, w, h);
    lv_obj_set_pos(card, x, y);
    lv_obj_set_style_bg_color(card, bg, LV_PART_MAIN);
    lv_obj_set_style_bg_opa(card, LV_OPA_COVER, LV_PART_MAIN);
    lv_obj_set_style_radius(card, t.borderRadius, LV_PART_MAIN);
    lv_obj_set_style_border_width(card, 1, LV_PART_MAIN);
    lv_obj_set_style_border_color(card, lv_color_hex(0xffffff), LV_PART_MAIN);
    lv_obj_set_style_border_opa(card, 18, LV_PART_MAIN);  /* ~0.07 white */
    /* Same box model as the preview's .lv-widget (padding 8px). Without this
     * LVGL applies the default theme padding and everything is shifted. */
    lv_obj_set_style_pad_all(card, 8, LV_PART_MAIN);
    lv_obj_set_scrollable(card, false);
    t.obj = card;

    const bool is_btn = (t.kind == "lv_btn");
    if (is_btn) {
        lv_obj_set_clickable(card, true);
        lv_obj_add_event_cb(card, btn_click_cb, LV_EVENT_CLICKED, &t);
        /* .lv-kind-lv_btn: hard drop shadow (0 4px 0 rgba(0,0,0,0.45));
         * :active -> translateY(2px) + reduced shadow. */
        lv_obj_set_style_shadow_width(card, 0, LV_PART_MAIN);
        lv_obj_set_style_shadow_spread(card, 0, LV_PART_MAIN);
        lv_obj_set_style_shadow_offset_y(card, 4, LV_PART_MAIN);
        lv_obj_set_style_shadow_color(card, lv_color_hex(0x000000), LV_PART_MAIN);
        lv_obj_set_style_shadow_opa(card, LV_OPA_40, LV_PART_MAIN);
        lv_obj_set_style_translate_y(card, 2, LV_STATE_PRESSED);
        lv_obj_set_style_shadow_offset_y(card, 2, LV_STATE_PRESSED);
        lv_obj_set_style_shadow_opa(card, LV_OPA_20, LV_STATE_PRESSED);
    }

    /* ---- per-kind inner layout ---- */
    if (is_btn) {
        /* Icon layer, same priority as the agent's renderStage:
         *   1. BMP image (installed apps) at native 32x32,
         *   2. vector icon (SVG_ICONS) rasterized at iconSize in the accent,
         *   3. font symbol fallback. */
        lv_align_t ia = make_align(t.iconAlignX, t.iconAlignY);
        if (t.iconDataUri.length()) {
            lv_image_dsc_t* dsc = icon_from_data_uri(t.iconDataUri);
            if (dsc) {
                t.iconDsc = dsc;
                t.iconBuf = dsc->data;
                lv_obj_t* img = lv_image_create(card);
                lv_image_set_src(img, dsc);
                lv_obj_set_size(img, t.iconSize, t.iconSize);  /* like preview */
                lv_image_set_inner_align(img, LV_IMAGE_ALIGN_STRETCH);
                lv_obj_align(img, ia, 0, 0);
            }
        }
        if (!t.iconDsc && svg_icon_known(t.iconKey.c_str())) {
            lv_image_dsc_t* dsc = svg_icon_render(t.iconKey.c_str(), t.iconSize, accent);
            if (dsc) {
                t.iconDsc = dsc;
                t.iconBuf = dsc->data;
                lv_obj_t* img = lv_image_create(card);
                lv_image_set_src(img, dsc);
                lv_obj_set_size(img, t.iconSize, t.iconSize);  /* like preview */
                lv_image_set_inner_align(img, LV_IMAGE_ALIGN_STRETCH);
                lv_obj_align(img, ia, 0, 0);
            }
        }
        if (!t.iconDsc) {
            const char* sym = icon_symbol(t.iconKey);
            if (sym && sym[0]) {
                lv_obj_t* ic = lv_label_create(card);
                lv_label_set_text(ic, sym);
                lv_obj_set_style_text_color(ic, accent, LV_PART_MAIN);
                lv_obj_set_style_text_font(ic, font_for(t.iconSize), LV_PART_MAIN);
                lv_obj_align(ic, ia, 0, 0);
            }
        }
        /* Text layer: uppercase caption (.lv-caption) at fontSize. */
        lv_align_t ta = make_align(t.textAlignX, t.textAlignY);
        String cap = upper(t.caption);
        if (!cap.length() && !t.iconDsc && !icon_symbol(t.iconKey)[0])
            cap = upper(t.label);  /* last-resort fallback */
        if (cap.length()) {
            lv_obj_t* cap_lbl = lv_label_create(card);
            lv_label_set_text(cap_lbl, cap.c_str());
            lv_obj_set_style_text_color(cap_lbl, fg, LV_PART_MAIN);
            lv_obj_set_style_text_font(cap_lbl, font_for(t.fontSize), LV_PART_MAIN);
            lv_obj_set_style_text_letter_space(cap_lbl, 1, LV_PART_MAIN);
            lv_obj_align(cap_lbl, ta, 0, 0);
            t.capLbl = cap_lbl;
        }
    } else if (t.kind == "lv_bar") {
        /* Agent layout (.lv-widget padding 8px, .lv-bar-track width:100% /
         * height:10px / margin-top:4px): the value sits above a track that
         * spans the card content width, the group placed per textAlignY.
         * Deterministic lv_obj_align() instead of a flex column: LVGL flex
         * main_place proved unreliable here (children stacked at the top and
         * the full-card-width track overflowed the card's right edge). */
        const int PAD = 8;                    /* .lv-widget padding */
        const int TRACK_H = 10, GAP = 4;      /* .lv-bar-track */
        const lv_font_t* vf = font_for(t.fontSize);
        int vh = (int)lv_font_get_line_height(vf);
        int cw = w - 2;                       /* child space (1px border) */
        int ch = h - 2;
        int tw = cw - 2 * PAD;                /* track = content width */
        if (tw < 10) tw = 10;

        /* Vertical centre of value / track for each textAlignY. */
        int vy, by;
        if (t.textAlignY == "top") {
            vy = PAD + vh / 2;
            by = PAD + vh + GAP + TRACK_H / 2;
        } else if (t.textAlignY == "bottom") {
            by = ch - PAD - TRACK_H / 2;
            vy = by - TRACK_H / 2 - GAP - vh / 2;
        } else {
            int gh = vh + GAP + TRACK_H;
            vy = (ch - gh) / 2 + vh / 2;
            by = vy + vh / 2 + GAP + TRACK_H / 2;
        }
        /* The track spans the content width (tX irrelevant for it); the value
         * text follows textAlignX like the agent's flex cross place. */
        lv_align_t va = LV_ALIGN_CENTER;
        int vx = 0;
        if (t.textAlignX == "left")  { va = LV_ALIGN_LEFT_MID; }
        if (t.textAlignX == "right") { va = LV_ALIGN_RIGHT_MID; }

        lv_obj_t* val = lv_label_create(card);
        lv_label_set_text(val, "--");
        lv_obj_set_style_text_color(val, fg, LV_PART_MAIN);
        lv_obj_set_style_text_font(val, vf, LV_PART_MAIN);
        lv_obj_align(val, va, vx, vy - ch / 2);
        t.valLbl = val;

        lv_obj_t* bar = lv_bar_create(card);
        lv_obj_set_size(bar, tw, TRACK_H);
        lv_bar_set_range(bar, (int32_t)t.minVal, (int32_t)t.maxVal);
        lv_bar_set_value(bar, 0, LV_ANIM_OFF);
        /* Track: rgba(15,23,42,0.85) + 1px rgba(255,255,255,0.18), radius 6. */
        lv_obj_set_style_bg_color(bar, lv_color_hex(0x0f172a), LV_PART_MAIN);
        lv_obj_set_style_bg_opa(bar, 217, LV_PART_MAIN);  /* ~0.85 */
        lv_obj_set_style_border_width(bar, 1, LV_PART_MAIN);
        lv_obj_set_style_border_color(bar, lv_color_hex(0xffffff), LV_PART_MAIN);
        lv_obj_set_style_border_opa(bar, 46, LV_PART_MAIN);  /* ~0.18 */
        lv_obj_set_style_radius(bar, 6, LV_PART_MAIN);
        /* Indicator: accent fill. */
        lv_obj_set_style_bg_color(bar, accent, LV_PART_INDICATOR);
        lv_obj_set_style_radius(bar, 5, LV_PART_INDICATOR);
        lv_obj_set_scrollable(bar, false);
        lv_obj_align(bar, LV_ALIGN_CENTER, 0, by - ch / 2);
        t.gauge = bar;
    } else if (t.kind == "lv_arc") {
        /* 54x54 ring (.lv-arc-ring): track rgba(255,255,255,0.12), value in
         * accent, 6px thick, full circle starting at the top (conic from 0deg).
         * Read-only: not clickable so a finger drag never rewrites the value. */
        lv_align_t ta = make_align(t.textAlignX, t.textAlignY);
        lv_obj_t* arc = lv_arc_create(card);
        lv_obj_set_size(arc, 54, 54);
        lv_obj_align(arc, ta, 0, 0);
        lv_arc_set_bg_angles(arc, 270, 269);
        lv_arc_set_range(arc, (int32_t)t.minVal, (int32_t)t.maxVal);
        lv_arc_set_value(arc, 0);
        lv_obj_set_style_arc_width(arc, 6, LV_PART_MAIN);
        lv_obj_set_style_arc_color(arc, lv_color_hex(0xffffff), LV_PART_MAIN);
        lv_obj_set_style_arc_opa(arc, 30, LV_PART_MAIN);  /* ~0.12 white */
        lv_obj_set_style_arc_width(arc, 6, LV_PART_INDICATOR);
        lv_obj_set_style_arc_color(arc, accent, LV_PART_INDICATOR);
        lv_obj_set_style_arc_opa(arc, LV_OPA_COVER, LV_PART_INDICATOR);
        lv_obj_remove_style(arc, NULL, LV_PART_KNOB);
        lv_obj_set_scrollable(arc, false);
        lv_obj_set_clickable(arc, false);
        t.gauge = arc;

        /* Value centered inside the ring (.lv-arc-txt), fontSize clamped
         * to 10..20 like the agent. */
        int fs = t.fontSize;
        if (fs < 10) fs = 10;
        if (fs > 20) fs = 20;
        lv_obj_t* val = lv_label_create(card);
        lv_label_set_text(val, "--");
        lv_obj_set_style_text_color(val, fg, LV_PART_MAIN);
        lv_obj_set_style_text_font(val, font_for(fs), LV_PART_MAIN);
        lv_obj_align(val, ta, 0, 0);
        t.valLbl = val;
    } else if (t.kind == "lv_led") {
        /* 18px dot (.lv-led-dot): accent when the value is > 0, else slate
         * #475569, with a soft glow. */
        lv_align_t ia = make_align(t.iconAlignX, t.iconAlignY);
        lv_obj_t* dot = lv_led_create(card);
        lv_obj_set_size(dot, 18, 18);
        lv_obj_align(dot, ia, 0, 0);
        lv_led_set_color(dot, accent);
        lv_led_set_brightness(dot, 255);
        lv_obj_set_style_shadow_width(dot, 12, LV_PART_MAIN);
        lv_obj_set_style_shadow_spread(dot, 0, LV_PART_MAIN);
        lv_obj_set_style_shadow_offset_x(dot, 0, LV_PART_MAIN);
        lv_obj_set_style_shadow_offset_y(dot, 0, LV_PART_MAIN);
        lv_obj_set_style_shadow_color(dot, accent, LV_PART_MAIN);
        lv_obj_set_style_shadow_opa(dot, LV_OPA_40, LV_PART_MAIN);
        lv_obj_set_scrollable(dot, false);
        t.gauge = dot;

        /* Value caption (.lv-caption) in the text layer. */
        lv_align_t ta = make_align(t.textAlignX, t.textAlignY);
        lv_obj_t* cap = lv_label_create(card);
        lv_label_set_text(cap, "--");
        lv_obj_set_style_text_color(cap, fg, LV_PART_MAIN);
        lv_obj_set_style_text_font(cap, font_for(t.fontSize), LV_PART_MAIN);
        lv_obj_set_style_text_letter_space(cap, 1, LV_PART_MAIN);
        lv_obj_align(cap, ta, 0, 0);
        t.capLbl = cap;
    } else {
        /* default lv_label: value text only (.lv-val). */
        lv_align_t ta = make_align(t.textAlignX, t.textAlignY);
        lv_obj_t* val = lv_label_create(card);
        lv_label_set_text(val, "--");
        lv_obj_set_style_text_color(val, fg, LV_PART_MAIN);
        lv_obj_set_style_text_font(val, font_for(t.fontSize), LV_PART_MAIN);
        lv_obj_align(val, ta, 0, 0);
        t.valLbl = val;
    }

    /* Header (.lv-header): uppercase, top-left, 80% opacity. Created last so
     * it draws above the inner layers (z-index 3 in the agent). */
    if (t.label.length()) {
        lv_obj_t* hdr = lv_label_create(card);
        lv_label_set_text(hdr, upper(t.label).c_str());
        lv_obj_set_style_text_color(hdr, fg, LV_PART_MAIN);
        lv_obj_set_style_text_font(hdr, &lv_font_montserrat_12, LV_PART_MAIN);
        lv_obj_set_style_text_opa(hdr, LV_OPA_80, LV_PART_MAIN);
        lv_obj_set_style_text_letter_space(hdr, 1, LV_PART_MAIN);
        lv_obj_align(hdr, LV_ALIGN_TOP_LEFT, -1, -3);  /* 7,5 from card edge */
    }
}

static void build_page(Page& pg) {
    /* Reuse an existing screen: the fixed "Stato" page is pre-built by
     * build_status_page() (with its own screen + labels) and appended to
     * g_pages BEFORE this loop runs. Recreating pg.screen here would orphan
     * that screen and leave the status page blank. */
    if (!pg.screen) {
        pg.screen = lv_obj_create(NULL);
        lv_obj_set_style_bg_color(pg.screen, lv_color_hex(0x0b0f19), LV_PART_MAIN);
        lv_obj_set_style_bg_opa(pg.screen, LV_OPA_COVER, LV_PART_MAIN);
        lv_obj_set_scrollable(pg.screen, false);
    }

    int cols = (pg.cols > 0) ? pg.cols : 4;
    int rows = (pg.rows > 0) ? pg.rows : 3;
    int avail_w = SCREEN_W - 2 * GRID_MARGIN - (cols - 1) * GRID_GAP;
    int avail_h = SCREEN_H - 2 * GRID_MARGIN - (rows - 1) * GRID_GAP;
    int cell_w = avail_w / cols;
    int cell_h = avail_h / rows;

    for (auto& t : pg.tiles) build_tile(pg.screen, t, cell_w, cell_h);
    for (auto& t : pg.tiles) update_tile_value(t);
}

/* ------------------------------------------------------------------ */
/* Overlay: page dots only (gear + LED moved to the fixed Stato page)  */
/* ------------------------------------------------------------------ */

static void update_dots() {
    for (int i = 0; i < g_dot_count; i++) {
        if (!g_dot_objs[i]) continue;
        bool active = (i == g_active_page);
        lv_obj_set_style_bg_color(g_dot_objs[i],
            active ? lv_color_hex(0x10b981) : lv_color_hex(0x374151), LV_PART_MAIN);
        lv_obj_set_size(g_dot_objs[i], active ? 10 : 8, active ? 10 : 8);
    }
}

static void build_overlay() {
    /* Delete any previous overlay first: on manifest refresh build_overlay()
     * runs again and duplicate dot rows would stack up otherwise. */
    if (g_overlay) {
        lv_obj_del(g_overlay);
        g_overlay = nullptr;
    }
    for (int i = 0; i < 16; i++) g_dot_objs[i] = nullptr;
    g_dot_count = 0;

    g_overlay = lv_obj_create(lv_layer_top());
    lv_obj_set_size(g_overlay, SCREEN_W, SCREEN_H);
    lv_obj_set_pos(g_overlay, 0, 0);
    lv_obj_set_style_bg_opa(g_overlay, LV_OPA_TRANSP, LV_PART_MAIN);
    lv_obj_set_style_border_width(g_overlay, 0, LV_PART_MAIN);
    lv_obj_set_style_pad_all(g_overlay, 0, LV_PART_MAIN);
    lv_obj_set_scrollable(g_overlay, false);
    lv_obj_set_clickable(g_overlay, false);

    /* page dots (bottom-center) */
    g_dot_count = (int)g_pages.size();
    if (g_dot_count > 16) g_dot_count = 16;
    for (int i = 0; i < g_dot_count; i++) {
        lv_obj_t* dot = lv_obj_create(g_overlay);
        lv_obj_set_size(dot, 8, 8);
        lv_obj_set_style_radius(dot, 4, LV_PART_MAIN);
        lv_obj_set_style_bg_color(dot, lv_color_hex(0x374151), LV_PART_MAIN);
        lv_obj_set_style_border_width(dot, 0, LV_PART_MAIN);
        lv_obj_set_scrollable(dot, false);
        lv_obj_align(dot, LV_ALIGN_BOTTOM_MID, (i - (g_dot_count - 1) / 2) * 16, 0);  /* inside the margin */
        g_dot_objs[i] = dot;
    }
    update_dots();
}

/* ------------------------------------------------------------------ */
/* Fixed "Stato" page: always the LAST page, shows connection info     */
/* ------------------------------------------------------------------ */

static void status_wifi_click_cb(lv_event_t* e) {
    g_deck_reconfig_wifi = true;
}

static void status_pair_click_cb(lv_event_t* e) {
    g_deck_repair = true;
}

/* While offline, ask the agent whether it still accepts our token: a revoked
 * deck gets 401 (a fake or missing agent gives nothing and changes nothing). */
static void check_still_paired() {
    if (g_agent_host[0] == 0) return;
    HTTPClient http;
    http.setConnectTimeout(1000);
    http.setTimeout(1500);
    http.begin(String("http://") + g_agent_host + ":" + String(g_agent_port) +
               "/api/pages?token=" + g_agent_token);
    int code = http.GET();
    http.end();
    if (code == 401) {
        Serial.println("[deck] token rejected: pairing revoked");
        g_deck_unpaired = true;
    }
}

static void build_status_page() {
    Page pg;
    pg.pageId = STATUS_PAGE_ID;
    pg.title  = "Stato";
    pg.cols   = 1;
    pg.rows   = 1;
    pg.screen = lv_obj_create(NULL);
    lv_obj_set_style_bg_color(pg.screen, lv_color_hex(0x0b0f19), LV_PART_MAIN);
    lv_obj_set_style_bg_opa(pg.screen, LV_OPA_COVER, LV_PART_MAIN);
    lv_obj_set_scrollable(pg.screen, false);

    lv_obj_t* title = lv_label_create(pg.screen);
    lv_label_set_text(title, "Stato connessione");
    lv_obj_set_style_text_color(title, lv_color_hex(0x9ca3af), LV_PART_MAIN);
    lv_obj_set_style_text_font(title, &lv_font_montserrat_16, LV_PART_MAIN);
    lv_obj_align(title, LV_ALIGN_TOP_MID, 0, 14);

    auto make_row = [&](const char* key, lv_obj_t** out) {
        lv_obj_t* k = lv_label_create(pg.screen);
        lv_label_set_text(k, key);
        lv_obj_set_style_text_color(k, lv_color_hex(0x6b7280), LV_PART_MAIN);
        lv_obj_set_style_text_font(k, &lv_font_montserrat_14, LV_PART_MAIN);
        lv_obj_align(k, LV_ALIGN_TOP_LEFT, 24, 0);
        lv_obj_t* v = lv_label_create(pg.screen);
        lv_label_set_text(v, "-");
        lv_obj_set_style_text_color(v, lv_color_hex(0xf8fafc), LV_PART_MAIN);
        lv_obj_set_style_text_font(v, &lv_font_montserrat_14, LV_PART_MAIN);
        lv_obj_align(v, LV_ALIGN_TOP_RIGHT, -24, 0);
        *out = v;
        return k;
    };

    lv_obj_t* k1 = make_row("WiFi", &g_st_wifi);
    lv_obj_align(k1, LV_ALIGN_TOP_LEFT, 24, 48);
    lv_obj_align(g_st_wifi, LV_ALIGN_TOP_RIGHT, -24, 48);
    lv_obj_t* k2 = make_row("IP", &g_st_ip);
    lv_obj_align(k2, LV_ALIGN_TOP_LEFT, 24, 76);
    lv_obj_align(g_st_ip, LV_ALIGN_TOP_RIGHT, -24, 76);
    lv_obj_t* k3 = make_row("RSSI", &g_st_rssi);
    lv_obj_align(k3, LV_ALIGN_TOP_LEFT, 24, 104);
    lv_obj_align(g_st_rssi, LV_ALIGN_TOP_RIGHT, -24, 104);
    lv_obj_t* k4 = make_row("Agent WS", &g_st_ws);
    lv_obj_align(k4, LV_ALIGN_TOP_LEFT, 24, 132);
    lv_obj_align(g_st_ws, LV_ALIGN_TOP_RIGHT, -24, 132);
    lv_obj_t* k5 = make_row("Uptime", &g_st_uptime);
    lv_obj_align(k5, LV_ALIGN_TOP_LEFT, 24, 160);
    lv_obj_align(g_st_uptime, LV_ALIGN_TOP_RIGHT, -24, 160);
    lv_obj_t* k6 = make_row("Heap", &g_st_heap);
    lv_obj_align(k6, LV_ALIGN_TOP_LEFT, 24, 188);
    lv_obj_align(g_st_heap, LV_ALIGN_TOP_RIGHT, -24, 188);

    lv_obj_t* btn = lv_button_create(pg.screen);
    lv_obj_set_size(btn, 140, 40);
    lv_obj_align(btn, LV_ALIGN_BOTTOM_LEFT, 24, -24);
    lv_obj_set_style_bg_color(btn, lv_color_hex(0x1f2937), LV_PART_MAIN);
    lv_obj_set_style_radius(btn, 10, LV_PART_MAIN);
    lv_obj_set_style_border_width(btn, 0, LV_PART_MAIN);
    lv_obj_t* bl = lv_label_create(btn);
    lv_label_set_text(bl, "WiFi Setup");
    lv_obj_set_style_text_color(bl, lv_color_hex(0xf8fafc), LV_PART_MAIN);
    lv_obj_center(bl);
    lv_obj_add_event_cb(btn, status_wifi_click_cb, LV_EVENT_CLICKED, NULL);

    lv_obj_t* pbtn = lv_button_create(pg.screen);
    lv_obj_set_size(pbtn, 140, 40);
    lv_obj_align(pbtn, LV_ALIGN_BOTTOM_RIGHT, -24, -24);
    lv_obj_set_style_bg_color(pbtn, lv_color_hex(0x1f2937), LV_PART_MAIN);
    lv_obj_set_style_radius(pbtn, 10, LV_PART_MAIN);
    lv_obj_set_style_border_width(pbtn, 0, LV_PART_MAIN);
    lv_obj_t* pl = lv_label_create(pbtn);
    lv_label_set_text(pl, "Associa");
    lv_obj_set_style_text_color(pl, lv_color_hex(0xf8fafc), LV_PART_MAIN);
    lv_obj_center(pl);
    lv_obj_add_event_cb(pbtn, status_pair_click_cb, LV_EVENT_CLICKED, NULL);

    g_pages.push_back(pg);
}

/* Append the fixed Stato page as the LAST page (idempotent: removes any
 * previously appended status page first). Called after every manifest load. */
static void append_status_page() {
    for (size_t i = 0; i < g_pages.size(); i++) {
        if (g_pages[i].pageId == STATUS_PAGE_ID) {
            if (g_pages[i].screen) lv_obj_del(g_pages[i].screen);
            g_pages.erase(g_pages.begin() + i);
            break;
        }
    }
    build_status_page();
}

/* Refresh the status labels ~1 Hz. */
static void update_status_page() {
    uint32_t now = millis();
    if (now - g_st_last_ms < 1000) return;
    g_st_last_ms = now;

    char buf[64];
    if (g_st_wifi) {
        wl_status_t st = WiFi.status();
        const char* ssid = (st == WL_CONNECTED) ? WiFi.SSID().c_str() : "-";
        snprintf(buf, sizeof(buf), "%s", ssid);
        lv_label_set_text(g_st_wifi, buf);
    }
    if (g_st_ip) {
        if (WiFi.status() == WL_CONNECTED)
            snprintf(buf, sizeof(buf), "%s", WiFi.localIP().toString().c_str());
        else
            snprintf(buf, sizeof(buf), "-");
        lv_label_set_text(g_st_ip, buf);
    }
    if (g_st_rssi) {
        if (WiFi.status() == WL_CONNECTED)
            snprintf(buf, sizeof(buf), "%d dBm", WiFi.RSSI());
        else
            snprintf(buf, sizeof(buf), "-");
        lv_label_set_text(g_st_rssi, buf);
    }
    if (g_st_ws) {
        snprintf(buf, sizeof(buf), "%s", g_ws_connected ? "connesso" : "offline");
        lv_label_set_text(g_st_ws, buf);
    }
    if (g_st_uptime) {
        uint32_t s = now / 1000;
        snprintf(buf, sizeof(buf), "%02u:%02u:%02u",
                 (unsigned)(s / 3600), (unsigned)((s / 60) % 60), (unsigned)(s % 60));
        lv_label_set_text(g_st_uptime, buf);
    }
    if (g_st_heap) {
        snprintf(buf, sizeof(buf), "%u KB", (unsigned)(ESP.getFreeHeap() / 1024));
        lv_label_set_text(g_st_heap, buf);
    }
}

/* ------------------------------------------------------------------ */
/* Page navigation (swipe)                                             */
/* ------------------------------------------------------------------ */

static void show_page(int idx, lv_screen_load_anim_t anim) {
    if (idx < 0 || idx >= (int)g_pages.size()) return;
    g_active_page = idx;
    lv_screen_load_anim(g_pages[idx].screen, anim, ANIM_MS, 0, false);
    update_dots();
}

/* ------------------------------------------------------------------ */
/* WebSocket                                                           */
/* ------------------------------------------------------------------ */

static void apply_state_patch(JsonVariant values) {
    if (values.isNull()) return;
    for (JsonPair kv : values.as<JsonObject>()) {
        String key(kv.key().c_str());
        String val = json_to_str(kv.value());
        auto it = g_values.find(key);
        if (it != g_values.end() && it->second == val) continue;
        g_values[key] = val;
        for (auto& pg : g_pages)
            for (auto& t : pg.tiles)
                if (t.stateKey == key) update_tile_value(t);
    }
}

static void ws_event(WStype_t type, uint8_t* payload, size_t len) {
    switch (type) {
        case WStype_CONNECTED:
            Serial.println("[deck] WS connected");
            g_ws_connected = true;
            /* Fetch outside the callback (deck_loop). Only the Stato page
             * present = the agent was unreachable at boot: load the layout. */
            if (g_pages.size() <= 1) g_pending_manifest_refresh = true;
            else g_pending_values_refresh = true;
            break;
        case WStype_DISCONNECTED:
            Serial.println("[deck] WS disconnected");
            g_ws_connected = false;
            break;
        case WStype_TEXT: {
            JsonDocument doc;
            if (deserializeJson(doc, payload, len) != DeserializationError::Ok) break;
            const char* mtype = doc["type"] | "";
            if (strcmp(mtype, "state_patch") == 0) {
                apply_state_patch(doc["values"]);
                g_patch_count++;
                static uint32_t last_log = 0;
                if (millis() - last_log > 5000) {
                    last_log = millis();
                    Serial.printf("[deck] patches applied: %u\n", (unsigned)g_patch_count);
                }
            } else if (strcmp(mtype, "manifest_updated") == 0) {
                g_pending_manifest_refresh = true;
            }
            /* ack / settings_updated: ignored */
            break;
        }
        default:
            break;
    }
}

static void ws_begin() {
    String path = String("/ws?token=") + g_agent_token;
    g_ws.begin(g_agent_host, g_agent_port, path.c_str());
    g_ws.onEvent(ws_event);
    g_ws.setReconnectInterval(5000);      /* the library reconnects by itself */
    g_ws.enableHeartbeat(15000, 3000, 2); /* detect half-open sockets */
}

/* ------------------------------------------------------------------ */
/* Public API                                                          */
/* ------------------------------------------------------------------ */

/* Free screens and icon buffers of all pages. */
static void free_pages() {
    for (auto& pg : g_pages) {
        if (pg.screen) lv_obj_delete(pg.screen);
        for (auto& t : pg.tiles) {
            if (t.iconDsc) { free((void*)t.iconBuf); free(t.iconDsc); }
        }
    }
    g_pages.clear();
}

/* Load layout + values and build the screens. If the agent is unreachable only
 * the Stato page is built; the layout is loaded when the WS connects. */
static void load_deck(int keep, lv_screen_load_anim_t anim, uint32_t ms) {
    bool ok = fetch_manifests();
    if (!ok) { Serial.println("[deck] agent unreachable"); g_pages.clear(); }
    append_status_page();
    if (ok) fetch_values();
    for (auto& pg : g_pages) build_page(pg);
    if (keep < 0 || keep >= (int)g_pages.size()) keep = 0;
    g_active_page = keep;
    build_overlay();
    lv_screen_load_anim(g_pages[keep].screen, anim, ms, 0, false);
}

void deck_init() {
    load_deck(0, LV_SCREEN_LOAD_ANIM_FADE_IN, ANIM_MS);
    ws_begin();
    Serial.println("[deck] init done");
}

bool deck_online() { return g_ws_connected; }

void deck_loop() {
    g_ws.loop();

    /* Re-discover the agent if the WS has been down for a while (DHCP change). */
    if (!g_ws_connected) {
        if (g_ws_down_since == 0) g_ws_down_since = millis();
        if (millis() - g_ws_down_since > 20000 && millis() - g_last_discover > 30000) {
            g_last_discover = millis();
            Serial.println("[deck] WS down >20s, re-discovering agent");
            if (agent_discover(1500)) {
                g_ws.disconnect();
                ws_begin();
                g_pending_manifest_refresh = true;  /* rebuild against the new endpoint */
            }
        }
        static uint32_t last_auth_check = 0;
        if (millis() - g_ws_down_since > 5000 && millis() - last_auth_check > 30000) {
            last_auth_check = millis();
            check_still_paired();
        }
    } else {
        g_ws_down_since = 0;
    }

    /* rebuild after a layout edit */
    if (g_pending_manifest_refresh) {
        g_pending_manifest_refresh = false;
        g_pending_values_refresh = false;
        Serial.println("[deck] manifest updated, rebuilding");
        static lv_obj_t* blank = nullptr;  /* never delete the active screen */
        if (!blank) blank = lv_obj_create(NULL);
        int keep = g_active_page;
        lv_screen_load(blank);
        free_pages();
        load_deck(keep, LV_SCREEN_LOAD_ANIM_NONE, 0);
    }

    /* one-shot resync after (re)connect; no periodic blocking HTTP */
    if (g_pending_values_refresh) {
        g_pending_values_refresh = false;
        if (fetch_values()) refresh_all_tiles();
    }

    /* swipe between pages — always flips, even when the gesture starts on a
     * bar/arc/LED gauge (pages are not scrollable, so a drag can never slide
     * the page content; ignoring it only made the deck feel unresponsive). */
    if (g_swipe_pending != 0) {
        int8_t dir = g_swipe_pending;
        g_swipe_pending = 0;
        /* The click that follows a swipe must be swallowed exactly once. */
        g_suppress_click = true;
        int next = g_active_page + (dir > 0 ? 1 : -1);
        if (next >= 0 && next < (int)g_pages.size()) {
            show_page(next, dir > 0 ? LV_SCREEN_LOAD_ANIM_MOVE_LEFT
                                    : LV_SCREEN_LOAD_ANIM_MOVE_RIGHT);
        }
    }

    update_status_page();
}

void deck_deinit() {
    /* Keep LVGL's active screen valid: load a blank placeholder BEFORE deleting
     * the deck screens. Deleting the active screen directly makes LVGL warn
     * "the active screen was deleted" / "there is no active screen". The
     * placeholder is created once and reused, so it never leaks. */
    static lv_obj_t* s_placeholder = nullptr;
    if (!s_placeholder) {
        s_placeholder = lv_obj_create(NULL);
        lv_obj_set_style_bg_color(s_placeholder, lv_color_hex(0x0f172a), LV_PART_MAIN);
        lv_obj_set_style_bg_opa(s_placeholder, LV_OPA_COVER, LV_PART_MAIN);
    }
    lv_screen_load(s_placeholder);

    free_pages();
    if (g_overlay) { lv_obj_delete(g_overlay); g_overlay = nullptr; }
    for (int i = 0; i < 16; i++) g_dot_objs[i] = nullptr;
    g_dot_count = 0;
    g_st_wifi = g_st_ip = g_st_rssi = nullptr;
    g_st_ws = g_st_uptime = g_st_heap = nullptr;
    g_st_last_ms = 0;
    g_values.clear();
    g_active_page = 0;
    g_ws_connected = false;
    g_ws.disconnect();
}

void deck_overlay_visible(bool visible) {
    if (!g_overlay) return;
    lv_obj_set_hidden(g_overlay, !visible);
}
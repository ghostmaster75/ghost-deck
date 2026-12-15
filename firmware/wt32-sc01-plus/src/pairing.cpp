/* pairing.cpp — PIN entry screen. ASCII only: the default font has no accents. */

#include "pairing.h"
#include "lvgl.h"
#include <string.h>

static lv_obj_t* s_scr    = nullptr;
static lv_obj_t* s_ta     = nullptr;
static lv_obj_t* s_status = nullptr;
static lv_obj_t* s_kb     = nullptr;
static void    (*s_on_wifi)(void) = nullptr;
static bool      s_submit = false;

static void on_ready(lv_event_t* e) { (void)e; s_submit = true; }
static void on_wifi_click(lv_event_t* e) { (void)e; if (s_on_wifi) s_on_wifi(); }

static lv_obj_t* label(const char* text, const lv_font_t* font, uint32_t color) {
    lv_obj_t* l = lv_label_create(s_scr);
    lv_label_set_text(l, text);
    lv_obj_set_style_text_font(l, font, LV_PART_MAIN);
    lv_obj_set_style_text_color(l, lv_color_hex(color), LV_PART_MAIN);
    return l;
}

static void build() {
    s_scr = lv_obj_create(NULL);
    lv_obj_set_style_bg_color(s_scr, lv_color_hex(0x0f172a), LV_PART_MAIN);
    lv_obj_set_style_bg_opa(s_scr, LV_OPA_COVER, LV_PART_MAIN);
    lv_obj_set_scrollable(s_scr, false);

    lv_obj_align(label("Associa il deck al PC", &lv_font_montserrat_16, 0xf8fafc), LV_ALIGN_TOP_LEFT, 12, 8);
    lv_obj_align(label("Sul PC: Settings > Associa dispositivo", &lv_font_montserrat_14, 0x9ca3af), LV_ALIGN_TOP_LEFT, 12, 32);

    s_ta = lv_textarea_create(s_scr);
    lv_textarea_set_one_line(s_ta, true);
    lv_textarea_set_max_length(s_ta, 6);
    lv_textarea_set_accepted_chars(s_ta, "0123456789");
    lv_textarea_set_placeholder_text(s_ta, "PIN a 6 cifre");
    lv_obj_set_width(s_ta, 190);
    lv_obj_align(s_ta, LV_ALIGN_TOP_LEFT, 12, 60);

    s_status = label("", &lv_font_montserrat_14, 0xfbbf24);
    lv_obj_align(s_status, LV_ALIGN_TOP_LEFT, 12, 104);

    lv_obj_t* btn = lv_button_create(s_scr);
    lv_obj_set_size(btn, 110, 36);
    lv_obj_align(btn, LV_ALIGN_TOP_RIGHT, -12, 8);
    lv_obj_t* bl = lv_label_create(btn);
    lv_label_set_text(bl, "WiFi Setup");
    lv_obj_center(bl);
    lv_obj_add_event_cb(btn, on_wifi_click, LV_EVENT_CLICKED, NULL);

    s_kb = lv_keyboard_create(s_scr);
    lv_keyboard_set_mode(s_kb, LV_KEYBOARD_MODE_NUMBER);
    lv_keyboard_set_textarea(s_kb, s_ta);
    lv_obj_add_event_cb(s_kb, on_ready, LV_EVENT_READY, NULL);
}

void pairing_show(void (*on_wifi)(void)) {
    s_on_wifi = on_wifi;
    if (!s_scr) build();
    lv_textarea_set_text(s_ta, "");
    lv_label_set_text(s_status, "");
    s_submit = false;
    lv_screen_load(s_scr);
}

void pairing_set_status(const char* text) {
    if (s_status) {
        lv_label_set_text(s_status, text);
        lv_refr_now(NULL);   /* shown before the next blocking network call */
    }
}

bool pairing_idle(void) {
    return !s_ta || strlen(lv_textarea_get_text(s_ta)) == 0;
}

bool pairing_take_pin(char* out) {
    if (!s_submit) return false;
    s_submit = false;
    const char* pin = lv_textarea_get_text(s_ta);
    if (strlen(pin) != 6) {
        pairing_set_status("Servono 6 cifre");
        return false;
    }
    strlcpy(out, pin, 8);
    return true;
}

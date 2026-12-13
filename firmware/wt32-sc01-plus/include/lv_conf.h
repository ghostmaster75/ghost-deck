/* lv_conf.h — minimal explicit overrides for LVGL 9.6 (WT32-SC01 Plus firmware).
 *
 * LVGL 9.6 uses lv_conf_internal.h with #ifndef guards: any macro defined here
 * wins over the built-in default. We only override what the GhostDeck firmware
 * actually needs; everything else keeps the LVGL default.
 *
 * Included via -DLV_CONF_INCLUDE_SIMPLE -I include  →  #include "lv_conf.h"
 */
#ifndef LV_CONF_H
#define LV_CONF_H

/* ---- Memory -------------------------------------------------------------
 * LVGL internal heap (widget/style/anim allocations). 96 KB internal RAM is
 * comfortable for an 11-tile dashboard. Draw buffers are allocated separately
 * in main.cpp via heap_caps_malloc (PSRAM-first). */
#define LV_MEM_SIZE (96 * 1024)

/* ---- Color --------------------------------------------------------------
 * LV_COLOR_DEPTH is deprecated in 9.6; LV_COLOR_FORMAT_DEFAULT replaces it.
 * RGB565 (2 bytes/px) matches the ST7796 i80 panel. The flush callback in
 * main.cpp byte-swaps on write (swap=true) because the panel expects
 * big-endian. If colors look byte-swapped on hardware, switch to
 * LV_COLOR_FORMAT_RGB565_SWAPPED and pass swap=false instead. */
#define LV_COLOR_FORMAT_DEFAULT LV_COLOR_FORMAT_RGB565

/* ---- Animation ----------------------------------------------------------
 * Default duration for LV_ANIM_ON transitions (bar/arc value changes).
 * Requirement: ~300 ms. */
#define LV_ANIM_TIME 300

/* ---- Widgets used by the deck renderer ----------------------------------
 * Explicitly enabled so the build never depends on a default flip. */
#define LV_USE_OBJ   1
#define LV_USE_BUTTON 1
#define LV_USE_BAR    1
#define LV_USE_ARC    1
#define LV_USE_LABEL  1
#define LV_USE_LED    1

/* ---- Widgets used by the WiFi provisioning screen -----------------------
 * keyboard  : on-screen keyboard for the password field
 * textarea  : the password input the keyboard targets
 * list      : scrollable list of scanned networks */
#define LV_USE_KEYBOARD 1
#define LV_USE_TEXTAREA 1
#define LV_USE_LIST     1

/* ---- Fonts --------------------------------------------------------------
 * Montserrat sizes used for tile labels / values / clock. */
#define LV_FONT_MONTSERRAT_12 1
#define LV_FONT_MONTSERRAT_14 1
#define LV_FONT_MONTSERRAT_16 1
#define LV_FONT_MONTSERRAT_20 1
#define LV_FONT_MONTSERRAT_24 1
#define LV_FONT_MONTSERRAT_28 1
#define LV_FONT_MONTSERRAT_32 1
#define LV_FONT_MONTSERRAT_40 1
#define LV_FONT_MONTSERRAT_48 1

/* ---- Logging (bring-up) -------------------------------------------------
 * Route LVGL logs to the serial console at WARN level while debugging.
 * Lower LV_LOG_LEVEL to INFO/TRACE for deeper tracing, or set LV_USE_LOG 0
 * for the production build. */
#define LV_USE_LOG    1
#define LV_LOG_LEVEL  LV_LOG_LEVEL_WARN
#define LV_LOG_PRINTF 1

#endif /*LV_CONF_H*/
/* hal.h — hardware abstraction for the WT32-SC01 Plus.
 *
 * Owns the LovyanGFX panel (ST7796U i80 + FT6336U touch + PWM backlight),
 * the LVGL display driver (partial-render, RGB565), the tick source and the
 * pointer input device (with swipe detection). Everything else (wifi, deck)
 * builds on top of the globals exposed here. */
#pragma once

#include <LovyanGFX.hpp>
#include <lvgl.h>

/* Concrete panel class for the WT32-SC01 Plus. The constructor (in hal.cpp)
 * wires the 8-bit parallel bus, ST7796 panel, PWM backlight and FT6336U touch
 * using the board's exact pin map. */
class LGFX : public lgfx::LGFX_Device {
  lgfx::Bus_Parallel8 _bus_instance;
  lgfx::Panel_ST7796  _panel_instance;
  lgfx::Touch_FT5x06  _touch_instance;
  lgfx::Light_PWM     _light_instance;
 public:
  LGFX(void);
};

extern LGFX* lcd;              /* the panel instance (created in hal_init)   */
extern lv_display_t* lv_disp;  /* the LVGL display driver                    */

/* Initialise display + LVGL + touch + tick. Call once from setup(). */
void hal_init(void);

/* Swipe state, written by the touch read callback and consumed by the main
 * loop. g_swipe_pending: +1 = swipe left (next page), -1 = swipe right
 * (previous page), 0 = none. g_suppress_click is set together with a swipe so
 * button handlers can ignore the click that accompanies the gesture. */
extern volatile int8_t  g_swipe_pending;
extern volatile bool    g_suppress_click;

/* Backlight on/off; LVGL keeps running underneath. */
void hal_screen_set(bool on);
/* True if the panel was touched since the last call. */
bool hal_take_touch(void);

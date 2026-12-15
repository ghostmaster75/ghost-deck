/* hal.cpp — hardware abstraction implementation for the WT32-SC01 Plus.
 *
 * Wires the LovyanGFX panel (ST7796U i80 8-bit parallel + FT6336U I2C touch +
 * PWM backlight) using the board's exact pin map, then brings up LVGL with a
 * partial-render RGB565 display driver, a millis() tick source and a pointer
 * input device that also detects horizontal swipes for page changes. */

#include "hal.h"
#include "config.h"

#include <Esp.h>
#include <lgfx/v1/platforms/esp32s3/Bus_Parallel8.hpp>

/* ---------------------------------------------------------------------------
 * Panel instance. The constructor configures the 8-bit parallel bus, the
 * ST7796 panel, the PWM backlight and the FT6336U touch controller with the
 * WT32-SC01 Plus pin map (verified against the board schematic / LovyanGFX
 * Plus sample). */
LGFX::LGFX(void) {
  {
    auto cfg = _bus_instance.config();
    cfg.freq_write = 40000000;   /* 40 MHz parallel write */
    cfg.pin_wr     = 47;
    cfg.pin_rd     = -1;         /* no read line (write-only display) */
    cfg.pin_rs     = 0;          /* D/C */
    cfg.pin_d0     = 9;
    cfg.pin_d1     = 46;
    cfg.pin_d2     = 3;
    cfg.pin_d3     = 8;
    cfg.pin_d4     = 18;
    cfg.pin_d5     = 17;
    cfg.pin_d6     = 16;
    cfg.pin_d7     = 15;
    _bus_instance.config(cfg);
    _panel_instance.setBus(&_bus_instance);
  }
  {
    auto cfg = _panel_instance.config();
    cfg.pin_cs   = -1;           /* CS tied low on this board */
    cfg.pin_rst  = 4;
    cfg.pin_busy = -1;
    cfg.invert   = true;         /* ST7796U needs inversion on */
    cfg.rgb_order = false;
    cfg.readable = false;
    cfg.dummy_read_bits = 1;
    _panel_instance.config(cfg);
  }
  {
    auto cfg = _light_instance.config();
    cfg.pin_bl      = 45;
    cfg.freq        = 44100;
    cfg.pwm_channel = 7;
    _light_instance.config(cfg);
    _panel_instance.setLight(&_light_instance);
  }
  {
    auto cfg = _touch_instance.config();
    cfg.x_max      = 319;
    cfg.y_max      = 479;        /* Plus panel is 320x480 native (portrait) */
    /* pin_int = -1 -> pure I2C polling. The FT5x06 driver gates every read on
     * the INT pin (GPIO 7) and returns "no touch" whenever it thinks the pin is
     * in the released state; if that line is not the real FT6336U INT (or its
     * polarity is inverted) getTouch() would always report 0 and no widget would
     * ever react. Polling over I2C sidesteps the gate entirely. */
    cfg.pin_int    = -1;
    cfg.bus_shared = true;       /* touch shares the i80 bus with the panel */
    cfg.i2c_port   = 1;
    cfg.i2c_addr   = 0x38;
    cfg.pin_sda    = 6;
    cfg.pin_scl    = 5;
    cfg.freq       = 400000;
    _touch_instance.config(cfg);
    _panel_instance.setTouch(&_touch_instance);
  }
  setPanel(&_panel_instance);
}

/* ---------------------------------------------------------------------------
 * Globals exposed to the rest of the firmware. */
LGFX*          lcd         = nullptr;
lv_display_t*  lv_disp     = nullptr;
volatile int8_t  g_swipe_pending  = 0;
volatile bool    g_suppress_click = false;

/* Touch tracking for swipe detection (written from the LVGL read callback). */
static bool     g_touch_active = false;
static int32_t  g_touch_start_x = 0;
static int32_t  g_touch_start_y = 0;
static int32_t  g_touch_last_x  = 0;
static int32_t  g_touch_last_y  = 0;

/* Draw buffers (internal RAM first, PSRAM fallback). */
static uint16_t* g_draw_buf1 = nullptr;
static uint16_t* g_draw_buf2 = nullptr;

/* ---------------------------------------------------------------------------
 * LVGL tick source: millis(). */
static uint32_t lv_tick_cb(void) {
  return (uint32_t)millis();
}

/* ---------------------------------------------------------------------------
 * LVGL flush callback: push the rendered area to the panel. writePixels with
 * swap=true byte-swaps each RGB565 value because the ST7796 i80 bus expects
 * big-endian. writePixels is blocking here (no DMA), so we signal ready
 * immediately. */
static void lv_flush_cb(lv_display_t* disp, const lv_area_t* area, uint8_t* px_map) {
  uint32_t w = lv_area_get_width(area);
  uint32_t h = lv_area_get_height(area);
  lcd->startWrite();
  lcd->setAddrWindow(area->x1, area->y1, (int32_t)w, (int32_t)h);
  lcd->writePixels((const uint16_t*)px_map, (int32_t)(w * h), true);
  lcd->endWrite();
  lv_display_flush_ready(disp);
}

/* ---------------------------------------------------------------------------
 * LVGL pointer input read callback. Reports touch position/state and detects
 * horizontal swipes (|dx| > threshold and |dx| > |dy|) for page changes. */
static bool g_screen_on     = true;
static bool g_touched       = false;  /* read and cleared by hal_take_touch() */
static bool g_swallow_touch = false;  /* the touch that wakes must not click */

void hal_screen_set(bool on) {
  if (on == g_screen_on) return;
  g_screen_on = on;
  lcd->setBrightness(on ? 255 : 0);
}

bool hal_take_touch(void) {
  bool touched = g_touched;
  g_touched = false;
  return touched;
}

static void lv_touch_read_cb(lv_indev_t* indev, lv_indev_data_t* data) {
  lgfx::touch_point_t tp;
  uint_fast8_t n = lcd->getTouch(&tp, 1);

  bool pressed = n > 0 && tp.x >= 0 && tp.y >= 0;
  if (pressed) g_touched = true;
  if (pressed && !g_screen_on) g_swallow_touch = true;
  if (g_swallow_touch) {
    data->state = LV_INDEV_STATE_RELEASED;
    if (!pressed) g_swallow_touch = false;
    return;
  }

  if (n > 0 && tp.x >= 0 && tp.y >= 0) {
    data->state   = LV_INDEV_STATE_PRESSED;
    data->point.x = tp.x;
    data->point.y = tp.y;
    if (!g_touch_active) {
      g_touch_active  = true;
      g_touch_start_x = tp.x;
      g_touch_start_y = tp.y;
      /* A fresh press always re-arms clicks: g_suppress_click is only meant to
       * swallow the click that FOLLOWS a swipe, never a brand-new tap. */
      g_suppress_click = false;
    }
    g_touch_last_x = tp.x;
    g_touch_last_y = tp.y;
  } else {
    data->state   = LV_INDEV_STATE_RELEASED;
    data->point.x = (lv_coord_t)g_touch_last_x;
    data->point.y = (lv_coord_t)g_touch_last_y;
    if (g_touch_active) {
      g_touch_active = false;
      int32_t dx = g_touch_last_x - g_touch_start_x;
      int32_t dy = g_touch_last_y - g_touch_start_y;
      if (abs(dx) > SWIPE_THRESHOLD && abs(dx) > abs(dy)) {
        /* Swipe left (dx<0) -> next page (+1); swipe right -> previous (-1). */
        g_swipe_pending  = (dx < 0) ? 1 : -1;
        g_suppress_click = true;
      }
    }
  }
}

/* ---------------------------------------------------------------------------
 * Allocate a draw buffer. Internal RAM is tried FIRST on purpose: the i80 bus
 * reads the draw buffer back for every flush, and a PSRAM-resident buffer can
 * return stale/zero pixels (cache coherency) which renders as an all-black
 * screen even though fillScreen() — which never touches the draw buffer —
 * works fine. PSRAM is only used as a fallback if internal RAM is exhausted. */
static uint16_t* alloc_draw_buf(size_t pixels) {
  uint16_t* buf = (uint16_t*)heap_caps_malloc(pixels * sizeof(uint16_t),
                                               MALLOC_CAP_INTERNAL | MALLOC_CAP_8BIT);
  if (buf) {
    Serial.println("[hal] draw buf: INTERNAL");
    return buf;
  }
  buf = (uint16_t*)heap_caps_malloc(pixels * sizeof(uint16_t),
                                     MALLOC_CAP_SPIRAM | MALLOC_CAP_8BIT);
  Serial.println(buf ? "[hal] draw buf: PSRAM" : "[hal] draw buf: ALLOC FAIL");
  return buf;
}

/* ---------------------------------------------------------------------------
 * hal_init: bring up display + LVGL + touch + tick. Call once from setup(). */
void hal_init(void) {
  Serial.printf("[hal] PSRAM size: %u bytes\n", (unsigned)ESP.getPsramSize());

  /* --- Panel --- */
  lcd = new LGFX();
  bool init_ok = lcd->init();
  lcd->setRotation(1);          /* landscape 480x320 */
  lcd->setBrightness(255);

  Serial.printf("[hal] lcd.init()=%s size=%dx%d rot=%d\n",
                init_ok ? "ok" : "FAIL", (int)lcd->width(), (int)lcd->height(), (int)lcd->getRotation());

  /* --- LVGL core --- */
  lv_init();
  lv_tick_set_cb(lv_tick_cb);

  /* --- Display driver --- */
  lv_disp = lv_display_create(SCREEN_W, SCREEN_H);
  lv_display_set_color_format(lv_disp, LV_COLOR_FORMAT_RGB565);

  size_t buf_pixels = (size_t)SCREEN_W * LV_DRAW_BUF_LINES;
  g_draw_buf1 = alloc_draw_buf(buf_pixels);
  g_draw_buf2 = alloc_draw_buf(buf_pixels);
  if (!g_draw_buf1 || !g_draw_buf2) {
    Serial.println("[hal] FATAL: could not allocate LVGL draw buffers");
    /* Keep going with a single-buffer fallback so we at least boot. */
    if (g_draw_buf1) {
      lv_display_set_buffers(lv_disp, g_draw_buf1, nullptr,
                             buf_pixels * sizeof(uint16_t),
                             LV_DISPLAY_RENDER_MODE_PARTIAL);
    }
  } else {
    lv_display_set_buffers(lv_disp, g_draw_buf1, g_draw_buf2,
                           buf_pixels * sizeof(uint16_t),
                           LV_DISPLAY_RENDER_MODE_PARTIAL);
  }
  lv_display_set_flush_cb(lv_disp, lv_flush_cb);

  /* --- Touch input device --- */
  lv_indev_t* indev = lv_indev_create();
  lv_indev_set_type(indev, LV_INDEV_TYPE_POINTER);
  lv_indev_set_read_cb(indev, lv_touch_read_cb);
  lv_indev_set_display(indev, lv_disp);

  Serial.println("[hal] display + LVGL + touch ready");
}
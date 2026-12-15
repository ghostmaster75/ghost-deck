/* pairing.h — on-device PIN entry screen (see agent_discover.h for the protocol). */
#pragma once

#include <stdbool.h>

/* Build (once) and show the PIN screen. on_wifi is called when the user taps
 * "WiFi Setup" (it must not block). */
void pairing_show(void (*on_wifi)(void));

void pairing_set_status(const char* text);

/* True when nothing has been typed: safe to run a blocking network call. */
bool pairing_idle(void);

/* True once, after the user confirmed exactly 6 digits; the PIN is copied to
 * out (at least 8 bytes). With fewer digits a hint is shown and false returned. */
bool pairing_take_pin(char* out);

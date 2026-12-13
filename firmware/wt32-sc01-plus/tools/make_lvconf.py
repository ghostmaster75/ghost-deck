import io, re, os

base = r"C:\Users\ghost\Documents\ghost-deck\firmware\wt32-sc01-plus"
src = os.path.join(base, r".pio\libdeps\wt32-sc01-plus\lvgl\lv_conf_template.h")
dst = os.path.join(base, "include", "lv_conf.h")

with io.open(src, "r", encoding="utf-8") as f:
    t = f.read()

orig = t

# 1. Enable the config gate (line 15)
t = t.replace('#if 0 /*Set it to "1" to enable content*/',
              '#if 1 /*Set it to "1" to enable content*/', 1)

# 2. Byte-swap for i80 ST7796U (flip to 0 if colors look swapped on hardware)
t = t.replace('#define LV_COLOR_16_SWAP 0',
              '#define LV_COLOR_16_SWAP 1', 1)

# 3. Custom tick via Arduino millis()
t = t.replace('#define LV_TICK_CUSTOM 0',
              '#define LV_TICK_CUSTOM 1', 1)

# 4. Enable every even Montserrat size 8..48 so any tile fontSize maps cleanly
for size in range(8, 49, 2):
    t = re.sub(r'#define LV_FONT_MONTSERRAT_%d(\s+)0' % size,
               lambda m, s=size: '#define LV_FONT_MONTSERRAT_%d%s1' % (s, m.group(1)),
               t)

# 5. LVGL object heap (internal RAM). Draw buffers live in PSRAM separately.
t = re.sub(r'#define LV_MEM_SIZE .*',
           '#define LV_MEM_SIZE (64U * 1024U)', t)

os.makedirs(os.path.dirname(dst), exist_ok=True)
with io.open(dst, "w", encoding="utf-8", newline="\n") as f:
    f.write(t)

# Report what changed
changed = sum(1 for a, b in zip(orig.splitlines(), t.splitlines()) if a != b)
print("wrote", dst)
print("bytes:", len(t), "lines changed:", changed)
print("COLOR_16_SWAP:", re.search(r'#define LV_COLOR_16_SWAP (\d)', t).group(1))
print("TICK_CUSTOM:", re.search(r'#define LV_TICK_CUSTOM (\d)', t).group(1))
print("gate:", t.splitlines()[14])
fonts_on = re.findall(r'#define LV_FONT_MONTSERRAT_(\d+)\s+1', t)
print("fonts enabled:", sorted(int(x) for x in fonts_on))
print("MEM_SIZE:", re.search(r'#define LV_MEM_SIZE .*', t).group(0))
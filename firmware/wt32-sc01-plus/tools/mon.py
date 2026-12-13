import serial, sys, time

port = sys.argv[1] if len(sys.argv) > 1 else "COM3"
baud = int(sys.argv[2]) if len(sys.argv) > 2 else 115200
dur = float(sys.argv[3]) if len(sys.argv) > 3 else 20.0

s = serial.Serial(port, baud, timeout=0.2)
# Pulse reset via DTR/RTS (WT32-SC01 Plus auto-reset circuit).
# Keep DTR=False so IO0 stays HIGH -> boot from flash (not bootloader).
# Toggle only RTS to pull EN low then high.
s.setDTR(False)
s.setRTS(True)    # EN low -> reset
time.sleep(0.1)
s.setRTS(False)   # EN high -> boot from flash
time.sleep(0.05)
t0 = time.time()
buf = b""
while time.time() - t0 < dur:
    data = s.read(4096)
    if data:
        buf += data
        sys.stdout.buffer.write(data)
        sys.stdout.buffer.flush()
s.close()
print("\n--- monitor ended ---")

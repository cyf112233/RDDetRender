import math, random, struct, wave

SR = 44100
DUR = 32.5
N = int(SR * DUR)
buf = [0.0] * N

def add(t0, samples, gain=1.0):
    i0 = int(t0 * SR)
    for k, v in enumerate(samples):
        i = i0 + k
        if 0 <= i < N:
            buf[i] += v * gain

def kick():
    out = []
    for k in range(int(0.30 * SR)):
        t = k / SR
        env = math.exp(-t / 0.055)
        freq = 52 + 70 * math.exp(-t / 0.018)
        out.append(math.sin(2 * math.pi * freq * t) * env)
    return out

def hat():
    out = []
    for k in range(int(0.05 * SR)):
        t = k / SR
        out.append(random.uniform(-1, 1) * math.exp(-t / 0.012))
    return out

def pad(dur):
    # A minor: A2 / E3 / A3 / C4, slow tremolo, slight detune
    freqs = [110.0, 164.81, 220.0, 261.63]
    out = []
    for k in range(int(dur * SR)):
        t = k / SR
        attack = min(1.0, t / 0.6)
        release = min(1.0, (dur - t) / 1.2)
        s = 0.0
        for f in freqs:
            s += math.sin(2 * math.pi * f * t)
            s += 0.35 * math.sin(2 * math.pi * (f * 1.004) * t + 0.7)
        trem = 0.85 + 0.15 * math.sin(2 * math.pi * 0.25 * t)
        out.append(s / (len(freqs) * 1.35) * attack * release * trem)
    return out

beat = 60.0 / 120.0
bars = int(DUR / (beat * 4)) + 1
k = kick()
h = hat()
for b in range(bars):
    t = b * beat * 4
    for q in range(4):
        add(t + q * beat, k, 0.55)
    for q in range(4):
        add(t + q * beat + beat / 2, h, 0.10)

add(0.0, pad(DUR), 0.16)

peak = max(abs(v) for v in buf) or 1.0
scale = 0.85 / peak
with wave.open('bed.wav', 'wb') as w:
    w.setnchannels(2)
    w.setsampwidth(2)
    w.setframerate(SR)
    frames = bytearray()
    for i, v in enumerate(buf):
        s = v * scale
        # gentle width: pad-ish left/right offset
        frames += struct.pack('<hh', int(s * 32767), int(s * 32767))
    w.writeframes(bytes(frames))
print('bed.wav', len(buf) / SR, 's')

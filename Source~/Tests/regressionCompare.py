"""Compare two capture tags: python -I regressionCompare.py <capsDir> <tagA> <tagB>
(tags = subfolders written by regressionCapture.cs; PNGs are lossless RGBA so they are compared directly)
Per configuration: identical (byte-exact), differing pixel count, max channel diff, PSNR (RGB).
Writes a diff PNG (abs diff x16) for configurations that differ."""
import math
import os
import sys

import numpy as np
from PIL import Image

W, H = 512, 384
caps, a, b = sys.argv[1], sys.argv[2], sys.argv[3]
names = sorted(n for n in os.listdir(os.path.join(caps, a)) if n.endswith(".png"))
identical = 0
for n in names:
    pa = os.path.join(caps, a, n)
    pb = os.path.join(caps, b, n)
    if not os.path.exists(pb):
        print(f"{n}: missing in {b}")
        continue
    x = np.asarray(Image.open(pa).convert("RGB"), np.int32)
    y = np.asarray(Image.open(pb).convert("RGB"), np.int32)
    d = np.abs(x - y)
    px = int(np.count_nonzero(d.max(axis=2)))
    if px == 0:
        identical += 1
        print(f"{n[:-4]:58s} identical")
        continue
    mse = float((d.astype(np.float64) ** 2).mean())
    psnr = 99.0 if mse == 0 else 10 * math.log10(255 * 255 / mse)
    print(f"{n[:-4]:58s} DIFF px={px} ({px * 100 / x[..., 0].size:.3f}%) max={int(d.max())} psnr={psnr:.1f} dB")
    Image.fromarray(np.clip(d * 16, 0, 255).astype(np.uint8)).save(os.path.join(caps, f"diff_{a}_{b}_{n[:-4]}.png"))
print(f"identical {identical}/{len(names)}")

"""LOD 크로스페이드 그림 합성 (lodFadeVisual.cs 결과): python -I lodFadeVisual.py <visual 폴더> <출력 폴더>
전체 그림 (LodLevel: 끔 | 폭 0.5) + 차이가 가장 많은 영역 확대 크롭 (LodLevel / Lit × 끔 / 0.5 / 1, 최근접 ×3)."""
import os
import sys

import numpy as np
from PIL import Image, ImageDraw

src, out = sys.argv[1], sys.argv[2]
os.makedirs(out, exist_ok=True)
img = {(v, x): np.asarray(Image.open(os.path.join(src, f"{v}_{x}.png")).convert("RGB")) for v in ("lod", "lit") for x in ("off", "w05", "w1")}
H, W, _ = img[("lod", "off")].shape

# 크롭 위치: LodLevel 끔 vs 0.5 가 가장 많이 다른 200×120 창
diff = (np.abs(img[("lod", "off")].astype(int) - img[("lod", "w05")].astype(int)).max(axis=2) > 0).astype(np.int32)
cw, ch = 200, 120
ii = diff.cumsum(0).cumsum(1)
best, bx, by = -1, 0, 0
for y in range(0, H - ch, 8):
    for x in range(0, W - cw, 8):
        s = ii[y + ch - 1, x + cw - 1] - (ii[y - 1, x + cw - 1] if y else 0) - (ii[y + ch - 1, x - 1] if x else 0) + (ii[y - 1, x - 1] if x and y else 0)
        if s > best:
            best, bx, by = s, x, y

def crop(a):
    c = a[by:by + ch, bx:bx + cw]
    return np.repeat(np.repeat(c, 3, axis=0), 3, axis=1)

rows = []
for v in ("lod", "lit"):
    rows.append(np.concatenate([crop(img[(v, x)]) for x in ("off", "w05", "w1")], axis=1))
grid = Image.fromarray(np.concatenate(rows, axis=0))
d = ImageDraw.Draw(grid)
for i, t in enumerate(("crossfade off", "crossfade 0.5", "crossfade 1")):
    d.text((i * cw * 3 + 8, 6), t, fill=(255, 255, 255))
grid.save(os.path.join(out, "lodfade_zoom.png"))

full = Image.fromarray(np.concatenate([img[("lod", "off")], img[("lod", "w05")]], axis=1))
fd = ImageDraw.Draw(full)
for i in range(2):
    fd.rectangle([i * W + bx, by, i * W + bx + cw, by + ch], outline=(255, 255, 255), width=2)
fd.text((10, 10), "LodLevel, crossfade off", fill=(255, 255, 255))
fd.text((W + 10, 10), "LodLevel, crossfade 0.5", fill=(255, 255, 255))
full = full.resize((W, H // 2))
full.save(os.path.join(out, "lodfade_full.png"))
print(f"crop at ({bx},{by}) {cw}x{ch}, diff px in crop {best}")

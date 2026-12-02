# TessPoC 결과 이미지 분석: BMP → PNG, 방법 간 PSNR, 틈 (배경이 비치는 가는 구멍) 픽셀 수.
#   python analyze.py <tess_poc 출력 폴더>
import glob
import os
import sys

import numpy as np
from PIL import Image

out = sys.argv[1]
images = {}
for f in sorted(glob.glob(os.path.join(out, '*.bmp'))):
    im = Image.open(f).convert('RGB')
    im.save(f[:-4] + '.png')
    images[os.path.basename(f)[:-4]] = np.asarray(im).astype(np.int32)


def psnr(a, b):
    mse = np.mean((images[a] - images[b]) ** 2)
    return 99.0 if mse == 0 else 10 * np.log10(255.0 ** 2 / mse)


def background(name):
    a = images[name]
    return (a[:, :, 0] == 255) & (a[:, :, 1] == 0) & (a[:, :, 2] == 255)


def holes(name):
    """배경 픽셀 수, 그리고 8 이웃 중 5 개 이상이 표면인 배경 픽셀 수 (표면 안쪽의 가는 틈)."""
    bg = background(name)
    pad = np.pad(~bg, 1, constant_values=False).astype(np.int32)
    h, w = bg.shape
    neighbours = sum(pad[1 + dy:1 + dy + h, 1 + dx:1 + dx + w] for dy in (-1, 0, 1) for dx in (-1, 0, 1) if (dy, dx) != (0, 0))
    return int(bg.sum()), int((bg & (neighbours >= 5)).sum())


lines = []
lines.append('PSNR (dB), same camera, uniform factor:')
for n in (4, 16):
    base = f'uniform_N{n}'
    for a, b in (('ms3', 'hw'), ('ms3', 'static'), ('ms3', 'ms2'), ('ms3', 'ms'), ('hw', 'static')):
        if f'{base}_{a}' in images and f'{base}_{b}' in images:
            lines.append(f'  N={n:2d} {a:6s} vs {b:6s}: {psnr(base + "_" + a, base + "_" + b):6.2f}')
lines.append('adaptive view PSNR:')
for a, b in (('adaptive_ms3_snap', 'adaptive_hw'), ('adaptive_ms3_snap', 'adaptive_static16'), ('adaptive_hw', 'adaptive_static16'), ('adaptive_ms3_snap', 'adaptive_ms3_nosnap')):
    if a in images and b in images:
        lines.append(f'  {a} vs {b}: {psnr(a, b):6.2f}')
lines.append('cracks (background px / thin-hole px inside the surface):')
for name in ('adaptive_static16', 'adaptive_hw', 'adaptive_ms3_snap', 'adaptive_ms3_nosnap', 'adaptive_ms2_snap', 'adaptive_ms2_nosnap', 'adaptive_ms_snap', 'adaptive_ms_nosnap',
             'uniform_N4_static', 'uniform_N4_hw', 'uniform_N4_ms3', 'uniform_N16_static', 'uniform_N16_hw', 'uniform_N16_ms3'):
    if name in images:
        bg, thin = holes(name)
        lines.append(f'  {name:24s} background {bg:8d}  thin holes {thin:6d}')
text = '\n'.join(lines)
print(text)
open(os.path.join(out, 'analysis.txt'), 'w', encoding='utf-8').write(text + '\n')

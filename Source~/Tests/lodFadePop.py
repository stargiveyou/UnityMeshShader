"""LOD 크로스페이드 팝핑 분석 (lodFadePop.cs 결과): python -I lodFadePop.py <pop 폴더> <출력 폴더>

카메라 고정, 스텝마다 τ ×1.0225 (카메라가 같은 비율로 물러나는 것과 같은 LOD 변화). 변형 v (off = 크로스페이드 끔, w05 / w1 = 폭 0.5 / 1).
  c_v(i) = 스텝 i-1 → i 사이의 변화 (RGB 평균 절대 차 / 화면 픽셀) = 그 스텝의 LOD 전환량.
           픽셀 그대로, 4×4 상자 평균 (디더가 섞이는 크기 — 눈 / TAA 가 보는 쪽에 가깝다) 두 가지.
  팝핑 = 한 스텝에 몰린 변화 → 최댓값 / 상위 5 % 평균. 합 = 전체 변화량.
그래프 PNG (스텝별 변화, 4×4) + 크로스페이드 끔에서 가장 큰 팝 스텝의 전후 크롭.
"""
import os
import sys

import numpy as np
from PIL import Image

W, H = 480, 320
src, out = sys.argv[1], sys.argv[2]
os.makedirs(out, exist_ok=True)
variants = ["off", "w05", "w1"]
labels = {"off": "crossfade off", "w05": "crossfade 0.5", "w1": "crossfade 1"}


def load(path):
    a = np.frombuffer(open(path, "rb").read(), np.uint8).reshape(H, W, 4)[::-1, :, :3]
    return a.astype(np.int16)


def box4(a):
    return a.astype(np.float32).reshape(H // 4, 4, W // 4, 4, 3).mean(axis=(1, 3))


report = []
for asset in sorted(d for d in os.listdir(src) if os.path.isdir(os.path.join(src, d))):
    folder = os.path.join(src, asset)
    steps = sorted({int(f.split("_")[-1][:3]) for f in os.listdir(folder) if f.endswith(".raw")})
    imgs = {v: [load(os.path.join(folder, f"{v}_{i:03d}.raw")) for i in steps] for v in variants}
    blur = {v: [box4(a) for a in imgs[v]] for v in variants}
    n = len(steps)
    change = {v: np.zeros(n) for v in variants}
    change_b = {v: np.zeros(n) for v in variants}
    for v in variants:
        for i in range(1, n):
            change[v][i] = np.abs(imgs[v][i] - imgs[v][i - 1]).sum() / (W * H * 3)
            change_b[v][i] = np.abs(blur[v][i] - blur[v][i - 1]).sum() / (W * H * 3 / 16)
    report.append(f"== {asset} ({n} steps)")
    k = max(1, n // 20)
    for v in variants:
        top = np.sort(change[v])[::-1]
        topb = np.sort(change_b[v])[::-1]
        report.append(f"  {labels[v]:14s} pixel: max {top[0]:.4f} top5% {top[:k].mean():.4f} sum {change[v].sum():.3f} | "
                      f"4x4 box: max {topb[0]:.4f} top5% {topb[:k].mean():.4f} sum {change_b[v].sum():.3f}")
    try:
        import matplotlib
        matplotlib.use("Agg")
        import matplotlib.pyplot as plt
        fig, ax = plt.subplots(figsize=(9, 3.2), dpi=110)
        tau = 0.5 * 1.0225 ** np.arange(n)
        for v, c in zip(variants, ["#d1495b", "#00798c", "#edae49"]):
            ax.plot(tau, change_b[v], color=c, lw=1.2, label=labels[v])
        ax.set_xscale("log")
        ax.set_xlabel("τ (px) — same LOD change as moving the camera back by the same factor")
        ax.set_ylabel("change per step (4x4 box)")
        ax.set_title(f"{asset}: LOD change per step (spikes = pops)")
        ax.legend(frameon=False)
        ax.spines[["top", "right"]].set_visible(False)
        fig.tight_layout()
        fig.savefig(os.path.join(out, f"pop_{asset}.png"))
        plt.close(fig)
    except ImportError:
        pass
    i = int(np.argmax(change_b["off"]))
    if i > 0:
        tiles = []
        for v in ["off", "w05"]:
            a, b = imgs[v][i - 1], imgs[v][i]
            d = np.clip(np.abs(b - a) * 4, 0, 255)
            tiles.append(np.concatenate([a, b, d], axis=1))
        Image.fromarray(np.concatenate(tiles, axis=0).astype(np.uint8)).save(os.path.join(out, f"popstep_{asset}.png"))
        report.append(f"  biggest pop (off) at step {i} (τ {0.5 * 1.0225 ** i:.2f}) -> popstep_{asset}.png (rows: off, 0.5 / cols: before, after, |diff|x4)")

text = "\n".join(report)
print(text)
open(os.path.join(out, "pop_report.txt"), "w", encoding="utf-8").write(text + "\n")

# ssaoTest.cs 결과 분석: SSAO 프리패스 켬 / 끔에서 meshlet 장면 vs MeshRenderer 장면
#   PSNR (오브젝트별 마스크), AO 비율 = (AO 켬) / (AO 끔) 휘도 — 땅 (URP 수신자, meshlet 이 드리우는 AO) / Gate / 나무 (meshlet 이 받는 AO)
import os, sys
import numpy as np
from PIL import Image

d = sys.argv[1] if len(sys.argv) > 1 else os.path.join(os.environ["TEMP"], "hms-ssao")

def load(msaa, name):
    return np.asarray(Image.open(os.path.join(d, f"msaa{msaa}_{name}.png")).convert("RGB")).astype(np.float64) / 255.0

def lin(c):
    return np.where(c <= 0.04045, c / 12.92, ((c + 0.055) / 1.055) ** 2.4)

def lum(img):
    l = lin(img)
    return 0.2126 * l[..., 0] + 0.7152 * l[..., 1] + 0.0722 * l[..., 2]

def psnr(a, b, m):
    mse = (((a[m] - b[m]) * 255.0) ** 2).mean()
    return 99.0 if mse <= 0 else 10 * np.log10(255.0 ** 2 / mse)

for msaa in [1, 4]:
    idm = load(msaa, "id")
    masks = {
        "ground": (idm[..., 0] > 0.9) & (idm[..., 1] < 0.1) & (idm[..., 2] < 0.1),
        "gate":   (idm[..., 1] > 0.9) & (idm[..., 0] < 0.1) & (idm[..., 2] < 0.1),
        "tree":   (idm[..., 2] > 0.9) & (idm[..., 0] < 0.1) & (idm[..., 1] < 0.1),
    }
    mr, ml, off = load(msaa, "MR"), load(msaa, "ML"), load(msaa, "ML_prepassOff")
    rMR = lum(mr) / np.maximum(lum(load(msaa, "MR_noAO")), 1e-4)
    mlNo = np.maximum(lum(load(msaa, "ML_noAO")), 1e-4)
    rML, rOff = lum(ml) / mlNo, lum(off) / mlNo
    print(f"== MSAA {msaa} ({'깊이 프라이밍: 첨부 + 복사' if msaa == 1 else '프라이밍 없음: 깊이 포맷 _CameraDepthTexture'})")
    print(f"  {'region':<7} {'px':>7} | {'PSNR ML vs MR':>13} {'(prepass off)':>13} | AO ratio mean MR / ML / off | darkened<0.97 MR / ML / off | |ML-MR| ratio (off)")
    for k, m in masks.items():
        a, b, c = np.clip(rMR[m], 0, 2), np.clip(rML[m], 0, 2), np.clip(rOff[m], 0, 2)
        print(f"  {k:<7} {m.sum():7d} | {psnr(ml, mr, m):11.1f}dB {psnr(off, mr, m):11.1f}dB | {a.mean():.4f} / {b.mean():.4f} / {c.mean():.4f} | "
              f"{(a < 0.97).mean():5.1%} / {(b < 0.97).mean():5.1%} / {(c < 0.97).mean():5.1%} | {np.abs(a - b).mean():.4f} ({np.abs(a - c).mean():.4f})")
    allm = np.ones(mr.shape[:2], bool)
    print(f"  whole image PSNR ML vs MR: prepass on {psnr(ml, mr, allm):.1f} dB, off {psnr(off, mr, allm):.1f} dB")

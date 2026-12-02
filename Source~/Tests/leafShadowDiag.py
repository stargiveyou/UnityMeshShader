# leafShadowDiag.cs 결과 분석: 잎 픽셀 (id_MR 초록) 에서 그림자 감쇠 / Lit 밝기 비교
# usage: python leafShadowDiag.py [dir]   (기본 %TEMP%/hms-leafshadow)
import os, sys
import numpy as np
from PIL import Image

d = sys.argv[1] if len(sys.argv) > 1 else os.path.join(os.environ["TEMP"], "hms-leafshadow")

def load(view, name):
    return np.asarray(Image.open(os.path.join(d, f"{view}_{name}.png")).convert("RGB")).astype(np.float64) / 255.0

def lin(c):
    return np.where(c <= 0.04045, c / 12.92, ((c + 0.055) / 1.055) ** 2.4)

def lum(img):
    l = lin(img)
    return 0.2126 * l[..., 0] + 0.7152 * l[..., 1] + 0.0722 * l[..., 2]

def psnr(a, b, m):
    se = ((a[m] - b[m]) * 255.0) ** 2
    mse = se.mean()
    return 99.0 if mse <= 0 else 10 * np.log10(255.0 ** 2 / mse)

lit_names = ["lit_MR", "lit_MR_noSSAO", "lit_MR_noVAO", "lit_MR_R1", "lit_MR_noVAO_R1", "lit_MR_noVAO_R1_noSSAO",
             "lit_ML", "lit_ML_noSSAO"]
if os.path.exists(os.path.join(d, "front_lit_ML_prepassOff.png")):
    lit_names.append("lit_ML_prepassOff")   # SSAO 프리패스 끔 (2026-11-27 SSAO 작업 이전)
for view in ["front", "side", "back"]:
    idm = load(view, "id_MR")
    leaf = (idm[..., 1] > 0.9) & (idm[..., 0] < 0.1) & (idm[..., 2] < 0.1)
    bark = (idm[..., 0] > 0.9) & (idm[..., 1] < 0.1)
    att = {k: lin(load(view, "att_" + k)[..., 0]) for k in ["MR", "ML", "cross"]}
    mlLit = load(view, "lit_ML")
    mlCover = mlLit.sum(axis=2) > 0
    print(f"== {view}: leaf px {leaf.sum()}, bark px {bark.sum()}, leaf px not covered by meshlet {(leaf & ~mlCover).sum()}")
    a = {k: v[leaf] for k, v in att.items()}
    print("  shadow attenuation on leaves (1 = lit):  mean MR {:.3f} ML {:.3f} cross {:.3f} | shadowed(<0.5) MR {:.1%} ML {:.1%} cross {:.1%}".format(
        a["MR"].mean(), a["ML"].mean(), a["cross"].mean(), (a["MR"] < 0.5).mean(), (a["ML"] < 0.5).mean(), (a["cross"] < 0.5).mean()))
    print("    |ML-MR| mean {:.4f} (>0.1: {:.2%}) | caster |cross-MR| {:.4f} (>0.1: {:.2%}) | receiver |ML-cross| {:.4f} (>0.1: {:.2%})".format(
        np.abs(a["ML"] - a["MR"]).mean(), (np.abs(a["ML"] - a["MR"]) > 0.1).mean(),
        np.abs(a["cross"] - a["MR"]).mean(), (np.abs(a["cross"] - a["MR"]) > 0.1).mean(),
        np.abs(a["ML"] - a["cross"]).mean(), (np.abs(a["ML"] - a["cross"]) > 0.1).mean()))
    ab = {k: v[bark] for k, v in att.items()}
    print("  shadow attenuation on bark: mean MR {:.3f} ML {:.3f} cross {:.3f}, |ML-MR| {:.4f}".format(
        ab["MR"].mean(), ab["ML"].mean(), ab["cross"].mean(), np.abs(ab["ML"] - ab["MR"]).mean()))
    sh = leaf & (att["MR"] < 0.3)
    lt = leaf & (att["MR"] > 0.7)
    print(f"  leaf px in shadow (att_MR<0.3) {sh.sum()}, in light (>0.7) {lt.sum()}")
    # PSNR vs MR* = MeshRenderer 에서 그래프 고유 계산 (정점 색 AO, MaskMap.R 스무스니스) 만 끈 것 — SSAO 는 켬 (meshlet 이 맞춰야 할 기준)
    print("  {:<26} {:>9} {:>9} {:>9} {:>8} {:>12} {:>12} {:>12}".format("image", "lum all", "lum shad", "lum lit", "lit/shd", "PSNR vs MR", "PSNR vs ML", "PSNR vs MR*"))
    mr = load(view, "lit_MR")
    mrStar = load(view, "lit_MR_noVAO_R1")
    for n in lit_names:
        img = load(view, n)
        L = lum(img)
        print("  {:<26} {:9.4f} {:9.4f} {:9.4f} {:8.2f} {:10.1f}dB {:10.1f}dB {:10.1f}dB".format(
            n, L[leaf].mean(), L[sh].mean(), L[lt].mean(), L[lt].mean() / max(L[sh].mean(), 1e-6), psnr(img, mr, leaf), psnr(img, mlLit, leaf),
            psnr(img, mrStar, leaf)))
    # 그림자가 어두움에 기여하는 정도: (그림자 끔 - 켬) / 그림자 끔, 그림자 픽셀
    for base, ns in [("lit_MR", "lit_MR_noShadow"), ("lit_ML", "lit_ML_noShadow"),
                     ("lit_MR_noVAO_R1_noSSAO", "lit_MR_noVAO_R1_noSSAO_noShadow")]:
        L1, L0 = lum(load(view, base)), lum(load(view, ns))
        print("  shadow darkening on shadowed leaves {:<24}: {:.1%} (lum {:.4f} -> {:.4f})".format(
            base, 1 - L1[sh].mean() / L0[sh].mean(), L0[sh].mean(), L1[sh].mean()))

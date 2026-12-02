# 인스턴싱 벤치마크 그림자 비교 (2026-12-01): bench_clean_sh0.json (그림자 끔) vs bench_<tag>.json (그림자 켬) + 같은 실행 DMII 화면 대비 PSNR. 사용: python -I instancingShadowCompare.py <hms-instbench 폴더> clean_sh1|clean_sh1_sd1000
# 그림자 켬 / 끔 비교: bench_clean_sh0.json vs bench_clean_sh1[_tag].json + 화면 PSNR (DMII 기준)
import json, os, sys
import numpy as np
from PIL import Image

sys.stdout.reconfigure(encoding="utf-8")
root = sys.argv[1]
tag1 = sys.argv[2] if len(sys.argv) > 2 else "clean_sh1"
a = {(r["content"], r["view"], r["method"]): r for r in json.load(open(os.path.join(root, "bench_clean_sh0.json"), encoding="utf-8"))["rows"]}
b = {(r["content"], r["view"], r["method"]): r for r in json.load(open(os.path.join(root, f"bench_{tag1}.json"), encoding="utf-8"))["rows"]}
contents = ["Gate 2,500", "Gate 10,000", "Sphere 10,000", "Sphere 99,856"]
views = ["overview", "aerial", "ground"]
methods = ["MS Direct", "MS Indirect", "MS Indirect (HiZ 끔)", "MS Indirect + LOD", "DrawMeshInstancedIndirect", "DMII + GPU 컬링", "BRG (Burst 컬링)", "BRG + Mesh LOD"]
short = ["MSD", "MSI", "MSH", "MSL", "DMII", "DMC", "BRG", "BRGL"]


def psnr(p, q):
    x = np.asarray(Image.open(p).convert("RGB")).astype(np.float64)
    y = np.asarray(Image.open(q).convert("RGB")).astype(np.float64)
    mse = ((x - y) ** 2).mean()
    return 99.0 if mse == 0 else 10 * np.log10(255 ** 2 / mse)


out = []
for ci, c in enumerate(contents):
    for vi, v in enumerate(views):
        print(f"\n== {c} {v}")
        ref = os.path.join(root, f"img_{tag1}_c{ci}_v{vi}_m4.png")
        for mi, m in enumerate(methods):
            r1 = b.get((c, v, m))
            if r1 is None:
                continue
            r0 = a.get((c, v, m))
            g0 = r0["gpu"] if r0 else float("nan")
            ps = r1["passes"]
            shadow = ps.get("Meshlet 그림자 패스", 0) + ps.get("Draw Main Light Shadowmap", 0)
            img = os.path.join(root, f"img_{tag1}_c{ci}_v{vi}_m{mi}.png")
            q = psnr(img, ref) if os.path.exists(img) and os.path.exists(ref) else None
            extra = f" brgShadow {r1.get('brgShadow', 0):>9,}" if mi >= 6 else ""
            passes = ", ".join(f"{k} {val:.2f}" for k, val in ps.items() if val >= 0.01)
            print(f"  {short[mi]:5} sh0 {g0:7.2f}  sh1 {r1['gpu']:7.2f}  Δ {r1['gpu'] - g0:+7.2f}  reps {r1['gpuReps']}  PSNR {q if q is None else round(q, 1)}{extra} | {passes}")
            out.append(dict(content=c, view=v, method=m, sh0=g0, sh1=r1["gpu"], reps=r1["gpuReps"], passes=ps, psnr=None if q is None else round(q, 1),
                            brgShadow=r1.get("brgShadow"), camCpu=r1["camCpu"]))
        mi1, brg = b.get((c, v, methods[1])), b.get((c, v, methods[6]))
        if mi1 and brg:
            print(f"  ratio MS Indirect / BRG: sh1 {mi1['gpu'] / brg['gpu']:.2f}  (sh0 {a[(c, v, methods[1])]['gpu'] / a[(c, v, methods[6])]['gpu']:.2f})")
json.dump(out, open(os.path.join(root, f"shadowCompare_{tag1}.json"), "w", encoding="utf-8"), ensure_ascii=False, indent=1)

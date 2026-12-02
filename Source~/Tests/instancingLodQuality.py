# 인스턴싱 벤치마크 LOD 품질 비교 (2026-12-01): instancingBenchmark.cs 를 methods=3,4,7 capture=all 로
# 설정만 바꿔 여러 번 돌린 결과 (bench_clean_sh0_<tag>.json + img_clean_sh0_<tag>_c*_v*_m*.png) 에서
# MS + LOD / BRG + Mesh LOD 화면을 같은 실행의 DMII (LOD0, 기준) 화면과 비교한 PSNR 과 GPU 시간을 표로 낸다.
# 사용: python -I instancingLodQuality.py <hms-instbench 폴더> lod1 lod05 lod025 [> out.json]
import json, os, sys
import numpy as np
from PIL import Image

sys.stdout.reconfigure(encoding="utf-8")
sys.stderr.reconfigure(encoding="utf-8")

root, tags = sys.argv[1], sys.argv[2:]
contents = ["Gate 2,500", "Gate 10,000", "Sphere 10,000", "Sphere 99,856"]
views = ["overview", "aerial", "ground"]
rows = []
for tag in tags:
    bench = json.load(open(os.path.join(root, f"bench_clean_sh0_{tag}.json"), encoding="utf-8"))
    log = open(os.path.join(root, f"bench_clean_sh0_{tag}.txt"), encoding="utf-8").read()
    ms_err = float(log.split("msLodError=")[1].split()[0])
    thr = float(log.split("meshLodThreshold=")[1].split()[0])
    for ci, cname in enumerate(contents):
        for vi, vname in enumerate(views):
            ref_path = os.path.join(root, f"img_clean_sh0_{tag}_c{ci}_v{vi}_m4.png")
            if not os.path.exists(ref_path):
                continue
            ref = np.asarray(Image.open(ref_path).convert("RGB")).astype(np.float64)
            for m, method, setting in ((3, "MS Indirect + LOD", f"τ {ms_err:g} px"), (7, "BRG + Mesh LOD", f"threshold {thr:g}")):
                img = np.asarray(Image.open(os.path.join(root, f"img_clean_sh0_{tag}_c{ci}_v{vi}_m{m}.png")).convert("RGB")).astype(np.float64)
                d = img - ref
                mse = (d ** 2).mean()
                psnr = 10 * np.log10(255 ** 2 / mse) if mse > 0 else 99.0
                big = float((np.abs(d).max(axis=2) > 32).mean() * 100)
                r = next(x for x in bench["rows"] if x["content"] == cname and x["view"] == vname and x["method"] == method)
                base = next(x for x in bench["rows"] if x["content"] == cname and x["view"] == vname and x["method"] == "DrawMeshInstancedIndirect")
                tris = r.get("msTris", 0) / 1e6 if m == 3 else r.get("brgKTris", 0) / 1e3
                rows.append(dict(tag=tag, content=cname, view=vname, method=method, setting=setting, gpu=r["gpu"],
                                 psnr=round(psnr, 1), bigPct=round(big, 2), mtris=round(tris, 2), dmiiGpu=base["gpu"]))
for r in rows:
    print(f"{r['content']:14} {r['view']:8} {r['method']:18} {r['setting']:13} GPU {r['gpu']:7.3f} ms  PSNR {r['psnr']:5.1f} dB  >32 {r['bigPct']:5.2f}%  {r['mtris']:7.2f} M tris", file=sys.stderr)
print(json.dumps(rows, ensure_ascii=False, indent=1))

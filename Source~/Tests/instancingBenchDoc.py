# 인스턴싱 벤치마크 문서 생성 (2026-12-01): Captures/2026-12-01_instancing-benchmark 의 bench_clean_sh0.json + lodQuality.json → Docs/CG-DEV-Study/Meshlet/instancing-benchmark.md
# 사용: python -I instancingBenchDoc.py <Captures 폴더> <출력 .md>
import json, os, sys

cap = sys.argv[1]
out = sys.argv[2]
b = json.load(open(os.path.join(cap, "bench_clean_sh0.json"), encoding="utf-8"))
lq = json.load(open(os.path.join(cap, "lodQuality.json"), encoding="utf-8"))
contents = ["Gate 2,500", "Gate 10,000", "Sphere 10,000", "Sphere 99,856"]
views = ["overview", "aerial", "ground"]
methods = ["MS Direct", "MS Indirect", "MS Indirect (HiZ 끔)", "MS Indirect + LOD", "DrawMeshInstancedIndirect", "DMII + GPU 컬링", "BRG (Burst 컬링)", "BRG + Mesh LOD"]

L = []
w = L.append
w("# MeshShader 인스턴싱 vs DrawMeshInstancedIndirect vs BatchRendererGroup 벤치마크")
w("")
w("2026-12-01 측정 (RTX 3070 Ti, D3D12, Unity 6000.6.9f1 에디터 Play 모드, URP 17.6). 결과 원본: `Captures/2026-12-01_instancing-benchmark/`.")
w("")
w("## 한눈에")
w("")
w("- **LOD 없이 같은 인스턴스를 그리면 MeshShader 가 느리다.** Gate (20,206 삼각형) 는 BRG / DMII + GPU 컬링보다 약 1.9–2.4 배, 구 (768 삼각형) 는 1.3–2.0 배. 시간은 거의 전부 meshlet 색 패스 (MS 단계) 다.")
w("- **프러스텀 컬링은 세 방식 모두 거의 같다.** MS Indirect, DMII + GPU 컬링, BRG (Burst) 모두 화면 밖 인스턴스를 거의 공짜로 버린다. 컬링 없는 DMII 만 시점과 상관없이 전부 그린다.")
w("- **HiZ 가림 컬링은 한 장면에서만 효과가 있었다**: Gate 10,000 ground 15.2 → 12.7 ms. 나머지는 차이 없음 (게이트는 뚫린 구조라 인스턴스 전체가 가려지는 경우가 적다).")
w("- **LOD 를 켜면 MS 가 기본 설정끼리는 빠르지만 화질이 더 떨어진다.** MS + LOD (τ 1 px) 는 BRG + Unity Mesh LOD (threshold 1, 기본값) 보다 Gate 에서 대개 1.3–2.6 배 빠르지만 (Gate 10,000 overview 는 BRG 가 빠름), LOD0 화면 대비 화질이 32–39 dB 로 낮다 (Unity 쪽 39–99 dB). LOD 설정을 바꿔 화질을 맞추면 BRG + Mesh LOD 가 같거나 더 빠르다.")
w("- **결론**: 이 조건 (작은 소품 인스턴스, 그림자 없음) 에서는 MeshShader 경로의 성능 이점이 없다. MS 의 장점이 나올 수 있는 곳 (큰 메시 하나가 가까운 곳과 먼 곳에 걸치는 경우, LOD 전환 튐) 은 이번 측정에 없다.")
w("")
w("## 조건")
w("")
w("| 항목 | 값 |")
w("|---|---|")
w("| 화면 | 1920×1080 RT, FOV 60, MSAA 끔, 후처리 끔, 그림자 끔, 메인 라이트 1 개 |")
w("| 렌더러 | PC_High (Forward+) 에서 측정 동안만 depth priming 끔 + 렌더러 피처 (SSAO / Decal / FullscreenMask) 끔 → Unity 방식이 깊이 프리패스를 따로 그리지 않게. 끝나고 원래대로 |")
w("| 메시 / 머티리얼 | Gate_400_01_LOD0 (20,206 삼각형, 서브메시 4, URP Lit 4 개) / Unity 기본 구 (768 삼각형, Roof_01_Mat) |")
w("| 배치 | 원점 (10000, 0, 10000) 격자, 무작위 yaw + 지터. Gate 50×50 / 100×100 (간격 24 m), 구 100×100 / 316×316 (간격 3 m) |")
w("| 시점 | overview = 격자 전체가 화면 안 (멀어서 작다), aerial = 격자 앞쪽 위 (약 71 % 가 화면 안), ground = 격자 가운데 눈높이 (약 25 %, 가림 많음) |")
w("| 측정 | URP 카메라 샘플러 GPU 시간 (Recorder), 단계마다 워밍업 15 + 측정 30 프레임, 방식 순서를 2 회 번갈아 반복. 반복 간 차이 중앙값 1.5 %, 90 % 7.7 % |")
w("| 셰이딩 | 세 방식 모두 URP Lit (MS 는 URP Lit 코드를 DXC 로 컴파일한 PS, DMII 는 Lit 패스를 그대로 include 한 procedural 셰이더, BRG 는 URP Lit DOTS 변형). 화면: DMII = DMII 컬링 = BRG 바이트 동일, MS 는 55–108 dB |")
w("")
w("방식:")
w("")
w("- **MS Direct / Indirect**: MeshletRenderer 인스턴싱 (Direct = DispatchMesh × 인스턴스, Indirect = GPU 인스턴스 컬링 + ExecuteIndirect + 2 패스 HiZ). LOD 끔. `HiZ 끔` = Indirect 에서 `MeshletHiZ.enabled = false`.")
w("- **MS Indirect + LOD**: LOD 에셋 + `lodMode Auto`, τ (lodPixelError) 1 px.")
w("- **DrawMeshInstancedIndirect**: 서브메시마다 `Graphics.DrawMeshInstancedIndirect`, 인스턴스 컬링 없음. `+ GPU 컬링` = 컴퓨트로 바운딩 구 vs 6 평면 → Append → args.")
w("- **BRG**: `BatchRendererGroup` 하나, Burst 잡으로 바운딩 구 vs 컬링 평면. `+ Mesh LOD` = `MeshLodUtility.GenerateMeshLods` 로 만든 메시 (Gate 11 레벨, 구 5 레벨), 인스턴스마다 레벨 선택 (GPU Resident Drawer 의 선택식을 옮김, `QualitySettings.meshLodThreshold` 1).")
w("")
w("## 결과 1: GPU 시간 (ms)")
w("")
w("칸 = GPU ms · 그린 삼각형 (MS 는 GPU 통계, BRG 는 컬링 결과).")
for c in contents:
    rows = [r for r in b["rows"] if r["content"] == c]
    fr = {v: next(r for r in rows if r["view"] == v)["frustum"] for v in views}
    cnt = rows[0]["count"]
    w("")
    w(f"### {c} ({rows[0]['tris']:,} 삼각형 × {cnt:,} = {rows[0]['tris'] * cnt / 1e6:.1f} M)")
    w("")
    w(f"| 방식 | overview ({round(fr['overview'] * 100 / cnt)} % 보임) | aerial ({round(fr['aerial'] * 100 / cnt)} %) | ground ({round(fr['ground'] * 100 / cnt)} %) |")
    w("|---|---:|---:|---:|")
    for m in methods:
        cells = []
        for v in views:
            r = next(x for x in rows if x["view"] == v and x["method"] == m)
            t = ""
            if "msTris" in r:
                t = f" · {r['msTris'] / 1e6:.1f} M"
            elif r.get("brgKTris"):
                t = f" · {r['brgKTris'] / 1e3:.1f} M"
            cells.append(f"{r['gpu']:.2f}{t}")
        w(f"| {m} | " + " | ".join(cells) + " |")
    ratios = []
    for v in views:
        ms = next(x for x in rows if x["view"] == v and x["method"] == "MS Indirect")["gpu"]
        brg = next(x for x in rows if x["view"] == v and x["method"] == "BRG (Burst 컬링)")["gpu"]
        ratios.append(f"{ms / brg:.2f}")
    w("")
    w(f"MS Indirect / BRG (LOD 없음): {' / '.join(ratios)} 배.")
w("")
w("CPU (에디터 기준, 참고만): 카메라 렌더 메인 스레드 시간은 MS 0.38–0.88 ms, DMII 0.23–0.29 ms, BRG 0.24–0.42 ms. MS 는 이 밖에 beginCameraRendering 의 C# 준비와 렌더 스레드 플러그인 이벤트가 있다.")
w("FrameTimingManager 의 메인 / 렌더 스레드 시간은 GPU 대기와 에디터 작업이 섞여 있고, 측정 때 메모리 여유가 0.5 GB 뿐이라 비교에 쓰지 않았다.")
w("")
w("## 결과 2: LOD 화질을 맞춘 비교")
w("")
w("기본 설정 비교 (위 표) 는 화질이 같지 않다. MS + LOD (τ 1 px) 는 LOD0 화면 대비 32–41 dB, BRG + Mesh LOD (threshold 1) 는 34–99 dB 다 (Gate 는 Unity 쪽이 거의 줄이지 않아 화질이 높다).")
w("그래서 MS 는 τ 1 / 0.5 / 0.25 px, BRG 는 threshold 1 / 2 / 4 로 바꿔 세 번 더 돌리고, 같은 실행의 DMII (LOD0) 화면과의 PSNR 을 쟀다. 칸 = GPU ms (PSNR dB).")
w("")
w("| 장면 | MS τ 1 | MS τ 0.5 | MS τ 0.25 | BRG thr 1 | BRG thr 2 | BRG thr 4 |")
w("|---|---:|---:|---:|---:|---:|---:|")
for c in contents:
    for v in views:
        cells = []
        for method, settings in (("MS Indirect + LOD", ["τ 1 px", "τ 0.5 px", "τ 0.25 px"]), ("BRG + Mesh LOD", ["threshold 1", "threshold 2", "threshold 4"])):
            for s in settings:
                r = next((x for x in lq if x["content"] == c and x["view"] == v and x["method"] == method and x["setting"] == s), None)
                cells.append(f"{r['gpu']:.2f} ({r['psnr']:.0f})" if r else "-")
        w(f"| {c} {v} | " + " | ".join(cells) + " |")
w("")
w("PSNR 이 비슷한 점끼리 보면 (±2.5 dB) 비교할 수 있는 장면에서는 모두 BRG + Mesh LOD 가 같거나 빠르다 (MS 가 같은 화질에서 더 빠른 장면은 없었다). 예:")
w("")
pairs = [("Gate 2,500", "overview", "τ 1 px", "threshold 2"), ("Gate 2,500", "ground", "τ 0.25 px", "threshold 4"),
         ("Gate 10,000", "aerial", "τ 0.5 px", "threshold 2"), ("Gate 10,000", "ground", "τ 0.25 px", "threshold 4"),
         ("Sphere 10,000", "aerial", "τ 0.25 px", "threshold 1"), ("Sphere 99,856", "ground", "τ 0.5 px", "threshold 2")]
for c, v, ms_s, brg_s in pairs:
    a = next(x for x in lq if x["content"] == c and x["view"] == v and x["method"] == "MS Indirect + LOD" and x["setting"] == ms_s)
    bb = next(x for x in lq if x["content"] == c and x["view"] == v and x["method"] == "BRG + Mesh LOD" and x["setting"] == brg_s)
    w(f"- {c} {v}: MS {ms_s} {a['gpu']:.2f} ms ({a['psnr']:.1f} dB) vs BRG {brg_s} {bb['gpu']:.2f} ms ({bb['psnr']:.1f} dB)")
w("")
w("![Gate 2,500 aerial: LOD0 / MS + LOD τ 1 / BRG + Mesh LOD threshold 1 / threshold 2](images/instancing-lod-compare-gate2500-aerial.png)")
w("")
w("주의할 점:")
w("")
w("- Gate 의 Unity Mesh LOD 선택 곡선 (자동 생성, slope 9.07 / bias 31.07) 은 계단이 급하다. threshold 1 에서는 화면 지름 약 10 px 이하가 돼야 LOD1 로 내려가고, 2 로 올리면 먼 게이트가 바로 마지막 레벨 (64 삼각형) 까지 떨어진다 (Gate 10,000 overview: 36.9 M → 0.73 M 삼각형). 실제로 쓰려면 메시마다 threshold / 곡선을 손봐야 한다.")
w("- PSNR 은 정지 화면 하나의 비교다. LOD 전환 때 튀는 정도 (Unity 는 메시 전체가 한 번에 바뀌고, MS 는 클러스터 단위로 바뀐다) 는 재지 않았다.")
w("- BRG 의 Mesh LOD 선택식은 URP core 패키지의 `InstanceCuller.ComputeMeshLODLevel` (주석: C++ CalculateMeshLod 와 같게 유지) 을 옮긴 것이다. 엔진이 고르는 레벨과 같은지 확인하려던 테스트 (`meshLodSelectTest.cs`, MeshRenderer + forceMeshLod) 가 에디터를 죽여 (2026-11-30 23:02, Unity.dll 내부 치명적 오류) 확인하지 못했다.")
w("")
w("## 해석")
w("")
w("- **MS 의 삼각형 처리량이 VS 경로의 절반 정도다.** Gate 2,500 overview 는 MS Indirect 49.3 M 삼각형 15.2 ms, BRG 50.5 M 삼각형 6.6 ms. 콘 컬링으로 meshlet 5 % 를 버려도 따라가지 못한다. 시간은 거의 다 meshlet 색 패스이고 (HiZ / 스냅샷 / 깊이 복사는 합쳐 0.1 ms 미만), 이전 측정에서도 meshlet 패스는 MS 단계가 병목이었다 (`layoutPerfAB`). 개선 여지는 MS 쪽 (출력 정점 속성, 스레드 그룹 크기, 정점 페치) 에 있다.")
w("- **MS Direct 는 Indirect 와 거의 같다** — 화면 밖 인스턴스가 많은 Gate 10,000 ground 에서만 차이가 난다: Direct 16.1, Indirect (HiZ 끔) 15.2, Indirect 12.7 ms (Direct 는 AS 그룹이 모든 인스턴스에 대해 돈다).")
w("- **작은 소품 인스턴스는 메시 전체 LOD 로 충분하다.** 게이트 / 구는 한 인스턴스가 화면에서 한 거리에만 있어서 메시 전체 LOD 와 클러스터 LOD 의 차이가 작다. 클러스터 LOD 가 유리한 곳 (절벽 / 지형처럼 큰 메시 하나가 가까운 곳과 먼 곳에 걸치는 경우) 은 이번 측정에 넣지 않았다.")
w("")
w("## 측정하지 않은 것")
w("")
w("- 그림자 켬, 프로젝트 원래 설정 (depth priming Forced + SSAO): 이 설정에서는 Unity 방식이 깊이 프리패스에서 인스턴스를 한 번 더 그리므로 결과가 달라질 수 있다. 옵션 `shadows=1`, `config=project` 로 돌릴 수 있다.")
w("- GPU Resident Drawer (가림 컬링 + Mesh LOD 내장), 플레이어 빌드, 다른 GPU.")
w("")
w("## 파일 / 다시 돌리기")
w("")
w("- `Assets/_HuskyWork/MeshShader/Benchmark/` (패키지에 들어가지 않음): `BenchBrgRenderer.cs`, `BenchIndirectRenderer.cs`, `Shaders/HMSBenchIndirectLit.shader` (`Source~/Tests/genBenchShader.py` 가 URP Lit.shader 에서 생성), `HmsBenchInstancing.hlsl`, `HMSBenchCull.compute`.")
w("- 측정: Play 모드에서 `unity command \"script eval\" --file Assets/_HuskyWork/MeshShader/Source~/Tests/instancingBenchmark.cs` (옵션은 `%TEMP%/hms-instbench/options.txt`: `config`, `shadows`, `contents`, `reps`, `methods`, `capture`, `msLodError`, `meshLodThreshold`, `tag`). 전체 216 단계 약 2 분.")
w("- LOD 화질 표: `Source~/Tests/instancingLodQuality.py <hms-instbench 폴더> lod1 lod05 lod025`.")
w("- `meshLodSelectTest.cs` 는 에디터를 죽인다. 그대로 다시 돌리지 말 것.")
w("")
open(out, "w", encoding="utf-8", newline="\n").write("\n".join(L))
print("ok", len(L))

# 인스턴싱 벤치마크 (2026-11-30): URP Lit.shader -> Benchmark/Shaders/HMSBenchIndirectLit.shader (DrawMeshInstancedIndirect 용 procedural instancing).
# 사용: python -I genBenchShader.py <PackageCache>/com.unity.render-pipelines.universal@*/Shaders/Lit.shader <출력 .shader>
import re, sys
src = open(sys.argv[1], encoding="utf-8").read().replace("\r\n", "\n").split("\n")
out_path = sys.argv[2]
# pass ranges (1-based inclusive): find "Pass" blocks by Name
def find_pass(name):
    for i, l in enumerate(src):
        if l.strip() == f'Name "{name}"':
            # walk back to "Pass"
            j = i
            while src[j].strip() != "Pass": j -= 1
            # walk forward to matching closing brace at pass indent
            indent = len(src[j]) - len(src[j].lstrip())
            k = j + 1
            while not (src[k].strip() == "}" and len(src[k]) - len(src[k].lstrip()) == indent): k += 1
            return src[j:k + 1]
    raise SystemExit("pass not found " + name)
# header: up to "LOD 300" line of SubShader
hdr_end = next(i for i, l in enumerate(src) if l.strip() == "LOD 300")
header = src[:hdr_end + 1]
header[0] = 'Shader "Hidden/HMSBench/IndirectLit"'
out = ["// 인스턴싱 벤치마크용 (2026-11-30): URP 17.6 Lit.shader 를 Source~/Tests/genBenchShader.py 로 변환 — ForwardLit / ShadowCaster / DepthOnly / DepthNormals",
       "// 패스만 남기고 DOTS include 대신 procedural instancing (HmsBenchSetup, HmsBenchInstancing.hlsl) 을 붙였다. DrawMeshInstancedIndirect 전용."]
out += header
passes = []
for name in ["ForwardLit", "ShadowCaster", "DepthOnly", "DepthNormals"]:
    p = find_pass(name)
    q = []
    for l in p:
        s = l.strip()
        if s.startswith("#pragma target"):
            l = l.replace(s, "#pragma target 4.5")
        elif s.startswith("#pragma instancing_options renderinglayer"):
            continue
        elif s.startswith("#include_with_pragmas") and "DOTS.hlsl" in s:
            l = l.replace(s, "#pragma instancing_options procedural:HmsBenchSetup")
        q.append(l)
        if s.startswith("#include") and s.endswith('Shaders/LitInput.hlsl"'):
            q.append(l.replace(s, '#include "HmsBenchInstancing.hlsl"'))
    if not any("HmsBenchInstancing" in l for l in q): raise SystemExit("no LitInput include in " + name)
    if not any("procedural:HmsBenchSetup" in l for l in q): raise SystemExit("no DOTS include in " + name)
    if not any("multi_compile_instancing" in l for l in q): raise SystemExit("no multi_compile_instancing in " + name)
    passes += q + [""]
out += passes
out += ["    }", "", '    FallBack "Hidden/Universal Render Pipeline/FallbackError"', "}", ""]
open(out_path, "w", encoding="utf-8", newline="\n").write("\n".join(out))
print("ok", len(out))

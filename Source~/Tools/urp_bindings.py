"""URP Lit meshlet PS (Shaders/MeshletUrpLit.hlsl) 의 DXC -Fc 덤프 -> 플러그인 / C# / Unity 컴퓨트 생성 (2026-11-26).

usage: python -I urp_bindings.py <ps.Fc.txt> <out header.h> <out layout.cs> <out snapshot.compute> <keywords.hlsl> <UNITY_VERSION> <gbuffer ps.Fc.txt ...>

PS 는 프로젝트의 URP ShaderLibrary 를 그대로 include 해 컴파일한다. URP 가 선언한 cbuffer / 텍스처 / 샘플러는 레지스터가 자동 배치되므로
(-auto-binding-space 1, $Globals 는 space0 의 빈 b 레지스터) 그 결과를 읽어
  1) header.h   : space1 CBV / SRV / 샘플러 레지스터, $Globals 레지스터, 스냅샷 버퍼 오프셋 (플러그인 루트 시그니처 / 디스크립터)
  2) layout.cs  : 스냅샷 크기, UnityPerDraw 크기 + 멤버 오프셋, SRV 슬롯 (C# 이 렌더러별 UnityPerDraw 와 텍스처를 채움)
  3) .compute   : URP 가 이 카메라에 설정한 전역 값($Globals, LightShadows, AdditionalLights, Forward+ 클러스터, 반사 프로브 ...)을
                  PS 와 같은 cbuffer 레이아웃 그대로 버퍼에 복사하는 Unity 컴퓨트 (UnityPerDraw 는 렌더러별이라 제외)
를 만든다.

G 버퍼 PS (PSMeshletUrpGBuffer, 2026-12-23) 는 섀도맵 / 추가 라이트 / SSAO 를 읽지 않으므로 같은 리소스라도 자동 배치 레지스터가 색 PS 와 다르다.
루트 시그니처 / 스냅샷 / C# 의 SRV 순서는 색 PS 것을 같이 쓰고, 테이블의 칸마다 색 PS 의 어느 리소스를 놓을지 (kUrpGBufferCbvs / kUrpGBufferSrvs) 만
header.h 에 더 적는다. 그렇게 할 수 없는 차이 (정적 샘플러 / $Globals 의 레지스터, cbuffer 레이아웃, 변형끼리 다른 배치) 는 여기서 빌드를 멈춘다.
"""
import io
import re
import sys

ps_dump, out_h, out_cs, out_compute, keywords_path, unity_version = sys.argv[1:7]
gbuffer_dumps = sys.argv[7:]

member_re = re.compile(r";\s+(?:(column_major|row_major)\s+)?([A-Za-z_]\w*)\s+([A-Za-z_]\w*)((?:\[\d+\])*)\s*;\s*;\s*Offset:\s*(\d+)")

def read_dump(path):
    """-Fc 덤프 -> (바인딩 [(name, type, dim, reg_kind, reg, space)], cbuffer 레이아웃 {name: (size, [members])})"""
    text = io.open(path, encoding="utf-8", errors="replace").read().splitlines()

    # ---- 바인딩 표 ----
    bindings = []
    in_table = False
    for line in text:
        if line.startswith("; Resource Bindings:"):
            in_table = True
            continue
        if in_table:
            if line.startswith("; ViewId") or (line.strip() == ";" and bindings):
                if bindings:
                    break
                continue
            m = re.match(r";\s+(\S+)\s+(cbuffer|sampler|texture|UAV)\s+(\S+)\s+(\S+)\s+\S+\s+(\w+?)(\d+)(?:,space(\d+))?\s+\d+", line)
            if m:
                name, typ, fmt, dim, kind, reg, space = m.groups()
                bindings.append((name, typ, dim, kind, int(reg), int(space or 0)))

    # ---- cbuffer 레이아웃 ----
    layouts = {}
    cur = None
    members = []
    for line in text:
        m = re.match(r"; cbuffer (\S+)$", line)
        if m:
            cur = m.group(1)
            members = []
            continue
        if cur is None:
            continue
        m = re.match(r";\s+\}\s+\S+;\s*;\s*Offset:\s*\d+\s+Size:\s*(\d+)", line)
        if m:
            layouts[cur] = (int(m.group(1)), members)
            cur = None
            continue
        m = member_re.match(line)
        if m:
            major, typ, name, dims, off = m.groups()
            dims = [int(d) for d in re.findall(r"\[(\d+)\]", dims)]
            members.append((major or "", typ, name, dims, int(off)))
    return bindings, layouts

bindings, layouts = read_dump(ps_dump)

def align(x, a):
    return (x + a - 1) // a * a

ours = {"C", "D", "S"}  # MeshletRender.hlsl 의 명시 바인딩 (space0)
globals_bind = [b for b in bindings if b[0] == "$Globals"]
if not globals_bind:
    sys.exit("urp_bindings: $Globals not found in bindings")
cbvs = [b for b in bindings if b[1] == "cbuffer" and b[5] == 1]
srvs = [b for b in bindings if b[1] == "texture" and b[5] == 1]
# 플러그인은 space1 에 텍스처만 건다. 버퍼 (StructuredBuffer 등) 가 생기면 null SRV 로 조용히 깨지므로 빌드를 멈춘다 (2026-12-23)
for b in srvs:
    if b[2] not in ("2d", "cube", "2darray"):
        sys.exit(f"urp_bindings: unsupported SRV {b[0]} ({b[2]}) in space1 - the plugin binds only 2d / cube / 2darray textures")
samplers = [b for b in bindings if b[1] == "sampler" and b[5] == 1]
cbvs.sort(key=lambda b: b[4])
srvs.sort(key=lambda b: b[4])
samplers.sort(key=lambda b: b[4])
for i, b in enumerate(cbvs + srvs + samplers):
    pass
# space1 레지스터가 0 부터 연속인지 확인 (디스크립터 테이블 범위 1개씩)
for group, label in ((cbvs, "CBV"), (srvs, "SRV"), (samplers, "sampler")):
    for i, b in enumerate(group):
        if b[4] != i:
            sys.exit(f"urp_bindings: space1 {label} registers are not contiguous: {group}")

# ---- G 버퍼 PS: 레지스터 i 에 놓을 색 PS 리소스의 인덱스 (cbvs / srvs 순서 = kUrpCbvs / kUrpSrvs) ----
def gbuffer_map(path):
    gb, gb_layouts = read_dump(path)
    if [b for b in gb if b[0] == "$Globals"] != globals_bind:
        sys.exit(f"urp_bindings: $Globals of {path} is not at b{globals_bind[0][4]} space{globals_bind[0][5]} like the forward PS")
    for name, layout in gb_layouts.items():
        if name in layouts and layout != layouts[name]:
            sys.exit(f"urp_bindings: cbuffer {name} of {path} has another layout than in the forward PS")
    maps = []
    for typ, group, label in (("cbuffer", cbvs, "CBV"), ("texture", srvs, "SRV"), ("sampler", samplers, "sampler")):
        used = sorted((b for b in gb if b[1] == typ and b[5] == 1), key=lambda b: b[4])
        index = {b[0]: i for i, b in enumerate(group)}
        for i, b in enumerate(used):
            if b[4] != i:
                sys.exit(f"urp_bindings: space1 {label} registers of {path} are not contiguous: {used}")
            if b[0] not in index:
                sys.exit(f"urp_bindings: {label} {b[0]} of {path} is not used by the forward PS - nothing fills it")
            if typ == "sampler" and index[b[0]] != i:
                sys.exit(f"urp_bindings: sampler {b[0]} of {path} is s{i}, the root signature has it at s{index[b[0]]}")
        maps.append([index[b[0]] for b in used])
    return maps[:2]

gbuffer = None
for path in gbuffer_dumps:
    m = gbuffer_map(path)
    if gbuffer is not None and m != gbuffer:
        sys.exit(f"urp_bindings: {path} has other space1 registers than {gbuffer_dumps[0]}")
    gbuffer = m
if gbuffer is None:
    sys.exit("urp_bindings: no G-buffer PS dump given")

# 스냅샷 레이아웃: $Globals 먼저, 이어서 UnityPerDraw 를 뺀 space1 cbuffer (256 정렬)
snapshot = []  # (name, offset, size)
off = 0
for name in ["$Globals"] + [b[0] for b in cbvs if b[0] != "UnityPerDraw"]:
    size = layouts[name][0]
    snapshot.append((name, off, size))
    off = align(off + size, 256)
snapshot_size = off
per_draw = "UnityPerDraw" if any(b[0] == "UnityPerDraw" for b in cbvs) else None
per_draw_size = layouts[per_draw][0] if per_draw else 0

def sampler_kind(name):
    if name == "sampler_LinearClampCompare":
        # PCSS 판 (Unity 7): 깊이가 같으면 그림자 (GREATER). 그 밖에는 예전 그대로 GREATER_EQUAL
        return 4 if any(b[0] == "sampler_MeshletShadowPointClamp" for b in samplers) else 2  # 비교 (역Z GREATER_EQUAL)
    if name in ("sampler_PointClamp", "sampler_MeshletShadowPointClamp"):   # 뒤의 것 = PCSS (MeshletUrpLit.hlsl)
        return 3
    if name in ("sampler_GlossyEnvironmentCubeMap", "sampler_TrilinearClamp"):  # 뒤의 것 = URP 17.7+ 이름
        return 1  # 삼선형 Clamp
    return 0      # sampler_LinearClamp 등: 선형 Clamp

def srv_dim(dim):
    return {"2d": 2, "cube": 3, "2darray": 4}.get(dim, 0)

# ---- 1) C++ 헤더 ----
h = []
h.append("// Generated by Source~/Tools/urp_bindings.py from the MeshletUrpLit.hlsl DXC dump - do not edit.")
h.append("#pragma once")
h.append(f"constexpr UINT kUrpGlobalsRegister = {globals_bind[0][4]}; // $Globals: space{globals_bind[0][5]}")
h.append(f"constexpr UINT kUrpGlobalsSpace = {globals_bind[0][5]};")
h.append(f"constexpr UINT kUrpSnapshotSize = {snapshot_size};")
h.append(f"constexpr UINT kUrpGlobalsSnapshotOffset = 0;")
h.append(f"constexpr UINT kUrpGlobalsSize = {layouts['$Globals'][0]};")
h.append(f"constexpr UINT kUrpPerDrawSize = {per_draw_size}; // UnityPerDraw (드로우 슬롯에 복사)")
h.append(f"constexpr UINT kUrpCbvCount = {len(cbvs)};")
h.append(f"constexpr UINT kUrpSrvCount = {len(srvs)};")
h.append(f"constexpr UINT kUrpSamplerCount = {len(samplers)};")
h.append("struct UrpCbvInfo { const char* name; UINT reg; UINT size; UINT snapshotOffset; bool perDraw; };")
h.append("constexpr UrpCbvInfo kUrpCbvs[] = {")
snap_off = {n: o for n, o, s in snapshot}
for b in cbvs:
    size = layouts[b[0]][0]
    h.append(f'    {{"{b[0]}", {b[4]}, {size}, {snap_off.get(b[0], 0)}, {"true" if b[0] == per_draw else "false"}}},')
h.append("};")
h.append("struct UrpSrvInfo { const char* name; UINT reg; UINT dim; }; // dim 2 = 2D, 3 = Cube")
h.append("constexpr UrpSrvInfo kUrpSrvs[] = {")
for b in srvs:
    h.append(f'    {{"{b[0]}", {b[4]}, {srv_dim(b[2])}}},')
h.append("};")
h.append("struct UrpSamplerInfo { const char* name; UINT reg; UINT kind; }; // kind 0 선형 Clamp, 1 삼선형 Clamp, 2 비교, 3 점 Clamp, 4 비교 (같으면 그림자)")
h.append("constexpr UrpSamplerInfo kUrpSamplers[] = {")
for b in samplers:
    h.append(f'    {{"{b[0]}", {b[4]}, {sampler_kind(b[0])}}},')
h.append("};")
h.append("// G 버퍼 PS (PSMeshletUrpGBuffer): space1 레지스터 i 에 놓을 위 배열의 인덱스. 샘플러는 위와 같은 레지스터")
for name, group, what in (("Cbvs", gbuffer[0], cbvs), ("Srvs", gbuffer[1], srvs)):
    h.append(f"constexpr UINT kUrpGBuffer{name[:-1]}Count = {len(group)};")
    h.append(f"constexpr UINT kUrpGBuffer{name}[] = {{")
    for i in group:
        h.append(f"    {i}, // {what[i][0]}")
    if not group:
        h.append("    0, // 없음 (Count = 0)")
    h.append("};")
io.open(out_h, "w", encoding="utf-8").write("\n".join(h) + "\n")

# ---- 세대별 생성 파일 (한 저장소로 Unity 6 과 7 을 함께 지원, 2026-12-23. 구분은 build_env.py 참고) ----
# GEN, C# 조건 (첫 줄들), 컴퓨트 조건 (이 밖의 버전에서는 빈 커널)
if int(unity_version) >= 70000000:
    GEN, CS_IF, COMPUTE_IF = "U7", ["#if UNITY_7000_0_OR_NEWER"], "UNITY_VERSION >= 70000000"
elif int(unity_version) >= 60070000:
    GEN, CS_IF, COMPUTE_IF = "U67", ["#if UNITY_7000_0_OR_NEWER", "#elif UNITY_6000_7_OR_NEWER"], "UNITY_VERSION >= 60070000 && UNITY_VERSION < 70000000"
else:
    GEN, CS_IF, COMPUTE_IF = "", ["#if UNITY_6000_7_OR_NEWER", "#else"], None

# ---- 2) C# 레이아웃 ----
def cs_ident(name):
    return re.sub(r"\W", "_", name)

c = []
c.append("// Generated by Source~/Tools/urp_bindings.py (build.bat) - do not edit.")
c.append("// URP Lit meshlet PS 의 URP cbuffer 레이아웃 (프로젝트의 URP ShaderLibrary 를 DXC 로 컴파일한 결과).")
c += CS_IF
c.append("namespace HuskyLibs.Rendering.MeshShader")
c.append("{")
c.append("    internal static class MeshletUrpLayout")
c.append("    {")
c.append(f"        /// <summary>PS 를 컴파일한 에디터 (셰이더 UNITY_VERSION 값, 6000.6.9 = 60060009).</summary>")
c.append(f"        public const int UnityVersion = {int(unity_version)};")
c.append(f"        /// <summary>이 레이아웃으로 채우는 스냅샷 컴퓨트 (Resources).</summary>")
c.append(f'        public const string SnapshotCompute = "MeshletUrpSnapshot{GEN}";')
c.append(f"        /// <summary>스냅샷 버퍼 크기 (바이트): $Globals + UnityPerDraw 를 뺀 URP cbuffer, 256 정렬.</summary>")
c.append(f"        public const int SnapshotSize = {snapshot_size};")
c.append(f"        /// <summary>스냅샷 컴퓨트 디스패치 그룹 수 (스레드 64 개씩, 가장 긴 배열 기준).</summary>")
max_len = 1
for name, o, s in snapshot:
    for major, typ, mname, dims, moff in layouts[name][1]:
        n = 1
        for d in dims:
            n *= d
        if re.match(r"\w+\d+x\d+$", typ):
            n = dims[0] if dims else 1
        max_len = max(max_len, n)
c.append(f"        public const int SnapshotGroups = {align(max_len, 64) // 64};")
# URP MAX_VISIBLE_LIGHTS (universal-config 의 MAX_VISIBLE_LIGHT_COUNT_DESKTOP) — DLL 을 빌드한 프로젝트의 값이 PS 에 박힌다.
# AdditionalLights 배열 크기, Forward+ 타일당 라이트 수 / 타일 버퍼 크기, 반사 프로브 최대 수가 이 값으로 정해지므로, 다른 값의 프로젝트에서는 C# 이 URP Lit 경로를 끈다.
max_lights = 0
for name, (size, mem) in layouts.items():
    for major, typ, mname, dims, moff in mem:
        if mname == "_AdditionalLightsPosition" and dims:
            max_lights = dims[0]
if max_lights == 0:
    sys.exit("urp_bindings: _AdditionalLightsPosition not found in the PS dump (URP MAX_VISIBLE_LIGHTS unknown)")
c.append(f"        /// <summary>PS 에 박힌 URP MAX_VISIBLE_LIGHTS (빌드한 프로젝트의 universal-config). UniversalRenderPipeline.maxVisibleAdditionalLights 와 같아야 한다.</summary>")
c.append(f"        public const int MaxVisibleLights = {max_lights};")
c.append(f"        public const int UnityPerDrawSize = {per_draw_size};")
if per_draw:
    for major, typ, mname, dims, moff in layouts[per_draw][1]:
        c.append(f"        public const int {cs_ident(mname)} = {moff}; // {major + ' ' if major else ''}{typ}{''.join(f'[{d}]' for d in dims)}")
c.append(f"        public const int SrvCount = {len(srvs)};")
for b in srvs:
    c.append(f"        public const int Srv{cs_ident(b[0])} = {b[4]}; // {b[2]}")
# 이 URP 에 없는 텍스처도 C# 이 이름을 쓸 수 있게 -1 로 둔다 (MeshletUrpLighting.WriteFrame 이 건너뛴다)
for name in ("_ExposureMultiplierTexture",                                                     # URP 17.7+
             "_ScreenSpaceReflectionTexture", "_ScreenSpaceReflectionRayDistanceTexture",       # URP 17.7+ SSR
             "_ScreenSpaceIrradiance"):                                                         # Unity 7 Surface Cache GI
    if not any(b[0] == name for b in srvs):
        c.append(f"        public const int Srv{cs_ident(name)} = -1; // 이 URP 에 없음")
c.append("    }")
c.append("}")
c.append("#endif")
io.open(out_cs, "w", encoding="utf-8").write("\n".join(c) + "\n")

# ---- 3) Unity 컴퓨트 (스냅샷) ----
keywords = io.open(keywords_path, encoding="utf-8").read()
k = []
if COMPUTE_IF:
    k.append("#pragma kernel CSMeshletUrpSnapshot")
    k.append(f"#if !({COMPUTE_IF}) // {GEN} 용 파일: 다른 버전에서는 빈 커널 (그 버전의 MeshletUrpSnapshot*.compute 를 쓴다)")
    k.append("[numthreads(64, 1, 1)] void CSMeshletUrpSnapshot() {}")
    k.append("#else")
k.append("// Generated by Source~/Tools/urp_bindings.py (build.bat) - do not edit.")
k.append("// URP 가 이 카메라에 설정한 전역 값을 MeshletUrpLit PS 와 같은 cbuffer 레이아웃으로 _MeshletUrpSnapshot 에 복사한다.")
k.append("// MeshletRenderer 의 카메라당 스냅샷 패스가 meshlet 색 패스 앞에서 디스패치한다 (MeshletUrpLighting.cs).")
if not COMPUTE_IF:
    k.append("#pragma kernel CSMeshletUrpSnapshot")
k.append(keywords.strip())
# Unity 7 (7000.x) URP 는 Lighting.hlsl 만 include 하면 ShaderVariablesFunctions.hlsl 이 Core.hlsl 보다 먼저 들어와
# "unrecognized identifier 'VertexPositionInputs'" 로 컴파일이 실패한다 (2026-12-01) → Unity 7 에서만 URP 셰이더처럼 Core.hlsl 을 먼저 include.
# Unity 6 (6000.x) 은 기존 그대로 Lighting.hlsl 만.
# UNITY_VERSION 형식: 6000.6.9f1 = 60060009 (에디터에서 실측, 2026-12-01) → Unity 7 (7000.0.0) = 70000000. 옛 형식 (2021.3 = 202130) 기준인 700000 은 Unity 6 도 통과하므로 쓰지 않는다.
# Unity 6.7 (URP 17.7) 도 같다 (2026-12-23, Graphics 저장소 6000.7/staging 헤더로 DXC 컴파일해 확인) → 6000.7 부터.
k.append("#if UNITY_VERSION >= 60070000 // Unity 6.7 / 7 (URP 17.7+): Core.hlsl 먼저 (VertexPositionInputs 를 ShaderVariablesFunctions.hlsl 보다 앞에 정의). 6000.6.9 = 60060009")
k.append('#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"')
k.append("#endif")
k.append('#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"')
k.append("")
# 플러그인 PS 가 스스로 선언한 전역 (_Meshlet* — URP 헤더에 없다, 2026-11-30 레이트레이싱 추가 라이트 슬롯): 컴퓨트에도 선언해야 읽을 수 있다.
# 값은 C# 이 Shader 전역으로 설정한다.
# COPY_FROM: PS 가 URP 의 StructuredBuffer 대신 읽는 배열 (플러그인은 버퍼를 걸지 못한다) → 컴퓨트가 URP 버퍼에서 채우므로 선언하지 않는다 (Unity 7 PCSS, 2026-12-24)
COPY_FROM = {"_MeshletAdditionalLightsPCSSData": "_AdditionalLightsPCSSData"}
own = [(typ, mname, dims) for major, typ, mname, dims, moff in layouts["$Globals"][1] if mname.startswith("_Meshlet") and mname not in COPY_FROM]
if own:
    k.append("// 플러그인 PS 가 선언한 전역 (URP 헤더에 없음) - C# 이 Shader 전역으로 설정한다")
    for typ, mname, dims in own:
        k.append(f"{typ} {mname}{''.join(f'[{d}]' for d in dims)};")
    k.append("")
k.append("RWByteAddressBuffer _MeshletUrpSnapshot;")
k.append("")
k.append("[numthreads(64, 1, 1)]")
k.append("void CSMeshletUrpSnapshot(uint id : SV_DispatchThreadID)")
k.append("{")

def store(expr, ncomp, base, is_bool, is_int):
    if is_bool:
        val = f"(uint{'' if ncomp == 1 else ncomp})({expr})"
    else:
        val = f"asuint({expr})"
    fn = {1: "Store", 2: "Store2", 3: "Store3", 4: "Store4"}[ncomp]
    return f"_MeshletUrpSnapshot.{fn}({base}, {val});"

# ---- Unity 7 (7000.x) URP 헤더 차이 (2026-12-01) ----
# 사용자가 Unity 7 에서 "undeclared identifier 'urp_ReflProbes_Count'" 를 만났다. Unity 7 에디터가 없어 Graphics 저장소 master
# (URP 17.7.0, 2026-11-25) 헤더로 이 컴퓨트를 FXC / DXC 컴파일해 확인했다: master 가 Unity 7 의 두 에러 (VertexPositionInputs,
# urp_ReflProbes_Count) 를 그대로 재현하고, 그것을 고치면 FXC 가 아래 float4 배열에서 다시 멈춘다.
# Unity 6 (6000.x) 출력은 기존 그대로 두고 (#else 쪽), Unity 7 에서만 다른 줄을 쓴다.
# Unity 7 URP 에서 없어진 전역. PS 는 URP 17.6 에서도 선언만 있고 읽지 않는다 → Unity 7 에서는 복사하지 않는다.
UNITY7_REMOVED = {"urp_ReflProbes_Count"}
# Unity 6000.7 / 7 의 URP 가 float[N] 을 float4[N] (yzw 패딩, 레지스터 레이아웃 동일) 으로 선언한다 (LightCookieInput.hlsl).
# FXC 는 Store(uint, uint4) 를 받지 않으므로 .x 로 읽는다 (스칼라에도 .x 스위즐이 되어 GLES3 의 float[N] 선언에도 맞다).
UNITY7_SCALAR_X = {"_AdditionalLightsLightTypes", "_AdditionalLightsCookieEnableBits"}
# Forward+ 클러스터 버퍼: URP 17.7+ 는 D3D 등에서 cbuffer float4[] 대신 StructuredBuffer<uint> 로 바뀌었고 LoadZBin / LoadTileWord
# 매크로로 읽는다. 옛 줄 asuint(urp_ZBins[id]) 는 에러 없이 uint 를 uint4 로 복제해 잘못된 데이터를 쓰므로 (Forward+ 라이트 / 반사 프로브가
# 깨짐) 매크로가 있으면 4 워드씩 묶어 PS (17.6) 의 float4 레이아웃으로 복사한다. 버전 대신 매크로 존재로 판별 (URP 17.6 에는 없다).
# URP 17.7+ VolumetricFog.hlsl 이 래스터 셰이더에서만 선언하는 전역 (컴퓨트에는 없다). 이 PS 는 볼류메트릭 / 분석 포그 키워드를 켜지 않아 읽지 않는다
# → URP 17.7+ 헤더로 만든 레이아웃에서도 복사하지 않는다 (2026-12-23).
RASTER_ONLY = {"_DepthEncodingParams", "_DepthDecodingParams", "_VBufferSize", "_VBufferRcpSliceCount", "_VBufferLastSliceDist",
               "_AnalyticFogColor", "_MaxFogDistance", "_VolumetricFilteringEnabled", "_AnalyticFogEnabled", "_AnalyticFogExtinction",
               "_AnalyticFogHeightMode", "_AnalyticFogBaseHeight", "_AnalyticFogExponents",
               "_FogColumnGridSize", "_FogColumnKnotParams"}   # 뒤의 둘은 7000.0.0b2 의 VolumetricFog.hlsl
CLUSTER_LOADERS = {"urp_ZBins": "LoadZBin", "urp_Tiles": "LoadTileWord"}

def gated(cond, comment, new_lines, old_lines):
    out = [f"#if {cond} // {comment}"] + new_lines
    if old_lines:
        out += ["#else"] + old_lines
    return out + ["#endif"]

for name, base_off, size in snapshot:
    k.append(f"    // ---- {name} (스냅샷 오프셋 {base_off}, {size} B) ----")
    for major, typ, mname, dims, moff in layouts[name][1]:
        if mname in RASTER_ONLY:
            continue
        first = len(k)
        mm = re.match(r"(float|half|int|uint|bool|min16float|min16int|min16uint)(\d)?(?:x(\d))?$", typ)
        if not mm:
            sys.exit(f"urp_bindings: unsupported member type {typ} {mname}")
        base, a, b = mm.group(1), mm.group(2), mm.group(3)
        is_bool = base == "bool"
        is_int = base in ("int", "uint", "min16int", "min16uint")
        off0 = base_off + moff
        count = 1
        for d in dims:
            count *= d
        if len(dims) > 1:
            sys.exit(f"urp_bindings: multi-dimensional array {mname}")
        if b:  # 행렬 RxC
            rows, cols = int(a), int(b)
            regs = cols if major != "row_major" else rows
            comps = rows if major != "row_major" else cols
            stride = regs * 16
            def elem(e, rr):
                return f"transpose({e})[{rr}]" if major != "row_major" else f"({e})[{rr}]"
            if dims:
                k.append(f"    if (id < {count}) {{")
                for rr in range(regs):
                    k.append("        " + store(elem(f"{mname}[id]", rr), comps, f"{off0} + id * {stride} + {rr * 16}", is_bool, is_int))
                k.append("    }")
            else:
                k.append("    if (id == 0) {")
                for rr in range(regs):
                    k.append("        " + store(elem(mname, rr), comps, f"{off0 + rr * 16}", is_bool, is_int))
                k.append("    }")
        else:
            ncomp = int(a) if a else 1
            if dims:
                k.append(f"    if (id < {count}) " + store(f"{COPY_FROM.get(mname, mname)}[id]", ncomp, f"{off0} + id * 16", is_bool, is_int))
            else:
                k.append(f"    if (id == 0) " + store(mname, ncomp, f"{off0}", is_bool, is_int))
        # Unity 7 / URP 17.7+ 분기 (위 표). 기존 줄은 #else 쪽에 그대로 남긴다.
        old = k[first:]
        if mname in UNITY7_REMOVED:
            k[first:] = gated("UNITY_VERSION < 70000000", "Unity 7 URP 에 없음 (PS 는 읽지 않는 선언)", old, [])
        elif mname in UNITY7_SCALAR_X:
            if typ == "float4" and len(dims) == 1:
                continue  # URP 17.7+ 헤더로 컴파일한 PS: 선언이 이미 float4[] 라 위에서 만든 줄 (Store4) 이 맞다
            if b or a or len(dims) != 1:
                sys.exit(f"urp_bindings: UNITY7_SCALAR_X expects a scalar array: {typ} {mname}")
            new = [f"    if (id < {count}) " + store(f"{mname}[id].x", 1, f"{off0} + id * 16", is_bool, is_int)]
            k[first:] = gated("UNITY_VERSION >= 60070000", "Unity 6000.7 / 7 URP: float4[] (yzw 패딩) 선언 → .x", new, old)
        elif mname in CLUSTER_LOADERS:
            if typ != "float4" or len(dims) != 1:
                sys.exit(f"urp_bindings: cluster buffer {mname} expected float4[N], got {typ}{dims}")
            ld = CLUSTER_LOADERS[mname]
            words = ", ".join(f"{ld}(id * 4{f' + {w}' if w else ''})" for w in range(4))
            new = [f"    if (id < {count}) _MeshletUrpSnapshot.Store4({off0} + id * 16, uint4({words}));"]
            k[first:] = gated(f"defined({ld})", f"URP 17.7+ (Unity 7): {mname} 가 StructuredBuffer<uint> 일 수 있음 → {ld} 로 4 워드씩", new, old)
k.append("}")
if COMPUTE_IF:
    k.append("#endif // UNITY_VERSION")
io.open(out_compute, "w", encoding="utf-8", newline="\n").write("\n".join(k) + "\n")

print(f"urp_bindings: $Globals b{globals_bind[0][4]} space{globals_bind[0][5]}, {len(cbvs)} CBV / {len(srvs)} SRV / {len(samplers)} sampler (space1), "
      f"snapshot {snapshot_size} B, UnityPerDraw {per_draw_size} B, snapshot groups {align(max_len, 64) // 64}, "
      f"G-buffer PS {len(gbuffer[0])} CBV / {len(gbuffer[1])} SRV")

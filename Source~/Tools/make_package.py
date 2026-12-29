"""UnityMeshShader 모듈 → 배포용 UPM 패키지 폴더 (+ 선택: .tgz) 를 만든다 (2026-11-30).

usage: python -I make_package.py [--release-build DIR] [--out DIR] [--name ID] [--version X.Y.Z] [--with-source] [--with-docs DIR] [--no-tgz] [--zip] [--force]

모듈 폴더 (이 스크립트의 ../..) 를 읽기만 하고 고치지 않는다. 결과:
  <out>/<name>/                 패키지 폴더 (Packages/ 에 임베드하거나 "Add package from disk" 로 설치)
  <out>/<name>-<version>.tgz    배포 파일 (기본, --no-tgz 로 끔): "Install package from tarball" 용 (npm pack 과 같은 package/ 루트)
  <out>/<name>-<version>.zip    --zip 일 때: 패키지 폴더 내용 + Source~ (네이티브 소스 / 빌드 도구) 를 zip 루트에
  <out>/<name>-<version>_binary.zip   --zip 일 때: 패키지 폴더 내용만 (바이너리). 두 zip 모두 풀어서 Packages/<name>/ 에 두거나 "Install package from disk"

버전    : 모듈의 CHANGELOG.md (버전별 작업 기록, 원본) 맨 위 "## [X.Y.Z]" 항목. --version 을 주면 그 항목과 같아야 한다 →
          새 버전은 CHANGELOG.md 에 항목을 먼저 쓴다. CHANGELOG.md 는 패키지 루트에 그대로 들어간다.

배포용: Source~/build_release.bat (URP 기본 설정 = 라이트 256 으로 Build/release 에 빌드, 에디터를 닫을 필요 없음) 후
        python -I Source~/Tools/make_package.py --release-build Source~/Build/release --force [--zip]

넣는 것 : Runtime / Editor (+ Editor/Native~/HuskyMeshopt.dll) / Resources / Shaders / Plugins (DLL 하나),
          Samples~/InstanceWave (Samples 폴더), CHANGELOG.md (모듈), package.json / README.md / Third Party Notices.md (생성)
뺀 것   : Meshlets (프로젝트 메시를 참조하는 예제 에셋), PlayerTest, Source~ (--with-source 면 Build / Tests / SceneBackup 만 빼고 넣음),
          Plugins 의 다른 DLL (build.bat 의 _N 개발 빌드)
DLL     : Runtime/MeshShaderNativeName.cs 가 가리키는 DLL (C# 과 같이 빌드된 것) 을 UnityMeshShader.dll 로 넣고, 패키지 안의
          MeshShaderNativeName.Dll 을 "UnityMeshShader" 로 바꾼다. .meta 는 모듈의 UnityMeshShader.dll.meta GUID 에 PluginImporter
          설정 (Editor + Windows x64) 을 채워 쓴다. 모듈의 .meta 는 build.bat 이 같은 설정으로 만든다 (--dll-meta).
GUID    : 모듈의 .meta 를 그대로 복사한다 → Assets/_HuskyWork/MeshShader 를 지우고 패키지를 설치하면 씬 / 프리팹 참조가 그대로 이어진다.
          새로 만드는 파일 (package.json 등) 의 .meta 는 패키지 이름 + 경로의 MD5 (매번 같은 값).
"""
import argparse
import hashlib
import io
import json
import os
import re
import shutil
import sys
import tarfile
import time
import zipfile

HERE = os.path.dirname(os.path.abspath(__file__))
MODULE = os.path.normpath(os.path.join(HERE, "..", ".."))          # .../MeshShader
SOURCE = os.path.join(MODULE, "Source~")
CHANGELOG = os.path.join(MODULE, "CHANGELOG.md")                   # 버전별 작업 기록 (원본, 2026-12-01 부터 스크립트에 내장하지 않음)

DEFAULT_NAME = "com.huskylibs.rendering.meshshader"
DISPLAY_NAME = "HuskyLibs Mesh Shader (Meshlet Renderer)"   # "Unity …" 는 공식 패키지로 보여 바꿈 (2026-11-30)
BASE_DLL = "UnityMeshShader"
UNITY = "6000.7"            # 기준 에디터 = 6000.7.1f1 (2026-12-24, 전에는 6000.6.9f1)
URP_VERSION = "17.7.0"

COPY_DIRS = ["Runtime", "Editor", "Resources", "Shaders"]
SOURCE_EXCLUDE = {"Build", "Tests", "SceneBackup", "__pycache__"}


def find_project(start):
    d = start
    while True:
        if os.path.isfile(os.path.join(d, "ProjectSettings", "ProjectVersion.txt")):
            return d
        parent = os.path.dirname(d)
        if parent == d:
            return None
        d = parent


def read(path):
    return io.open(path, encoding="utf-8-sig").read()


def write(path, text, crlf=False):
    os.makedirs(os.path.dirname(path), exist_ok=True)
    if crlf:
        text = text.replace("\r\n", "\n").replace("\n", "\r\n")
    io.open(path, "w", encoding="utf-8", newline="").write(text)


# 모듈 UnityMeshShader.dll.meta 의 GUID (2026-11-25 부터, 0.1.0 패키지와 같음). 세션 안 _N 빌드는 build.bat 이 기본 이름 DLL 과
# 그 .meta 를 지우므로, .meta 가 없을 때도 패키지 DLL 의 GUID 가 바뀌지 않게 이 값을 쓴다.
BASE_DLL_GUID = "dd7e05a0f1ae0ae4bb1b37c404dd35ac"


def guid_for(name, rel):
    return hashlib.md5(f"{name}/{rel}".encode("utf-8")).hexdigest()


def text_meta(guid, importer="TextScriptImporter"):
    return (f"fileFormatVersion: 2\nguid: {guid}\n{importer}:\n  externalObjects: {{}}\n  userData: \n"
            f"  assetBundleName: \n  assetBundleVariant: \n")


def plugin_meta(guid, define_constraints=()):
    constraints = "".join(f"\n  - '{c}'" for c in define_constraints) or " []"
    return f"""fileFormatVersion: 2
guid: {guid}
PluginImporter:
  externalObjects: {{}}
  serializedVersion: 2
  iconMap: {{}}
  executionOrder: {{}}
  defineConstraints:{constraints}
  isPreloaded: 0
  isOverridable: 0
  isExplicitlyReferenced: 0
  validateReferences: 1
  platformData:
  - first:
      Any:
    second:
      enabled: 0
      settings: {{}}
  - first:
      Editor: Editor
    second:
      enabled: 1
      settings:
        CPU: x86_64
        DefaultValueInitialized: true
        OS: Windows
  - first:
      Standalone: Win64
    second:
      enabled: 1
      settings:
        CPU: x86_64
  userData:
  assetBundleName:
  assetBundleVariant:
"""


def meta_guid(meta_path):
    m = re.search(r"^guid:\s*([0-9a-f]{32})", read(meta_path), re.M)
    return m.group(1) if m else None


def changelog_versions(text):
    """CHANGELOG.md 의 "## [X.Y.Z] - YYYY-MM-DD" 항목들 (위에서부터)."""
    return re.findall(r"^## \[(\d+\.\d+\.\d+)\](?:\s*-\s*(\d{4}-\d{2}-\d{2}))?", text, re.M)


def copy_tree(src, dst, skip_dirs=()):
    for dp, dns, fns in os.walk(src):
        dns[:] = [d for d in dns if d not in skip_dirs]
        rel = os.path.relpath(dp, src)
        os.makedirs(os.path.join(dst, rel), exist_ok=True)
        for f in fns:
            shutil.copy2(os.path.join(dp, f), os.path.join(dst, rel, f))


def main():
    if not sys.stdout.isatty():
        sys.stdout.reconfigure(encoding="utf-8", errors="replace")  # 파이프 출력 (콘솔이면 Python 이 유니코드로 직접 쓴다)
    if not sys.stderr.isatty():
        sys.stderr.reconfigure(encoding="utf-8", errors="replace")  # sys.exit 메시지
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--out", help="출력 폴더 (기본 <프로젝트>/Builds/Package)")
    ap.add_argument("--name", default=DEFAULT_NAME)
    ap.add_argument("--version", help="패키지 버전 (기본 = CHANGELOG.md 맨 위 항목, 주면 그 항목과 같아야 함)")
    ap.add_argument("--with-source", action="store_true", help="네이티브 소스 / 빌드 도구 (Source~) 포함")
    ap.add_argument("--with-docs", metavar="DIR", help="이 폴더의 .md (+ images/) 를 Documentation~ 에 넣음")
    ap.add_argument("--no-tgz", dest="tgz", action="store_false", help="<name>-<version>.tgz 를 만들지 않음 (기본은 만듦 — 배포 방식 = tarball)")
    ap.add_argument("--zip", action="store_true",
                    help="<name>-<version>.zip (Source~ 포함) 과 <name>-<version>_binary.zip (바이너리만) 도 만듦 (패키지 폴더 내용이 zip 루트)")
    ap.add_argument("--force", action="store_true", help="이미 있는 출력 패키지 폴더를 지우고 다시 만듦")
    ap.add_argument("--release-build", metavar="DIR",
                    help="build_release.bat 결과 폴더 (Source~/Build/release): 그 DLL 과 생성 파일 (MeshletUrpLayout.cs / MeshletShaderIds.cs / "
                         "MeshletUrpSnapshot.compute) 로 넣는다. 없으면 모듈의 개발 DLL (이 프로젝트의 URP 설정)")
    ap.add_argument("--dll-meta", metavar="PATH", help="이 .dll.meta 가 없으면 플러그인 설정을 넣어 만들고 끝냄 (build.bat)")
    a = ap.parse_args()
    if a.dll_meta:
        name = os.path.basename(a.dll_meta)[:-len(".dll.meta")]
        if not os.path.isfile(a.dll_meta):
            write(a.dll_meta, plugin_meta(BASE_DLL_GUID if name == BASE_DLL else guid_for(DEFAULT_NAME, name + ".dll")))
        return 0

    # ---- 버전 = CHANGELOG.md 맨 위 항목 ----
    if not os.path.isfile(CHANGELOG):
        sys.exit(f"make_package: {CHANGELOG} 가 없습니다 (버전별 작업 기록 — 패키지 버전을 여기서 읽음)")
    versions = changelog_versions(read(CHANGELOG))
    if not versions:
        sys.exit("make_package: CHANGELOG.md 에 \"## [X.Y.Z] - YYYY-MM-DD\" 항목이 없습니다")
    if len({v for v, _ in versions}) != len(versions):
        sys.exit("make_package: CHANGELOG.md 에 같은 버전 항목이 두 번 있습니다")
    top = versions[0][0]
    if a.version and a.version != top:
        sys.exit(f"make_package: --version {a.version} 이 CHANGELOG.md 맨 위 항목 [{top}] 과 다릅니다 — 새 버전이면 CHANGELOG.md 에 항목을 먼저 추가")
    a.version = top

    project = find_project(MODULE)
    out_root = os.path.abspath(a.out or os.path.join(project or MODULE, "Builds", "Package"))
    stage = os.path.join(out_root, a.name)
    if os.path.exists(stage):
        if not a.force:
            sys.exit(f"make_package: {stage} 가 이미 있습니다 (--force 로 다시 만듦)")
        shutil.rmtree(stage)
    os.makedirs(stage)
    notes, errors = [], []

    def check_dev_dll(name):
        # 에디터의 "Meshlet 셰이더 만들기" 창이 빌드한 DLL (2026-12-29) 에는 프로젝트의 셰이더가 들어 있다 → 배포하지 않는다
        if re.search(r"_Project(_\d+)?$", name):
            errors.append(f"{name}.dll 에는 이 프로젝트의 셰이더가 들어 있습니다 — build_release.bat 으로 빌드하고 --release-build 를 주세요")

    # ---- 폴더 복사 (.meta 포함) ----
    for d in COPY_DIRS:
        src = os.path.join(MODULE, d)
        if not os.path.isdir(src):
            errors.append(f"모듈에 {d}/ 가 없습니다")
            continue
        copy_tree(src, os.path.join(stage, d))
        shutil.copy2(src + ".meta", os.path.join(stage, d + ".meta"))

    # ---- 네이티브 플러그인: C# 이 가리키는 DLL 하나만, 기본 이름으로 ----
    name_cs = os.path.join(MODULE, "Runtime", "MeshShaderNativeName.cs")
    m = re.search(r'Dll\s*=\s*"([^"]+)"', read(name_cs))
    dll = m.group(1) if m else BASE_DLL
    plugins = os.path.join(MODULE, "Plugins")
    dll_src = os.path.join(plugins, "x86_64", dll + ".dll")
    release = os.path.abspath(a.release_build) if a.release_build else None
    no_base = False
    if release:
        dll_src = os.path.join(release, BASE_DLL + ".dll")
        # 6000.7 프로젝트의 릴리스 빌드에는 6000.6 용 기본 DLL 이 없다 → 기본 DLL 없이 만든다 (패키지 최소 버전이 6000.7, 2026-12-24)
        no_base = not os.path.isfile(dll_src) and os.path.isfile(os.path.join(release, BASE_DLL + "U67.dll"))
        # 릴리스 DLL 과 같이 생성된 C# / 컴퓨트 (URP 설정에 따라 달라지는 것) 로 덮어쓴다. .meta 는 모듈 것 그대로
        for rel_dst, fname in (("Runtime", "MeshletUrpLayout.cs"), ("Runtime", "MeshletShaderIds.cs"), ("Resources", "MeshletUrpSnapshot.compute")):
            src = os.path.join(release, fname)
            if no_base and fname != "MeshletShaderIds.cs":
                continue
            if not os.path.isfile(src):
                errors.append(f"--release-build 에 {fname} 가 없습니다 (build_release.bat 결과가 아님)")
                continue
            if abs(os.path.getmtime(src) - os.path.getmtime(dll_src if os.path.isfile(dll_src) else src)) > 600:
                notes.append(f"주의: 릴리스 {fname} 와 DLL 의 수정 시각이 10 분 넘게 다릅니다")
            shutil.copy2(src, os.path.join(stage, rel_dst, fname))
        if read(os.path.join(release, "MeshletShaderIds.cs")) != read(os.path.join(MODULE, "Runtime", "MeshletShaderIds.cs")):
            notes.append("주의: 릴리스 빌드의 커스텀 셰이더 목록 (MeshletShaderIds.cs) 이 모듈과 다릅니다")
        notes.append(f"릴리스 빌드 {release} 의 DLL / 생성 파일을 넣었습니다")
    else:
        check_dev_dll(dll)
        notes.append("모듈의 개발 DLL (이 프로젝트의 URP 설정으로 빌드) 을 넣었습니다 — 배포용은 build_release.bat 후 --release-build Source~/Build/release")
    base_meta = os.path.join(plugins, "x86_64", BASE_DLL + ".dll.meta")
    dst_dir = os.path.join(stage, "Plugins", "x86_64")
    os.makedirs(dst_dir)
    shutil.copy2(plugins + ".meta", os.path.join(stage, "Plugins.meta"))
    shutil.copy2(os.path.join(plugins, "x86_64.meta"), os.path.join(stage, "Plugins", "x86_64.meta"))
    if no_base:
        notes.append("6000.6 용 기본 DLL 은 넣지 않았습니다 (릴리스 빌드에 없음)")
    elif not os.path.isfile(dll_src):
        errors.append(f"{dll_src} 가 없습니다 (build.bat 으로 빌드)")
    else:
        shutil.copy2(dll_src, os.path.join(dst_dir, BASE_DLL + ".dll"))
        guid = meta_guid(base_meta) if os.path.isfile(base_meta) else BASE_DLL_GUID
        write(os.path.join(dst_dir, BASE_DLL + ".dll.meta"), plugin_meta(guid))
        if dll != BASE_DLL:   # 패키지의 DllImport 이름은 항상 기본 이름
            staged_cs = os.path.join(stage, "Runtime", "MeshShaderNativeName.cs")
            raw = io.open(staged_cs, encoding="utf-8", newline="").read()
            io.open(staged_cs, "w", encoding="utf-8", newline="").write(raw.replace(f'"{dll}"', f'"{BASE_DLL}"'))
            if not release:
                notes.append(f"개발 빌드 {dll}.dll 을 {BASE_DLL}.dll 로 넣고 패키지의 MeshShaderNativeName.Dll 을 바꿨습니다 (같은 바이너리)")
        cs_time, dll_time = os.path.getmtime(name_cs), os.path.getmtime(dll_src)
        if not release and abs(cs_time - dll_time) > 600:
            notes.append(f"주의: {dll}.dll 과 MeshShaderNativeName.cs 의 수정 시각이 {abs(cs_time - dll_time) / 60:.0f} 분 차이 납니다")

    # ---- 다른 Unity 세대용 DLL (2026-12-23, 구분은 build_env.py): 릴리스 폴더에 있으면 그 DLL 과 생성 파일, 없으면 모듈의 DLL.
    #      둘 다 없으면 그 세대도 위 DLL 을 쓴다 ----
    for gen, editor, constraints in (("U67", "Unity 6000.7", ["UNITY_6000_7_OR_NEWER", "!UNITY_7000_0_OR_NEWER"]),
                                     ("U7", "Unity 7", ["UNITY_7000_0_OR_NEWER"])):
        gen_dll = BASE_DLL + gen
        gen_cs = os.path.join(MODULE, "Runtime", f"MeshShaderNativeName{gen}.cs")
        gen_m = re.search(r'Dll\s*=\s*"([^"]+)"', read(gen_cs)) if os.path.isfile(gen_cs) else None
        gen_name = gen_m.group(1) if gen_m else BASE_DLL
        gen_src = os.path.join(release, gen_dll + ".dll") if release else ""
        from_release = os.path.isfile(gen_src)
        if not from_release and not gen_name.startswith(gen_dll):
            notes.append(f"주의: {editor} 용 DLL 이 없습니다 — " + (f"{editor} 에서는 이 패키지를 쓸 수 없습니다" if no_base else
                         f"{editor} 에서는 URP 17.6 으로 빌드한 DLL 을 써서 화면이 URP Lit 과 다를 수 있습니다"))
            continue
        if from_release:
            for rel_dst, fname in (("Runtime", f"MeshletUrpLayout{gen}.cs"), ("Resources", f"MeshletUrpSnapshot{gen}.compute")):
                src = os.path.join(release, fname)
                if not os.path.isfile(src):
                    errors.append(f"--release-build 에 {fname} 가 없습니다")
                    continue
                shutil.copy2(src, os.path.join(stage, rel_dst, fname))
        else:
            check_dev_dll(gen_name)
            gen_src = os.path.join(plugins, "x86_64", gen_name + ".dll")
            if not os.path.isfile(gen_src):
                errors.append(f"{gen_src} 가 없습니다 ({editor} 프로젝트에서 build.bat 으로 빌드)")
                continue
        dst = os.path.join(stage, "Plugins", "x86_64", gen_dll + ".dll")
        shutil.copy2(gen_src, dst)
        gen_meta = os.path.join(plugins, "x86_64", gen_dll + ".dll.meta")
        write(dst + ".meta", plugin_meta(meta_guid(gen_meta) if os.path.isfile(gen_meta) else guid_for(a.name, gen_dll + ".dll"), constraints))
        staged = os.path.join(stage, "Runtime", f"MeshShaderNativeName{gen}.cs")
        raw = io.open(staged, encoding="utf-8", newline="").read()
        io.open(staged, "w", encoding="utf-8", newline="").write(raw.replace(f'"{gen_name}"', f'"{gen_dll}"'))

    # ---- 샘플 ----
    samples = []
    if os.path.isdir(os.path.join(MODULE, "Samples")):
        copy_tree(os.path.join(MODULE, "Samples"), os.path.join(stage, "Samples~", "InstanceWave"))
        samples.append({
            "displayName": "Instance Wave (Burst)",
            "description": "Burst 잡으로 MeshletRenderer 인스턴스 변환을 매 프레임 일부만 갱신하는 동적 인스턴스 예제 (MeshletAsset 은 직접 지정).",
            "path": "Samples~/InstanceWave",
        })

    # ---- 선택: 네이티브 소스 / 문서 ----
    if a.with_source:
        copy_tree(SOURCE, os.path.join(stage, "Source~"), skip_dirs=SOURCE_EXCLUDE)
        notes.append("Source~ 포함 (Build / Tests / SceneBackup 제외). build.bat 은 패키지가 쓰기 가능한 위치 (Packages/ 임베드) 에서만 쓸 수 있습니다")
    if a.with_docs:
        docs = os.path.abspath(a.with_docs)
        dst = os.path.join(stage, "Documentation~")
        os.makedirs(dst)
        for f in sorted(os.listdir(docs)):
            if f.endswith(".md"):
                shutil.copy2(os.path.join(docs, f), dst)
        if os.path.isdir(os.path.join(docs, "images")):
            copy_tree(os.path.join(docs, "images"), os.path.join(dst, "images"))

    # ---- 생성 파일 ----
    layout = read(os.path.join(stage, "Runtime", "MeshletUrpLayoutU67.cs" if no_base else "MeshletUrpLayout.cs"))
    m = re.search(r"MaxVisibleLights\s*=\s*(\d+)", layout)
    max_lights = int(m.group(1)) if m else None
    if max_lights is None:
        errors.append("MeshletUrpLayout.MaxVisibleLights 가 없습니다 (urp_bindings.py 가 예전 버전)")

    package = {
        "name": a.name,
        "version": a.version,
        "displayName": DISPLAY_NAME,
        "description": ("D3D12 메시 셰이더 (Amplification + Mesh Shader) 네이티브 플러그인으로 Mesh 를 meshlet 단위로 그리는 URP 렌더러. "
                        "meshlet 프러스텀 / 콘 / HiZ 오클루전 컬링, 클러스터 LOD, GPU 인스턴싱 (Direct / Indirect), 렌더러 배칭, "
                        "URP Lit 셰이딩 (URP 라이팅 코드 그대로, 패럴랙스 · DBuffer 데칼 포함) + 같은 코드의 Unity 셰이더 Meshlet Lit, LOD 크로스페이드, 그림자, 모션 벡터, SSAO, 레이트레이싱 그림자. "
                        "Windows x64 + Direct3D12 전용."),
        "unity": UNITY,
        "dependencies": {"com.unity.render-pipelines.universal": URP_VERSION},
        "keywords": ["mesh shader", "meshlet", "d3d12", "urp", "lod", "culling"],
        "author": {"name": "HuskyLibs"},
    }
    if samples:
        package["samples"] = samples
    write(os.path.join(stage, "package.json"), json.dumps(package, ensure_ascii=False, indent=2) + "\n")
    write(os.path.join(stage, "package.json.meta"), text_meta(guid_for(a.name, "package.json"), "PackageManifestImporter"))

    for fname, text in generated_docs(a, max_lights).items():
        write(os.path.join(stage, fname), text)
        write(os.path.join(stage, fname + ".meta"), text_meta(guid_for(a.name, fname)))
    # CHANGELOG.md: 모듈 파일 그대로. 모듈 .meta 의 GUID = guid_for(name, "CHANGELOG.md") (0.1.0 ~ 0.5.0 의 생성 .meta 와 같은 값)
    shutil.copy2(CHANGELOG, os.path.join(stage, "CHANGELOG.md"))
    if os.path.isfile(CHANGELOG + ".meta"):
        shutil.copy2(CHANGELOG + ".meta", os.path.join(stage, "CHANGELOG.md.meta"))
    else:
        write(os.path.join(stage, "CHANGELOG.md.meta"), text_meta(guid_for(a.name, "CHANGELOG.md")))
    notes.append(f"CHANGELOG.md: 모듈 파일 ({len(versions)} 개 버전, 맨 위 [{a.version}] {versions[0][1] or '날짜 없음'})")

    # ---- 검사 ----
    errors += validate(stage)
    total = 0
    for dp, dns, fns in os.walk(stage):
        total += sum(os.path.getsize(os.path.join(dp, f)) for f in fns)
    print(f"make_package: {stage} ({total / 1e6:.1f} MB)")
    for n in notes:
        print("  - " + n)
    if max_lights is not None:
        print(f"  - DLL 의 URP MAX_VISIBLE_LIGHTS = {max_lights} (쓰는 프로젝트의 universal-config 데스크톱 값과 같아야 URP Lit 셰이딩)")
    if errors:
        print("오류:")
        for e in errors:
            print("  ! " + e)
        sys.exit(1)

    if a.tgz:
        tgz = os.path.join(out_root, f"{a.name}-{a.version}.tgz")
        with tarfile.open(tgz, "w:gz") as t:
            for dp, dns, fns in os.walk(stage):
                dns.sort()
                for f in sorted(fns):
                    full = os.path.join(dp, f)
                    t.add(full, arcname="package/" + os.path.relpath(full, stage).replace(os.sep, "/"))
        print(f"  - {tgz} ({os.path.getsize(tgz) / 1e6:.1f} MB)")
    if a.zip:
        # 두 벌 (2026-12-01): <name>-<version>.zip = 패키지 + Source~ (네이티브 소스 / 빌드 도구), <name>-<version>_binary.zip = 바이너리만
        zsrc = os.path.join(out_root, f"{a.name}-{a.version}.zip")
        with zipfile.ZipFile(zsrc, "w", zipfile.ZIP_DEFLATED) as z:
            zip_tree(z, stage)
            if not os.path.isdir(os.path.join(stage, "Source~")):   # --with-source 면 이미 스테이지에 있음
                zip_tree(z, SOURCE, "Source~/", skip_dirs=SOURCE_EXCLUDE)
        zbin = os.path.join(out_root, f"{a.name}-{a.version}_binary.zip")
        with zipfile.ZipFile(zbin, "w", zipfile.ZIP_DEFLATED) as z:
            zip_tree(z, stage, skip_top={"Source~"})
        print(f"  - {zsrc} ({os.path.getsize(zsrc) / 1e6:.1f} MB, Source~ 포함)")
        print(f"  - {zbin} ({os.path.getsize(zbin) / 1e6:.1f} MB, 바이너리만)")


def zip_tree(z, src, prefix="", skip_dirs=(), skip_top=()):
    """src 폴더를 zip 의 prefix 아래에 (폴더 항목 포함 — 예전 zip 과 같은 구성). skip_dirs = 모든 깊이, skip_top = src 바로 아래만."""
    for dp, dns, fns in os.walk(src):
        rel = os.path.relpath(dp, src)
        dns[:] = sorted(d for d in dns if d not in skip_dirs and not (rel == "." and d in skip_top))
        arc_dir = prefix + ("" if rel == "." else rel.replace(os.sep, "/") + "/")
        if arc_dir:
            zi = zipfile.ZipInfo(arc_dir, time.localtime(os.path.getmtime(dp))[:6])
            zi.external_attr = 0o40775 << 16 | 0x10
            z.writestr(zi, b"")
        for f in sorted(fns):
            z.write(os.path.join(dp, f), arc_dir + f)


def validate(stage):
    """임포트되는 모든 파일 / 폴더에 .meta, GUID 중복 없음, 모듈 경로 하드코딩 없음."""
    errors, guids = [], {}
    for dp, dns, fns in os.walk(stage):
        rel_dir = os.path.relpath(dp, stage)
        hidden = any(p.endswith("~") or p.startswith(".") for p in rel_dir.split(os.sep) if p != ".")
        if hidden:
            continue
        names = set(fns)
        for n in list(dns) + fns:
            if n.endswith(".meta") or n.endswith("~") or n.startswith("."):
                continue
            if n + ".meta" not in names:
                errors.append(f".meta 없음: {os.path.join(rel_dir, n)}")
        for f in fns:
            if f.endswith(".meta"):
                g = meta_guid(os.path.join(dp, f))
                if g in guids:
                    errors.append(f"GUID 중복 {g}: {guids[g]} / {os.path.join(rel_dir, f)}")
                guids[g] = os.path.join(rel_dir, f)
            elif f.endswith((".cs", ".shader", ".compute", ".hlsl")):
                for line in read(os.path.join(dp, f)).splitlines():
                    if line.lstrip().startswith("//"):
                        continue  # 주석의 예시 경로는 괜찮다
                    for m in re.finditer(r'"Assets/_HuskyWork[^"]*"', line):
                        errors.append(f"모듈 경로 하드코딩: {os.path.join(rel_dir, f)}: {m.group(0)}")
    return errors


def generated_docs(a, max_lights):
    lights = max_lights if max_lights is not None else "?"
    lights_row = ("256 = URP 기본값 (설정 불필요)" if max_lights == 256 else
                  f"**{lights}** — URP 기본값 (256) 과 다름, 아래 \"URP 라이트 수\"")
    readme = f"""# {DISPLAY_NAME}

`{a.name}` {a.version} — D3D12 메시 셰이더 (Amplification Shader + Mesh Shader) 로 Mesh 를 meshlet (기본 ≤ 64 정점 / 124 삼각형 묶음) 단위로
그리는 URP 렌더러. Unity 에는 메시 셰이더 API 가 없어서 네이티브 플러그인 (`Plugins/x86_64/UnityMeshShaderU67.dll`) 이 Unity 의
D3D12 커맨드 리스트에 직접 `DispatchMesh` 를 기록한다.

## 요구 사항

| 항목 | 값 |
|---|---|
| Unity | {UNITY} 이상 (6000.7.1f1 에서 검증) |
| URP | {URP_VERSION} |
| 플랫폼 | Windows x64 (에디터 + Standalone Win64) |
| 그래픽 API | Direct3D12 (Player Settings → Graphics APIs 맨 위). D3D11 등에서는 아무것도 그리지 않는다 |
| GPU | Mesh Shader Tier 1 (NVIDIA Turing 이후, AMD RDNA2 이후, Intel Arc) + Shader Model 6.5. 레이트레이싱 그림자는 DXR 1.1 |
| URP 설정 | universal-config 의 `MAX_VISIBLE_LIGHT_COUNT_DESKTOP` = {lights_row} |

## 설치

- tarball: Package Manager → `+` → *Install package from tarball…* → `{a.name}-{a.version}.tgz`
- 폴더: Package Manager → `+` → *Install package from disk…* → 이 폴더의 `package.json`, 또는 폴더를 프로젝트의 `Packages/` 에 복사 (임베드)
- zip (패키지 내용이 zip 루트): `Packages/{a.name}/` 폴더에 풀거나, 푼 폴더를 위의 *Install package from disk…* 로.
  `{a.name}-{a.version}.zip` 은 네이티브 소스 `Source~/` 포함 (아래 "네이티브 소스"), `{a.name}-{a.version}_binary.zip` 은 바이너리만 (tarball 과 같은 내용)
- `Assets/_HuskyWork/MeshShader` 를 쓰던 프로젝트: 그 폴더를 지운 뒤 설치한다. 스크립트 / 에셋 GUID 가 같아서 씬과 프리팹의 참조가 그대로 이어진다
  (두 곳에 동시에 있으면 GUID 충돌).

## 빠른 시작

1. 씬의 MeshFilter 컴포넌트 메뉴 (⋮) → **Convert To Meshlet Renderer (Mesh Shader)**: MeshletAsset 을 만들고 `MeshletRenderer` 를 붙인 뒤
   원래 머티리얼을 옮기고 Lit 모드로 시작한다 (원래 MeshRenderer 는 끈다).
2. 또는 Project 창에서 메시 / 모델 선택 → **Assets/HuskyWork/Create Meshlet Asset** (또는 Tools/HuskyWork/Meshlet/…) 로 에셋만 만들고
   `MeshletRenderer.asset` 에 지정한다.
3. 새 MeshletAsset 은 `Assets/Meshlets/` 에 생긴다. 에셋 인스펙터에서 빌드 설정 (LOD 포함) 을 바꾸고 Rebuild / Validate 한다.

`MeshletRenderer` 를 직접 붙이면 `debugMode` 기본값이 MeshletId (디버그 색) 이므로 머티리얼로 보려면 **Lit (Material)** 로 바꾼다.

## 기능

- meshlet 컬링: 프러스텀 / 노멀 콘 (AS 단계), HiZ 오클루전 (Indirect 인스턴싱 · 배칭 그룹, 2 단계라 그림은 끈 것과 같다)
- 클러스터 LOD (meshoptimizer clusterlod DAG, 화면 오차 τ 픽셀, 크랙 없음, 잎 면적 보존), LOD 크로스페이드 (`lodCrossFade` — 레벨 경계를
  픽셀 디더로 섞어 전환 팝핑을 거리 구간에 나눔), 레벨 상한 (에셋 LOD 설정 `maxLevel` — 예: 레벨 0 ~ 3 만)
- GPU 인스턴싱 Direct / Indirect, 동적 인스턴스 (`SetInstanceTransforms` / 색 / 숨김 — 바뀐 범위만 업로드), 인스턴스 거리 컬링
  (`instanceCullDistance`), 같은 설정 렌더러 자동 배칭
- URP Lit 셰이딩: URP {URP_VERSION} 의 라이팅 코드 (UniversalFragmentPBR) 를 그대로 컴파일 — 메인 / 추가 라이트 (Forward+), 반사 프로브,
  포그, 렌더링 레이어, 알파 클립 / 알파 투 커버리지, 패럴랙스 (`_PARALLAXMAP` — 색 패스 + SSAO 프리패스), 업스케일 중 URP 전역 밉 바이어스
- URP DBuffer 데칼: 보이는 데칼이 있으면 깊이 프리패스로 데칼 투영기에 meshlet 깊이 / 노멀 (+ Decal Layers 면 렌더링 레이어) 을 주고,
  색 패스가 DBuffer 를 URP 와 같은 식으로 섞는다 (Albedo / Normal / MAOS)
- 그림자: URP 메인 / 추가 라이트 섀도맵에 드리우기 + 받기, 레이트레이싱 그림자 (선택)
- 모션 벡터 (TAA / DLSS 등 시간적 업스케일러), 카메라 깊이 텍스처 갱신, URP SSAO 프리패스
- 커스텀 셰이더: 등록된 Shader Graph 는 surface 함수로 옮겨져 있다 (현재 `Shader Graphs/VegetationSSS_Graph`). 머티리얼 텍스처 12 칸
- **Meshlet Lit 셰이더** (`Shader "HuskyWork/Meshlet Lit"`, `Shaders/MeshletLit/`): 네이티브 표준 Lit 과 1:1 인 Unity 셰이더 (아래)
- 머티리얼 옵션: 투명 (Surface Type / Blend Mode / Preserve Specular — 투명 패스에서 렌더러 단위 뒤→앞 정렬), 스페큘러 하이라이트 / 환경 반사 끄기,
  클리어코트 (URP Complex Lit)
- **Meshlet Unlit 셰이더** (`Shader "HuskyWork/Meshlet Unlit"`, `Shaders/MeshletUnlit/`): URP Unlit 과 같은 식 (베이스 색, 알파 클립, 데칼, SSAO, 포그, 투명),
  네이티브 Unlit 경로와 같은 HLSL. URP Unlit 과 달리 그림자를 드리운다 (MeshletRenderer 와 같게 — 렌더러의 Cast Shadows 로 끈다)

## Meshlet Lit 셰이더

MeshRenderer 로 그려도, 같은 머티리얼을 MeshletRenderer 에 넣어도 같은 셰이딩이 되는 Unity 셰이더.

- 프로퍼티 / 키워드는 MeshletRenderer 가 표준 Lit 으로 읽는 것만 있고 이름은 URP Lit 과 같다 → URP Lit 머티리얼에서 셰이더만 바꿔도 값이 유지된다.
  meshlet 이 지원하지 않는 URP Lit 기능 (라이트맵, 라이트 쿠키 등) 은 이 셰이더에도 없어서, 머티리얼 에디터에서 보이는 것이
  곧 MeshletRenderer 가 그리는 것이다. 패럴랙스 (Height Map, 0.6.0), DBuffer 데칼 (0.7.0), 투명 / 클리어코트 / 하이라이트 · 반사 끄기 (1.0.1) 도 있다.
  URP Lit 에 없는 옵션은 Parallax Occlusion Mapping (1.2.0, `Parallax Occlusion`) 하나이고 기본은 꺼져 있다.
- 색 패스의 표면 / 조명 HLSL (`MeshletLitShared.hlsl`) 은 DLL 안의 네이티브 셰이더와 같은 파일에서 컴파일된다. 검증: MeshRenderer 에서
  URP Lit 과 픽셀 동일, MeshletRenderer 가 Meshlet Lit / URP Lit 머티리얼을 같은 값으로 읽음 (바이트 동일).
- 머티리얼 에디터 `MeshletLitShaderGUI` 가 URP Lit 에디터와 같은 규칙으로 키워드를 정한다.

## 제한 사항

- Windows x64 + Direct3D12 전용. XR, 라이트맵 / APV, 쿠키, 스크린 스페이스 / G 버퍼 데칼 (DBuffer 데칼은 지원) 미지원
- 투명은 렌더러 단위로 정렬한다 (URP 투명 물체와 섞지 않고 meshlet 이 먼저, 한 렌더러 안의 인스턴스는 정렬 없음)
- URP 내부 필드를 리플렉션으로 읽는 기능이 있어 URP {URP_VERSION} 에 맞춰져 있다 (다른 버전은 일부 기능이 꺼질 수 있음)
- 셰이더는 DLL 안에 컴파일돼 있다. 커스텀 셰이더를 추가하거나 URP 설정을 바꾸려면 네이티브 소스 (`Source~`, `build.bat`) 로 DLL 을 다시
  빌드해야 한다 (DXC · MSVC · Windows SDK 필요)

## 네이티브 소스 (`Source~`)

소스 포함 배포본 (`{a.name}-{a.version}.zip`) 에는 네이티브 플러그인 소스와 빌드 도구 `Source~/` 가 있다. Unity 는 `~` 로 끝나는 폴더를
임포트하지 않으므로 설치 결과는 바이너리 배포본과 같다. 커스텀 셰이더를 추가하거나 URP 설정 (라이트 수) 이 다른 프로젝트에서 DLL 을 다시 빌드할 때 쓴다.

- 내용: `Shaders/` (AS / MS / PS / CS HLSL, 커스텀 셰이더), `Source/UnityMeshShader.cpp`, `Tools/` (셰이더 임베드 · URP 바인딩 생성 · 패키징 스크립트),
  `ThirdParty/meshoptimizer`, `Meshopt/` (에디터 LOD 빌더 `HuskyMeshopt.dll` 소스), `build.bat`, `build_release.bat`. 빌드 결과 / 테스트 / 씬 백업은 뺐다.
- `Source~/build.bat [DLL 이름]`: 셰이더 (DXC) → DLL (MSVC) → `Plugins/x86_64/` 와 `Runtime/` (생성 C#) 에 쓴다. 에디터가 열려 있으면 로드된 DLL 이
  잠겨 있으므로 새 이름으로 (`build.bat UnityMeshShader_2`). `Source~/build_release.bat` 은 URP 기본 설정으로 `Source~/Build/release` 에만 빌드.
- 필요: Visual Studio (C++ x64 도구), Windows SDK (`dxc.exe`), 프로젝트와 같은 버전의 Unity 에디터 (PluginAPI), Python 3. 경로는
  `Tools/build_env.py` 가 찾는다 (바꾸려면 환경 변수 `HMS_UNITY_DATA` / `HMS_DXC` / `HMS_VCVARS`).
- 패키지 폴더에 쓰므로 쓰기 가능한 위치 (`Packages/` 에 임베드) 에서만 쓸 수 있다.
- `Shaders/Custom/VegetationSSS.hlsl` 은 프로젝트의 `Assets/SharedAssets/Shaders/HLSL/CustomFunctionNodes.hlsl` 이 있으면 include 한다. 없는
  프로젝트에서도 빌드되며, 이 셰이더의 추가 라이트 산란만 빠진다.
- `Shaders/MeshletLit/MeshletLitShared.hlsl` 은 네이티브와 Meshlet Lit / Unlit 셰이더가 같이 쓴다 — 고치면 DLL 도 다시 빌드한다.

## URP 라이트 수

DLL 의 URP Lit 셰이더는 빌드한 프로젝트의 `MAX_VISIBLE_LIGHT_COUNT_DESKTOP` (= {lights}) 로 컴파일됐다. 이 값은 Forward+ 타일 데이터와
추가 라이트 배열 크기를 정하므로, 쓰는 프로젝트의 값이 다르면 `MeshletUrpLighting` 이 URP Lit 셰이딩을 끄고 근사 Lit (메인 라이트 +
SH) 으로 그린다 (콘솔 경고 + 렌더러 상태에 이유 표시). URP 기본값은 256 이고, 프로젝트가 값을 바꿨다면 (`com.unity.render-pipelines.universal-config`
를 `Packages/` 에 임베드해 `Runtime/ShaderConfig.cs(.hlsl)` 수정) 그 프로젝트에서 `Source~/build.bat` 으로 DLL 을 다시 빌드해야 한다.
32 와 256 은 같은 화면이고 비용도 같다 (2026-11-30 측정: 점광원 31 개 숲 8.8 / 8.1 ms).

## 알려진 문제

- (0.2.0 에서 수정) Indirect 드로우 (GPU 인스턴싱 Indirect, 렌더러 배칭 그룹) 가 GPU 가 프레임을 겹쳐 처리할 때
  (QualitySettings.maxQueuedFrames 2) 그림자를 오래된 값으로 읽던 문제. 0.1.0 에서 보고된 추가 라이트 셰이딩 오류는 지금 재현되지 않아
  수정 여부를 직접 확인하지 못했다. Indirect 화면이 Direct 와 다르면 알려 주세요 (원인 메커니즘은 드라이버 쪽으로 추정, 미확정).

## 문제 해결

- 아무것도 안 그려짐: 그래픽 API 가 D3D12 인지, GPU 가 메시 셰이더를 지원하는지 — `MeshletRenderer` 인스펙터 상태 줄에 이유가 나온다
- 디버그 색으로 보임: `debugMode` 를 Lit (Material) 로
- LOD 빌드 오류: 에디터 전용 `Editor/Native~/HuskyMeshopt.dll` (meshoptimizer) 이 필요하다
"""
    notices = """# Third Party Notices

## meshoptimizer

`Editor/Native~/HuskyMeshopt.dll` (에디터 전용 LOD 빌더) 은 meshoptimizer v1.3 (https://github.com/zeux/meshoptimizer) 의 소스와
`demo/clusterlod.h` (일부 수정) 를 포함해 빌드했다.

```
MIT License

Copyright (c) 2016-2026 Arseny Kapoulkine

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

## Universal Render Pipeline ShaderLibrary

`Plugins/x86_64/UnityMeshShaderU67.dll` 의 URP Lit 픽셀 셰이더와 `Resources/MeshletUrpSnapshotU67.compute` 는
`com.unity.render-pipelines.universal` 17.7.0 의 ShaderLibrary 를 include 해 컴파일했다.
com.unity.render-pipelines.universal copyright © 2020 Unity Technologies ApS — Unity Companion License
(http://www.unity3d.com/legal/licenses/Unity_Companion_License) 에 따라 Unity 를 쓰는 프로젝트에서만 사용할 수 있다.
"""
    return {"README.md": readme, "Third Party Notices.md": notices}   # CHANGELOG.md 는 모듈 파일 (main)


if __name__ == "__main__":
    main()

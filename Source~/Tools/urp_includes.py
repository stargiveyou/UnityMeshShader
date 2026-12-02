"""DXC 가 Unity 셰이더 include 경로 "Packages/<패키지>/..." 를 찾도록 Build/inc/Packages/<패키지> 디렉터리 정션을 만든다 (2026-11-26).

usage: python -I urp_includes.py <Build/inc> <프로젝트 루트> <에디터 Data 폴더>

패키지 위치 (Unity 와 같은 순서): <프로젝트>/Packages/<이름> (임베디드) → <프로젝트>/Library/PackageCache/<이름>@<해시> →
<에디터>/Resources/PackageManager/BuiltInPackages/<이름> (universal-config 처럼 에디터에 들어 있는 것).
정션이 이미 같은 곳을 가리키면 그대로 둔다 (URP 가 업데이트되면 해시 폴더가 바뀌어 다시 만든다).
"""
import glob
import os
import subprocess
import sys

inc, project, editor_data = sys.argv[1:4]
packages = [
    "com.unity.render-pipelines.universal",
    "com.unity.render-pipelines.core",
    "com.unity.render-pipelines.universal-config",
]
root = os.path.join(inc, "Packages")
os.makedirs(root, exist_ok=True)


# HMS_URP_CONFIG=builtin (build_release.bat): universal-config 를 프로젝트 임베드본 대신 에디터 내장본 (URP 기본값, MAX_VISIBLE_LIGHT_COUNT_DESKTOP 256)
# 으로 — 배포 DLL 은 URP 기본 설정 프로젝트용으로 빌드한다 (2026-11-30, 이 프로젝트는 임베드본 32).
BUILTIN_ONLY = {"com.unity.render-pipelines.universal-config"} if os.environ.get("HMS_URP_CONFIG", "").lower() == "builtin" else set()


def find(name):
    if name in BUILTIN_ONLY:
        builtin = os.path.join(editor_data, "Resources", "PackageManager", "BuiltInPackages", name)
        return builtin if os.path.isdir(builtin) else None
    embedded = os.path.join(project, "Packages", name)
    if os.path.isdir(embedded):
        return embedded
    cached = sorted(glob.glob(os.path.join(project, "Library", "PackageCache", name + "@*")))
    if cached:
        return cached[-1]
    cached = os.path.join(project, "Library", "PackageCache", name)
    if os.path.isdir(cached):
        return cached
    builtin = os.path.join(editor_data, "Resources", "PackageManager", "BuiltInPackages", name)
    if os.path.isdir(builtin):
        return builtin
    return None


for name in packages:
    target = find(name)
    if target is None:
        sys.exit(f"urp_includes: package {name} not found (project {project}, editor {editor_data})")
    target = os.path.abspath(target)
    link = os.path.join(root, name)
    if os.path.lexists(link):
        try:
            current = os.path.realpath(link)
        except OSError:
            current = ""
        if os.path.normcase(current) == os.path.normcase(os.path.realpath(target)):
            continue
        os.rmdir(link)  # 정션만 지운다 (대상 폴더는 그대로)
    r = subprocess.run(["cmd", "/c", "mklink", "/J", link, target], capture_output=True, text=True)
    if r.returncode != 0:
        sys.exit(f"urp_includes: mklink failed for {name}: {r.stdout} {r.stderr}")
    print(f"urp_includes: {name} -> {target}")

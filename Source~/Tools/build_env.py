"""build.bat 이 쓸 도구 경로를 찾아 NAME=값 줄로 출력한다 (2026-12-23). 에디터 버전은 프로젝트의 ProjectVersion.txt 를 따른다.

usage: python -I build_env.py <프로젝트 루트>

한 저장소로 Unity 6 과 7 을 함께 지원한다: 결과 파일은 세대별로 따로다.
  GEN = 빈 값 : 6000.6 이하 (URP 17.6)
  GEN = U67   : 6000.7 (URP 17.7)
  GEN = U7    : 7000.0 이상 (URP 17.7). 6000.7 과 URP 버전 번호는 같지만 cbuffer 순서, 직접광 식, 그림자 함수가 다르다 (6000.7.1f1 / 7000.0.0b2 비교)
GEN 이 있으면 UnityMeshShader<GEN>.dll, MeshShaderNativeName<GEN>.cs, MeshletUrpLayout<GEN>.cs, MeshletUrpSnapshot<GEN>.compute 를 쓰고
다른 세대의 파일은 건드리지 않는다. 같은 구분이 urp_bindings.py 와 make_package.py 에도 있다.

출력: UNITY_DATA (에디터 Data 폴더), UNITY_VER (셰이더 UNITY_VERSION 값, 6000.6.9 = 60060009, 7000.0.0 = 70000000), GEN, DXC, VCVARS
환경 변수로 바꾸기: HMS_UNITY_DATA, HMS_DXC (dxc.exe), HMS_VCVARS (vcvars64.bat 또는 vcvarsx86_amd64.bat)
"""
import glob
import io
import json
import os
import re
import subprocess
import sys


def fail(message):
    sys.exit("build_env: " + message)


def version_key(path):
    return [int(n) for n in re.findall(r"\d+", path)]


def find_unity(version):
    override = os.environ.get("HMS_UNITY_DATA")
    if override:
        return override
    roots = [os.path.join(os.environ.get("ProgramFiles", r"C:\Program Files"), "Unity", "Hub", "Editor")]
    # Unity Hub 에서 바꾼 설치 위치
    secondary = os.path.join(os.environ.get("APPDATA", ""), "UnityHub", "secondaryInstallPath.json")
    if os.path.isfile(secondary):
        path = json.load(io.open(secondary, encoding="utf-8"))
        if isinstance(path, str) and path:
            roots.append(path)
    for root in roots:
        data = os.path.join(root, version, "Editor", "Data")
        if os.path.isdir(data):
            return data
    fail(f"Unity {version} not found under {roots} (set HMS_UNITY_DATA to the editor's Data folder)")


def find_dxc():
    override = os.environ.get("HMS_DXC")
    if override:
        return override
    kits = os.path.join(os.environ.get("ProgramFiles(x86)", r"C:\Program Files (x86)"), "Windows Kits", "10", "bin")
    found = sorted(glob.glob(os.path.join(kits, "10.*", "x64", "dxc.exe")), key=version_key)
    if found:
        return found[-1]
    fail(f"dxc.exe not found under {kits} (install the Windows SDK or set HMS_DXC)")


def vcvars_name(install):
    # 64비트 호스트 컴파일러 없이 32비트 호스트용만 설치된 경우가 있다 (둘 다 x64 DLL 을 만든다)
    tools = os.path.join(install, "VC", "Tools", "MSVC")
    default = os.path.join(install, "VC", "Auxiliary", "Build", "Microsoft.VCToolsVersion.default.txt")
    version = io.open(default, encoding="utf-8-sig").read().strip() if os.path.isfile(default) else "*"
    for host, name in (("Hostx64", "vcvars64.bat"), ("Hostx86", "vcvarsx86_amd64.bat")):
        if glob.glob(os.path.join(glob.escape(tools), version, "bin", host, "x64", "cl.exe")):
            return name
    return "vcvars64.bat"


def find_vcvars():
    override = os.environ.get("HMS_VCVARS")
    if override:
        return override
    vswhere = os.path.join(os.environ.get("ProgramFiles(x86)", r"C:\Program Files (x86)"), "Microsoft Visual Studio", "Installer", "vswhere.exe")
    if os.path.isfile(vswhere):
        # 컴파일러가 있는데 VC.Tools 구성 요소는 등록되지 않은 설치가 있어 (2026-12-23), 못 찾으면 그 조건 없이 다시 찾는다
        for requires in (["-latest", "-requires", "Microsoft.VisualStudio.Component.VC.Tools.x86.x64"], ["-sort"]):
            out = subprocess.run([vswhere, "-products", "*", *requires, "-property", "installationPath", "-utf8"],
                                 capture_output=True, encoding="utf-8").stdout
            for install in out.splitlines():
                install = install.strip()
                path = os.path.join(install, "VC", "Auxiliary", "Build", vcvars_name(install))
                if os.path.isfile(path):
                    return path
    fail("vcvars batch file not found (install Visual Studio with the C++ x64 tools or set HMS_VCVARS)")


text = io.open(os.path.join(sys.argv[1], "ProjectSettings", "ProjectVersion.txt"), encoding="utf-8-sig").read()
m = re.search(r"m_EditorVersion:\s*((\d+)\.(\d+)\.(\d+)\S*)", text)
if not m:
    fail("m_EditorVersion not found in ProjectVersion.txt")
major, minor, patch = (int(m.group(i)) for i in (2, 3, 4))
result = {
    "UNITY_DATA": find_unity(m.group(1)),
    "UNITY_VER": str((major + minor) * 10000 + patch),
    "GEN": "U7" if major >= 7000 else "U67" if (major, minor) >= (6000, 7) else "",
    "DXC": find_dxc(),
    "VCVARS": find_vcvars(),
}
for name in ("UNITY_DATA", "DXC", "VCVARS"):
    if not os.path.exists(result[name]):
        fail(f"{name} does not exist: {result[name]}")
for name, value in result.items():
    print(f"{name}={value}")

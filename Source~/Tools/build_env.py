"""build.bat 이 쓸 도구 경로를 찾아 NAME=값 줄로 출력한다 (2026-12-23). 에디터 버전은 프로젝트의 ProjectVersion.txt 를 따른다.

usage: python -I build_env.py <프로젝트 루트>

출력: UNITY_DATA (에디터 Data 폴더), UNITY_VER (셰이더 UNITY_VERSION 값, 6000.6.9 = 60060009, 7000.0.0 = 70000000), DXC, VCVARS
환경 변수로 바꾸기: HMS_UNITY_DATA, HMS_DXC (dxc.exe), HMS_VCVARS (vcvars64.bat)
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


def find_vcvars():
    override = os.environ.get("HMS_VCVARS")
    if override:
        return override
    vswhere = os.path.join(os.environ.get("ProgramFiles(x86)", r"C:\Program Files (x86)"), "Microsoft Visual Studio", "Installer", "vswhere.exe")
    if os.path.isfile(vswhere):
        out = subprocess.run([vswhere, "-latest", "-products", "*", "-requires", "Microsoft.VisualStudio.Component.VC.Tools.x86.x64",
                              "-property", "installationPath", "-utf8"], capture_output=True, encoding="utf-8").stdout
        for install in out.splitlines():
            path = os.path.join(install.strip(), "VC", "Auxiliary", "Build", "vcvars64.bat")
            if os.path.isfile(path):
                return path
    fail("vcvars64.bat not found (install Visual Studio with the C++ x64 tools or set HMS_VCVARS)")


text = io.open(os.path.join(sys.argv[1], "ProjectSettings", "ProjectVersion.txt"), encoding="utf-8-sig").read()
m = re.search(r"m_EditorVersion:\s*((\d+)\.(\d+)\.(\d+)\S*)", text)
if not m:
    fail("m_EditorVersion not found in ProjectVersion.txt")
major, minor, patch = (int(m.group(i)) for i in (2, 3, 4))
result = {
    "UNITY_DATA": find_unity(m.group(1)),
    "UNITY_VER": str((major + minor) * 10000 + patch),
    "DXC": find_dxc(),
    "VCVARS": find_vcvars(),
}
for name in ("UNITY_DATA", "DXC", "VCVARS"):
    if not os.path.exists(result[name]):
        fail(f"{name} does not exist: {result[name]}")
for name, value in result.items():
    print(f"{name}={value}")

"""커스텀 셰이더 목록 -> C# 상수, 플러그인의 이름 표, 프로젝트 셰이더 include 파일.

usage: python -I shader_ids.py <MeshletShaders.hlsl> <out MeshletShaderIds.cs> [<프로젝트 루트> <Build 폴더>]

셰이더는 두 곳에 있다.
  모듈     : Shaders/MeshletShaders.hlsl 의 MESHLET_SHADER_LIST + Custom/<이름>.hlsl. ID 1..31 을 쓴다. 저장소에 올라간다.
  프로젝트 : 프로젝트 폴더 (기본 Assets/MeshletShaders, ProjectSettings/MeshletShaders.json 의 "folder" 로 바꿈) 의 *.hlsl 중
             "// @meshlet-shader id=<32..63>" 줄이 있는 파일. 이름 = 파일 이름. "Meshlet 셰이더 만들기" 창이 만든다 (2026-12-29).
             모듈 폴더에는 아무것도 쓰지 않으므로 프로젝트의 셰이더가 모듈 저장소에 섞이지 않는다.

출력
  <out MeshletShaderIds.cs>                   모듈 셰이더의 ID (HLSL 과 C# 이 같은 ID 를 쓰도록 목록은 HLSL 한 곳에만 둔다)
  <Build 폴더>/project/MeshletProjectShaders.hlsl  프로젝트 셰이더 include + MESHLET_PROJECT_SHADER_LIST (MeshletShaders.hlsl 이 읽는다)
  <Build 폴더>/ShaderNamesGenerated.h         ID -> 이름 표 (HMS_GetShaderName: C# 이 이 DLL 에 셰이더가 들어 있는지 확인한다)

검사: ID 범위, 중복 없음, 이름마다 함수 3개 (<이름>_Alpha / _NormalTS / _Surface).
HMS_PROJECT_SHADERS=0 이면 프로젝트 셰이더를 넣지 않는다 (build_release.bat: 배포 DLL).
"""
import io
import json
import os
import re
import sys

MAX_ID = 63
FIRST_PROJECT_ID = 32   # C# MeshletShaderRegistry.k_FirstProjectId
DEFAULT_FOLDER = "Assets/MeshletShaders"


def fail(message):
    sys.exit("shader_ids: " + message)


def read(path):
    return io.open(path, encoding="utf-8-sig").read()


def write(path, text, newline="\n"):
    os.makedirs(os.path.dirname(os.path.abspath(path)), exist_ok=True)
    io.open(path, "w", encoding="utf-8", newline=newline).write(text)


def check_functions(name, src, where):
    for suffix in ("_Alpha", "_NormalTS", "_Surface"):
        if not re.search(r"\b" + re.escape(name + suffix) + r"\s*\(", src):
            fail(f"{where} does not define {name}{suffix}")


def module_shaders(hlsl_path):
    text = read(hlsl_path)
    shader_dir = os.path.dirname(os.path.abspath(hlsl_path))
    m = re.search(r"#define\s+MESHLET_SHADER_LIST\(X\)\s*\\\r?\n((?:[^\n]*\\\r?\n)*[^\n]*)", text)
    if not m:
        fail("MESHLET_SHADER_LIST not found in " + hlsl_path)
    entries = [(int(i), n) for i, n in re.findall(r"X\(\s*(\d+)\s*,\s*([A-Za-z_]\w*)\s*\)", m.group(1))]
    if not entries:
        fail("MESHLET_SHADER_LIST is empty")
    includes = set(re.findall(r'^\s*#include\s+"Custom/([A-Za-z_]\w*)\.hlsl"', text, re.M))
    for _, name in entries:
        if name not in includes:
            fail(f'{name}: #include "Custom/{name}.hlsl" is missing in MeshletShaders.hlsl')
        src_path = os.path.join(shader_dir, "Custom", name + ".hlsl")
        if not os.path.isfile(src_path):
            fail(f"{src_path} does not exist")
        check_functions(name, read(src_path), f"Custom/{name}.hlsl")
    return entries


def project_folder(project):
    settings = os.path.join(project, "ProjectSettings", "MeshletShaders.json")
    folder = ""
    if os.path.isfile(settings):
        try:
            folder = json.loads(read(settings)).get("folder", "")
        except (ValueError, AttributeError):
            fail(f"{settings} is not valid JSON")
    return os.path.normpath(os.path.join(project, folder or DEFAULT_FOLDER))


def project_shaders(project):
    """[(id, 이름, 절대 경로)], ID 순."""
    if os.environ.get("HMS_PROJECT_SHADERS") == "0":
        return []
    found = []
    for dirpath, dirnames, filenames in os.walk(project_folder(project)):
        dirnames.sort()
        for filename in sorted(filenames):
            if not filename.lower().endswith(".hlsl"):
                continue
            path = os.path.join(dirpath, filename)
            src = read(path)
            m = re.search(r"^\s*//\s*@meshlet-shader\s+id=(\d+)\s*$", src, re.M)
            if not m:
                continue   # 셰이더가 include 하는 보조 파일
            sid, name = int(m.group(1)), filename[:-len(".hlsl")]
            if not re.fullmatch(r"[A-Za-z_]\w*", name, re.A):
                fail(f"{path}: the file name must be an identifier (letters, digits, _)")
            if not FIRST_PROJECT_ID <= sid <= MAX_ID:
                fail(f"{path}: id {sid} is out of range ({FIRST_PROJECT_ID}..{MAX_ID})")
            check_functions(name, src, path)
            found.append((sid, name, path))
    return sorted(found)


def main():
    hlsl_path, out_cs = sys.argv[1:3]
    project, build = sys.argv[3:5] if len(sys.argv) > 3 else (None, None)
    module = module_shaders(hlsl_path)
    extra = project_shaders(project) if project else []

    ids, names = {}, set()
    for sid, name in module + [(sid, name) for sid, name, _ in extra]:
        if not 1 <= sid <= MAX_ID:
            fail(f"{name}: id {sid} is out of range (1..{MAX_ID})")
        if sid in ids:
            fail(f"id {sid} is used by both {ids[sid]} and {name}")
        if name in names:
            fail(f"{name} is listed twice")
        ids[sid] = name
        names.add(name)

    module_ids = dict(module)
    table = ['"Standard"'] + [f'"{module_ids[i]}"' if i in module_ids else "null" for i in range(1, max(module_ids) + 1)]
    cs = [
        "// Generated by Source~/Tools/shader_ids.py from Source~/Shaders/MeshletShaders.hlsl (MESHLET_SHADER_LIST) - do not edit.",
        "namespace HuskyLibs.Rendering.MeshShader",
        "{",
        "    /// <summary>커스텀 셰이더 ID (DrawData.materialFlags bit 26..31). 0 = 표준 Lit 표면.</summary>",
        "    public static class MeshletShaderIds",
        "    {",
        "        public const int Standard = 0;",
        *(f"        public const int {name} = {sid};" for sid, name in sorted(module)),
        "",
        "        /// <summary>ID → 이름 (HLSL 함수 접두사). 비어 있는 ID 는 null.</summary>",
        "        public static readonly string[] names = { " + ", ".join(table) + " };",
        "    }",
        "}",
        "",
    ]
    write(out_cs, "\n".join(cs), "\r\n")

    if build:
        lines = ["// Generated by Source~/Tools/shader_ids.py - do not edit."]
        lines += [f'#include "{path.replace(os.sep, "/")}"' for _, _, path in extra]
        lines += ["#undef MESHLET_PROJECT_SHADER_LIST",
                  "#define MESHLET_PROJECT_SHADER_LIST(X)" + "".join(f" \\\n    X({sid}, {name})" for sid, name, _ in extra), ""]
        write(os.path.join(build, "project", "MeshletProjectShaders.hlsl"), "\n".join(lines))
        lines = ["// Generated by Source~/Tools/shader_ids.py - do not edit.", "#pragma once",
                 f"static const char* const g_CustomShaderNames[{MAX_ID + 1}] = {{"]
        lines += [f'    /* {i} */ ' + (f'"{ids[i]}",' if i in ids else "nullptr,") for i in range(MAX_ID + 1)]
        write(os.path.join(build, "ShaderNamesGenerated.h"), "\n".join(lines + ["};", ""]))
    print(f"shader_ids: {len(module)} module shader(s), {len(extra)} project shader(s)"
          + "".join(f"\n  {sid} {name}" for sid, name, _ in extra))


main()

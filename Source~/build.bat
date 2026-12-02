@echo off
rem UnityMeshShader native plugin build (ASCII only - cmd parses this file in the OEM code page)
rem Location: the module's Source~ folder (Unity ignores folders ending with '~'). Every path is derived from this file's own
rem           location: module = parent folder, Unity project = first folder above it with ProjectSettings\ProjectVersion.txt
rem   1) DXC (Windows SDK, signed via dxil.dll): cube PoC + meshlet AS/MS/PS (+alpha test PS) + instance cull CS + motion vector MS/PS + shadow caster MS/PS -> SM 6.5 DXIL
rem      + URP Lit PS (Shaders\MeshletUrpLit.hlsl compiles the URP 17.6 ShaderLibrary: -HV 2018, URP resources auto-bound to space1,
rem        include paths via directory junctions Build\inc\Packages\... made by Tools\urp_includes.py)
rem      + Tools\urp_bindings.py: DXC binding dump -> Build\UrpBindingsGenerated.h, Runtime\MeshletUrpLayout.cs, Resources\MeshletUrpSnapshot.compute
rem      + custom shaders (2026-11-27): Shaders\MeshletShaders.hlsl lists Shaders\Custom\*.hlsl (surface functions selected by shader id);
rem        Tools\shader_ids.py turns that list into Runtime\MeshletShaderIds.cs. Custom shaders may include project HLSL
rem        (Shader Graph custom function files) by project path: #include "Assets/..." (-I project root, URP Lit PS only)
rem   2) embed DXIL into a C++ header
rem   3) MSVC -> ..\Plugins\x86_64\<DLL_NAME>.dll
rem   4) write ..\Runtime\MeshShaderNativeName.cs (DllImport name)
rem   5) delete older UnityMeshShader*.dll that are not locked by the editor
rem
rem usage:  build.bat [DLL_NAME] [nodeploy]
rem   DLL_NAME  default UnityMeshShader. The Unity editor keeps a loaded native DLL locked until it
rem             exits: with the editor closed use the default name, while it is open use a new name
rem             (build.bat UnityMeshShader_2) and rename back after restarting the editor.
rem   nodeploy  compile only (steps 1-3 into .\Build), do not touch Plugins or Runtime
setlocal EnableDelayedExpansion
set ROOT=%~dp0
set DLL_NAME=%1
if "%DLL_NAME%"=="" set DLL_NAME=UnityMeshShader
set PLUGIN_DIR=%ROOT%..\Plugins\x86_64
set RUNTIME_DIR=%ROOT%..\Runtime
set BUILD=%ROOT%Build
rem HMS_BUILD_DIR overrides the intermediate/output folder (build_release.bat: Build\release, used with nodeploy)
if defined HMS_BUILD_DIR set BUILD=%HMS_BUILD_DIR%
set DXC="C:\Program Files (x86)\Windows Kits\10\bin\10.0.26100.0\x64\dxc.exe"
set UNITY_API="C:\Program Files\Unity\Hub\Editor\6000.6.9f1\Editor\Data\PluginAPI"
set UNITY_DATA=C:\Program Files\Unity\Hub\Editor\6000.6.9f1\Editor\Data
set VCVARS="C:\Program Files\Microsoft Visual Studio\2022\Community\VC\Auxiliary\Build\vcvars64.bat"

rem Unity project root: walk up from this folder (the module may sit at any depth under Assets or Packages)
set PROJECT_DIR=%ROOT:~0,-1%
:find_project
if exist "%PROJECT_DIR%\ProjectSettings\ProjectVersion.txt" goto :project_found
for %%I in ("%PROJECT_DIR%\..") do set PARENT_DIR=%%~fI
if /I "%PARENT_DIR%"=="%PROJECT_DIR%" goto :no_project
set PROJECT_DIR=%PARENT_DIR%
goto :find_project
:no_project
echo Unity project root ^(ProjectSettings\ProjectVersion.txt^) not found above %ROOT%
goto :fail
:project_found

if not exist "%BUILD%" mkdir "%BUILD%"
if not exist "%PLUGIN_DIR%" mkdir "%PLUGIN_DIR%"

rem custom shader list -> C# ids (validates the list: unique ids, Custom\<Name>.hlsl with <Name>_Alpha / _NormalTS / _Surface)
set SHADER_IDS_CS=%BUILD%\MeshletShaderIds.cs
if /I not "%2"=="nodeploy" set SHADER_IDS_CS=%RUNTIME_DIR%\MeshletShaderIds.cs
python -I "%ROOT%Tools\shader_ids.py" "%ROOT%Shaders\MeshletShaders.hlsl" "%SHADER_IDS_CS%" || goto :fail

set CUBES=%ROOT%Shaders\MeshShaderPoC.hlsl
set MESHLET=%ROOT%Shaders\MeshletRender.hlsl
%DXC% -nologo -T as_6_5 -E ASMain    -O3 -Qstrip_debug -Fo "%BUILD%\as.cso"         "%CUBES%"   || goto :fail
%DXC% -nologo -T ms_6_5 -E MSMain    -O3 -Qstrip_debug -Fo "%BUILD%\ms.cso"         "%CUBES%"   || goto :fail
%DXC% -nologo -T ps_6_5 -E PSMain    -O3 -Qstrip_debug -Fo "%BUILD%\ps.cso"         "%CUBES%"   || goto :fail
%DXC% -nologo -T as_6_5 -E ASMeshlet -O3 -Qstrip_debug -Fo "%BUILD%\as_meshlet.cso" "%MESHLET%" || goto :fail
%DXC% -nologo -T ms_6_5 -E MSMeshlet -O3 -Qstrip_debug -Fo "%BUILD%\ms_meshlet.cso" "%MESHLET%" || goto :fail
%DXC% -nologo -T ps_6_5 -E PSMeshlet -O3 -Qstrip_debug -Fo "%BUILD%\ps_meshlet.cso" "%MESHLET%" || goto :fail
%DXC% -nologo -T ps_6_5 -E PSMeshletAlphaTest -O3 -Qstrip_debug -Fo "%BUILD%\ps_meshlet_alphatest.cso" "%MESHLET%" || goto :fail
%DXC% -nologo -T cs_6_5 -E CSCullInstances -O3 -Qstrip_debug -Fo "%BUILD%\cs_cull_instances.cso" "%MESHLET%" || goto :fail
%DXC% -nologo -T cs_6_5 -E CSCullLodChunks -O3 -Qstrip_debug -Fo "%BUILD%\cs_cull_lod_chunks.cso" "%MESHLET%" || goto :fail
%DXC% -nologo -T cs_6_5 -E CSLodChunkArgs -O3 -Qstrip_debug -Fo "%BUILD%\cs_lod_chunk_args.cso" "%MESHLET%" || goto :fail
%DXC% -nologo -T ms_6_5 -E MSMeshletMotion -O3 -Qstrip_debug -Fo "%BUILD%\ms_meshlet_motion.cso" "%MESHLET%" || goto :fail
%DXC% -nologo -T ps_6_5 -E PSMeshletMotion -O3 -Qstrip_debug -Fo "%BUILD%\ps_meshlet_motion.cso" "%MESHLET%" || goto :fail
%DXC% -nologo -T ps_6_5 -E PSMeshletMotionAlphaTest -O3 -Qstrip_debug -Fo "%BUILD%\ps_meshlet_motion_alphatest.cso" "%MESHLET%" || goto :fail
%DXC% -nologo -T ms_6_5 -E MSMeshletShadow -O3 -Qstrip_debug -Fo "%BUILD%\ms_meshlet_shadow.cso" "%MESHLET%" || goto :fail
%DXC% -nologo -T ps_6_5 -E PSMeshletShadowAlphaTest -O3 -Qstrip_debug -Fo "%BUILD%\ps_meshlet_shadow_alphatest.cso" "%MESHLET%" || goto :fail
rem SSAO prepass (2026-11-27): world normal into URP _CameraNormalsTexture + depth
%DXC% -nologo -T ps_6_5 -E PSMeshletDepthNormals -O3 -Qstrip_debug -Fo "%BUILD%\ps_meshlet_depthnormals.cso" "%MESHLET%" || goto :fail
%DXC% -nologo -T ps_6_5 -E PSMeshletDepthNormalsAlphaTest -O3 -Qstrip_debug -Fo "%BUILD%\ps_meshlet_depthnormals_alphatest.cso" "%MESHLET%" || goto :fail
rem   + rendering layers (2026-12-02, decal layers): second target = URP rendering layers texture (uint)
%DXC% -nologo -T ps_6_5 -E PSMeshletDepthNormalsLayers -O3 -Qstrip_debug -Fo "%BUILD%\ps_meshlet_depthnormals_layers.cso" "%MESHLET%" || goto :fail
%DXC% -nologo -T ps_6_5 -E PSMeshletDepthNormalsLayersAlphaTest -O3 -Qstrip_debug -Fo "%BUILD%\ps_meshlet_depthnormals_layers_alphatest.cso" "%MESHLET%" || goto :fail
rem HiZ occlusion culling (2026-11-27): depth -> R32F mip pyramid (single-sample / MSAA depth, then 2x2 reduce)
set HIZ=%ROOT%Shaders\MeshletHiZ.hlsl
%DXC% -nologo -T cs_6_5 -E CSHiZDepth -O3 -Qstrip_debug -Fo "%BUILD%\cs_hiz_depth.cso" "%HIZ%" || goto :fail
%DXC% -nologo -T cs_6_5 -E CSHiZDepth -D HIZ_MSAA=1 -O3 -Qstrip_debug -Fo "%BUILD%\cs_hiz_depth_ms.cso" "%HIZ%" || goto :fail
%DXC% -nologo -T cs_6_5 -E CSHiZReduce -O3 -Qstrip_debug -Fo "%BUILD%\cs_hiz_reduce.cso" "%HIZ%" || goto :fail

rem URP Lit PS: URP ShaderLibrary include junctions, 4 variants (metallic / specular setup x opaque / alpha test)
python -I "%ROOT%Tools\urp_includes.py" "%BUILD%\inc" "%PROJECT_DIR%" "%UNITY_DATA%" || goto :fail
set URPLIT=%ROOT%Shaders\MeshletUrpLit.hlsl
set URPFLAGS=-nologo -HV 2018 -auto-binding-space 1 -O3 -Qstrip_debug -I "%BUILD%\inc" -I "%PROJECT_DIR%"
%DXC% %URPFLAGS% -T ps_6_5 -E PSMeshletUrpLit -Fc "%BUILD%\urp_lit_bindings.txt" -Fo "%BUILD%\ps_urp_lit.cso" "%URPLIT%" || goto :fail
%DXC% %URPFLAGS% -T ps_6_5 -E PSMeshletUrpLitAlphaTest -Fo "%BUILD%\ps_urp_lit_alphatest.cso" "%URPLIT%" || goto :fail
%DXC% %URPFLAGS% -D _SPECULAR_SETUP=1 -T ps_6_5 -E PSMeshletUrpLit -Fo "%BUILD%\ps_urp_lit_spec.cso" "%URPLIT%" || goto :fail
%DXC% %URPFLAGS% -D _SPECULAR_SETUP=1 -T ps_6_5 -E PSMeshletUrpLitAlphaTest -Fo "%BUILD%\ps_urp_lit_spec_alphatest.cso" "%URPLIT%" || goto :fail
set URP_LAYOUT_CS=%BUILD%\MeshletUrpLayout.cs
set URP_SNAPSHOT=%BUILD%\MeshletUrpSnapshot.compute
if /I not "%2"=="nodeploy" set URP_LAYOUT_CS=%RUNTIME_DIR%\MeshletUrpLayout.cs
if /I not "%2"=="nodeploy" set URP_SNAPSHOT=%ROOT%..\Resources\MeshletUrpSnapshot.compute
if /I not "%2"=="nodeploy" if not exist "%ROOT%..\Resources" mkdir "%ROOT%..\Resources"
python -I "%ROOT%Tools\urp_bindings.py" "%BUILD%\urp_lit_bindings.txt" "%BUILD%\UrpBindingsGenerated.h" "%URP_LAYOUT_CS%" "%URP_SNAPSHOT%" "%ROOT%Shaders\MeshletUrpKeywords.hlsl" || goto :fail
echo DXC OK

python -I "%ROOT%Tools\embed_shaders.py" "%BUILD%\ShadersGenerated.h" ^
  g_ASMain="%BUILD%\as.cso" g_MSMain="%BUILD%\ms.cso" g_PSMain="%BUILD%\ps.cso" ^
  g_ASMeshlet="%BUILD%\as_meshlet.cso" g_MSMeshlet="%BUILD%\ms_meshlet.cso" g_PSMeshlet="%BUILD%\ps_meshlet.cso" ^
  g_PSMeshletAlphaTest="%BUILD%\ps_meshlet_alphatest.cso" g_CSCullInstances="%BUILD%\cs_cull_instances.cso" ^
  g_CSCullLodChunks="%BUILD%\cs_cull_lod_chunks.cso" g_CSLodChunkArgs="%BUILD%\cs_lod_chunk_args.cso" ^
  g_CSHiZDepth="%BUILD%\cs_hiz_depth.cso" g_CSHiZDepthMS="%BUILD%\cs_hiz_depth_ms.cso" g_CSHiZReduce="%BUILD%\cs_hiz_reduce.cso" ^
  g_MSMeshletMotion="%BUILD%\ms_meshlet_motion.cso" g_PSMeshletMotion="%BUILD%\ps_meshlet_motion.cso" ^
  g_PSMeshletMotionAlphaTest="%BUILD%\ps_meshlet_motion_alphatest.cso" ^
  g_MSMeshletShadow="%BUILD%\ms_meshlet_shadow.cso" g_PSMeshletShadowAlphaTest="%BUILD%\ps_meshlet_shadow_alphatest.cso" ^
  g_PSMeshletDepthNormals="%BUILD%\ps_meshlet_depthnormals.cso" g_PSMeshletDepthNormalsAlphaTest="%BUILD%\ps_meshlet_depthnormals_alphatest.cso" ^
  g_PSMeshletDepthNormalsLayers="%BUILD%\ps_meshlet_depthnormals_layers.cso" g_PSMeshletDepthNormalsLayersAlphaTest="%BUILD%\ps_meshlet_depthnormals_layers_alphatest.cso" ^
  g_PSMeshletUrpLit="%BUILD%\ps_urp_lit.cso" g_PSMeshletUrpLitAlphaTest="%BUILD%\ps_urp_lit_alphatest.cso" ^
  g_PSMeshletUrpLitSpec="%BUILD%\ps_urp_lit_spec.cso" g_PSMeshletUrpLitSpecAlphaTest="%BUILD%\ps_urp_lit_spec_alphatest.cso" || goto :fail

call %VCVARS% >nul 2>nul
where cl >nul 2>nul || goto :fail
cl /nologo /utf-8 /LD /O2 /EHsc /std:c++17 /W3 /MT /DNDEBUG /I %UNITY_API% /I "%BUILD%" "%ROOT%Source\UnityMeshShader.cpp" /Fo"%BUILD%\\" /Fe"%BUILD%\%DLL_NAME%.dll" /link d3d12.lib || goto :fail

if /I "%2"=="nodeploy" (
  echo BUILD OK ^(nodeploy^): %BUILD%\%DLL_NAME%.dll
  exit /b 0
)

copy /y "%BUILD%\%DLL_NAME%.dll" "%PLUGIN_DIR%\%DLL_NAME%.dll" >nul || goto :fail

> "%RUNTIME_DIR%\MeshShaderNativeName.cs" (
  echo // Generated by Source~/build.bat - do not edit.
  echo namespace HuskyLibs.Rendering.MeshShader
  echo {
  echo     internal static class MeshShaderNativeName
  echo     {
  echo         public const string Dll = "%DLL_NAME%";
  echo     }
  echo }
)

for %%F in ("%PLUGIN_DIR%\UnityMeshShader*.dll") do (
  if /I not "%%~nF"=="%DLL_NAME%" (
    del /q "%%F" >nul 2>nul
    if not exist "%%F" (
      del /q "%%F.meta" >nul 2>nul
      echo removed stale %%~nxF
    ) else (
      echo kept locked %%~nxF ^(restart the editor, then rebuild to remove it^)
    )
  )
)

echo BUILD OK: %PLUGIN_DIR%\%DLL_NAME%.dll
exit /b 0

:fail
echo BUILD FAILED
exit /b 1

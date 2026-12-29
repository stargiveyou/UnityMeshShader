@echo off
rem UnityMeshShader native plugin build (ASCII only - cmd parses this file in the OEM code page)
rem Location: the module's Source~ folder (Unity ignores folders ending with '~'). Every path is derived from this file's own
rem           location: module = parent folder, Unity project = first folder above it with ProjectSettings\ProjectVersion.txt
rem   1) DXC (Windows SDK, signed via dxil.dll): cube PoC + meshlet AS/MS/PS (+alpha test PS) + instance cull CS + motion vector MS/PS + shadow caster MS/PS -> SM 6.5 DXIL
rem      (color MS x4: 128 / 64 declared output vertices x with / without meshlet+instance ids; URP Lit / DepthNormals PS also without ids, 2026-12-03;
rem       step 2: lean opaque variants without the primitive attribute (HMS_LEAN) for color / motion / shadow, motion / shadow MS also 64 declared;
rem       2026-12-26: alpha clip without LOD cross-fade drops it too (HMS_NO_FADE / HMS_LEAN PS), materials without normal / detail /
rem       parallax map drop the tangent (HMS_NO_TANGENT))
rem      + URP Lit PS (Shaders\MeshletUrpLit.hlsl compiles the URP ShaderLibrary of the project: -HV 2018, URP resources auto-bound to space1,
rem        include paths via directory junctions Build\inc\Packages\... made by Tools\urp_includes.py)
rem      + URP G-buffer PS (2026-12-23, same file): values of URP LitGBufferPass, 16 variants like URP Lit
rem      + Tools\urp_bindings.py: DXC binding dumps -> Build\UrpBindingsGenerated.h, Runtime\MeshletUrpLayout.cs, Resources\MeshletUrpSnapshot.compute
rem      + custom shaders (2026-11-27): Shaders\MeshletShaders.hlsl lists Shaders\Custom\*.hlsl (surface functions selected by shader id);
rem        Tools\shader_ids.py turns that list into Runtime\MeshletShaderIds.cs. Custom shaders may include project HLSL
rem        (Shader Graph custom function files) by project path: #include "Assets/..." (-I project root, URP Lit PS only)
rem      + project shaders (2026-12-29): *.hlsl with a "// @meshlet-shader id=NN" line in the project's own folder (default Assets\MeshletShaders,
rem        made by the editor window "Create Meshlet Shader") are compiled in too. Build\project\MeshletProjectShaders.hlsl includes them, so
rem        nothing about them is written into the module. HMS_PROJECT_SHADERS=0 leaves them out (build_release.bat)
rem   2) embed DXIL into a C++ header
rem   3) MSVC -> ..\Plugins\x86_64\<DLL_NAME>.dll
rem   4) write ..\Runtime\MeshShaderNativeName.cs (DllImport name)
rem   5) delete older UnityMeshShader*.dll that are not locked by the editor (HMS_KEEP_DLLS=1 keeps them: the editor window)
rem
rem usage:  build.bat [DLL_NAME] [nodeploy]
rem   DLL_NAME  default UnityMeshShader (6000.7 project: UnityMeshShaderU67, Unity 7: UnityMeshShaderU7), also "default". The Unity editor keeps a loaded native DLL locked until it
rem             exits: with the editor closed use the default name, while it is open use a new name
rem             (build.bat UnityMeshShader_2) and rename back after restarting the editor.
rem   nodeploy  compile only (steps 1-3 into .\Build), do not touch Plugins or Runtime
setlocal EnableDelayedExpansion
set ROOT=%~dp0
set DLL_NAME=%1
set PLUGIN_DIR=%ROOT%..\Plugins\x86_64
set RUNTIME_DIR=%ROOT%..\Runtime
set BUILD=%ROOT%Build
rem HMS_BUILD_DIR overrides the intermediate/output folder (build_release.bat: Build\release, used with nodeploy)
if defined HMS_BUILD_DIR set BUILD=%HMS_BUILD_DIR%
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

rem tool paths from the project's editor version (Tools\build_env.py). Overrides: HMS_UNITY_DATA, HMS_DXC, HMS_VCVARS
set UNITY_VER=
set GEN=
for /f "usebackq tokens=1,* delims==" %%A in (`python -I "%ROOT%Tools\build_env.py" "%PROJECT_DIR%"`) do set "%%A=%%B"
if not defined UNITY_VER goto :fail
rem outputs of each Unity generation live side by side (GEN is empty, U67 or U7: see build_env.py), so one repository serves all of them
if /I "%DLL_NAME%"=="default" set DLL_NAME=
if "%DLL_NAME%"=="" set DLL_NAME=UnityMeshShader%GEN%
set DXC="%DXC%"
set VCVARS="%VCVARS%"
set UNITY_API="%UNITY_DATA%\PluginAPI"
echo Unity %UNITY_VER%: %UNITY_DATA%

if not exist "%BUILD%" mkdir "%BUILD%"
if not exist "%PLUGIN_DIR%" mkdir "%PLUGIN_DIR%"

rem custom shader lists (module + project) -> C# ids, plugin name table, project include file
rem (validates them: unique ids, <Name>.hlsl with <Name>_Alpha / _NormalTS / _Surface)
set SHADER_IDS_CS=%BUILD%\MeshletShaderIds.cs
if /I not "%2"=="nodeploy" set SHADER_IDS_CS=%RUNTIME_DIR%\MeshletShaderIds.cs
python -I "%ROOT%Tools\shader_ids.py" "%ROOT%Shaders\MeshletShaders.hlsl" "%SHADER_IDS_CS%" "%PROJECT_DIR%" "%BUILD%" || goto :fail
rem every compile finds Build\project\MeshletProjectShaders.hlsl
set DXC=%DXC% -I "%BUILD%\project"

set CUBES=%ROOT%Shaders\MeshShaderPoC.hlsl
set MESHLET=%ROOT%Shaders\MeshletRender.hlsl
%DXC% -nologo -T as_6_5 -E ASMain    -O3 -Qstrip_debug -Fo "%BUILD%\as.cso"         "%CUBES%"   || goto :fail
%DXC% -nologo -T ms_6_5 -E MSMain    -O3 -Qstrip_debug -Fo "%BUILD%\ms.cso"         "%CUBES%"   || goto :fail
%DXC% -nologo -T ps_6_5 -E PSMain    -O3 -Qstrip_debug -Fo "%BUILD%\ps.cso"         "%CUBES%"   || goto :fail
%DXC% -nologo -T as_6_5 -E ASMeshlet -O3 -Qstrip_debug -Fo "%BUILD%\as_meshlet.cso" "%MESHLET%" || goto :fail
%DXC% -nologo -T ms_6_5 -E MSMeshlet -O3 -Qstrip_debug -Fo "%BUILD%\ms_meshlet.cso" "%MESHLET%" || goto :fail
rem   + 64 output vertices (2026-12-03): draws whose meshlets all have <= 64 vertices (kDrawFlagSmallMeshlets)
%DXC% -nologo -T ms_6_5 -E MSMeshlet -D MAX_VERTS=64 -O3 -Qstrip_debug -Fo "%BUILD%\ms_meshlet64.cso" "%MESHLET%" || goto :fail
rem   + without meshlet / instance ids (HMS_NO_IDS, 2026-12-03): draws whose PS never reads them (kDrawFlagNoIds) - URP Lit / DepthNormals PS below
%DXC% -nologo -T ms_6_5 -E MSMeshlet -D HMS_NO_IDS=1 -O3 -Qstrip_debug -Fo "%BUILD%\ms_meshlet_noids.cso" "%MESHLET%" || goto :fail
%DXC% -nologo -T ms_6_5 -E MSMeshlet -D MAX_VERTS=64 -D HMS_NO_IDS=1 -O3 -Qstrip_debug -Fo "%BUILD%\ms_meshlet64_noids.cso" "%MESHLET%" || goto :fail
rem   + lean (HMS_LEAN, 2026-12-03 step 2): opaque PSOs without ids drop the primitive attribute too - opaque URP Lit / DepthNormals PS below
%DXC% -nologo -T ms_6_5 -E MSMeshlet -D HMS_LEAN=1 -O3 -Qstrip_debug -Fo "%BUILD%\ms_meshlet_lean.cso" "%MESHLET%" || goto :fail
%DXC% -nologo -T ms_6_5 -E MSMeshlet -D MAX_VERTS=64 -D HMS_LEAN=1 -O3 -Qstrip_debug -Fo "%BUILD%\ms_meshlet64_lean.cso" "%MESHLET%" || goto :fail
%DXC% -nologo -T ps_6_5 -E PSMeshlet -O3 -Qstrip_debug -Fo "%BUILD%\ps_meshlet.cso" "%MESHLET%" || goto :fail
%DXC% -nologo -T ps_6_5 -E PSMeshletAlphaTest -O3 -Qstrip_debug -Fo "%BUILD%\ps_meshlet_alphatest.cso" "%MESHLET%" || goto :fail
%DXC% -nologo -T cs_6_5 -E CSCullInstances -O3 -Qstrip_debug -Fo "%BUILD%\cs_cull_instances.cso" "%MESHLET%" || goto :fail
%DXC% -nologo -T cs_6_5 -E CSCullLodChunks -O3 -Qstrip_debug -Fo "%BUILD%\cs_cull_lod_chunks.cso" "%MESHLET%" || goto :fail
%DXC% -nologo -T cs_6_5 -E CSLodChunkArgs -O3 -Qstrip_debug -Fo "%BUILD%\cs_lod_chunk_args.cso" "%MESHLET%" || goto :fail
%DXC% -nologo -T cs_6_5 -E CSHiZListArgs -O3 -Qstrip_debug -Fo "%BUILD%\cs_hiz_list_args.cso" "%MESHLET%" || goto :fail
%DXC% -nologo -T cs_6_5 -E CSCullInstances -D HMS_CULL_SOURCE_SRV=1 -O3 -Qstrip_debug -Fo "%BUILD%\cs_cull_instances_source.cso" "%MESHLET%" || goto :fail
%DXC% -nologo -T cs_6_5 -E CSPrepareClear -O3 -Qstrip_debug -Fo "%BUILD%\cs_prepare_clear.cso" "%MESHLET%" || goto :fail
%DXC% -nologo -T cs_6_5 -E CSPrepareArgs -O3 -Qstrip_debug -Fo "%BUILD%\cs_prepare_args.cso" "%MESHLET%" || goto :fail
%DXC% -nologo -T ms_6_5 -E MSMeshletMotion -O3 -Qstrip_debug -Fo "%BUILD%\ms_meshlet_motion.cso" "%MESHLET%" || goto :fail
%DXC% -nologo -T ps_6_5 -E PSMeshletMotion -O3 -Qstrip_debug -Fo "%BUILD%\ps_meshlet_motion.cso" "%MESHLET%" || goto :fail
%DXC% -nologo -T ps_6_5 -E PSMeshletMotionAlphaTest -O3 -Qstrip_debug -Fo "%BUILD%\ps_meshlet_motion_alphatest.cso" "%MESHLET%" || goto :fail
%DXC% -nologo -T ms_6_5 -E MSMeshletShadow -O3 -Qstrip_debug -Fo "%BUILD%\ms_meshlet_shadow.cso" "%MESHLET%" || goto :fail
%DXC% -nologo -T ps_6_5 -E PSMeshletShadowAlphaTest -O3 -Qstrip_debug -Fo "%BUILD%\ps_meshlet_shadow_alphatest.cso" "%MESHLET%" || goto :fail
rem   motion / shadow (2026-12-03 step 2): 64 output vertices (kDrawFlagSmallMeshlets) x lean (opaque: motion without uv / primitive attribute, shadow position only)
%DXC% -nologo -T ms_6_5 -E MSMeshletMotion -D MAX_VERTS=64 -O3 -Qstrip_debug -Fo "%BUILD%\ms_meshlet_motion64.cso" "%MESHLET%" || goto :fail
%DXC% -nologo -T ms_6_5 -E MSMeshletMotion -D HMS_LEAN=1 -O3 -Qstrip_debug -Fo "%BUILD%\ms_meshlet_motion_lean.cso" "%MESHLET%" || goto :fail
%DXC% -nologo -T ms_6_5 -E MSMeshletMotion -D MAX_VERTS=64 -D HMS_LEAN=1 -O3 -Qstrip_debug -Fo "%BUILD%\ms_meshlet_motion64_lean.cso" "%MESHLET%" || goto :fail
%DXC% -nologo -T ps_6_5 -E PSMeshletMotion -D HMS_LEAN=1 -O3 -Qstrip_debug -Fo "%BUILD%\ps_meshlet_motion_lean.cso" "%MESHLET%" || goto :fail
%DXC% -nologo -T ms_6_5 -E MSMeshletShadow -D MAX_VERTS=64 -O3 -Qstrip_debug -Fo "%BUILD%\ms_meshlet_shadow64.cso" "%MESHLET%" || goto :fail
%DXC% -nologo -T ms_6_5 -E MSMeshletShadow -D HMS_LEAN=1 -O3 -Qstrip_debug -Fo "%BUILD%\ms_meshlet_shadow_lean.cso" "%MESHLET%" || goto :fail
%DXC% -nologo -T ms_6_5 -E MSMeshletShadow -D MAX_VERTS=64 -D HMS_LEAN=1 -O3 -Qstrip_debug -Fo "%BUILD%\ms_meshlet_shadow64_lean.cso" "%MESHLET%" || goto :fail
rem SSAO prepass (2026-11-27): world normal into URP _CameraNormalsTexture + depth
%DXC% -nologo -T ps_6_5 -E PSMeshletDepthNormals -O3 -Qstrip_debug -Fo "%BUILD%\ps_meshlet_depthnormals.cso" "%MESHLET%" || goto :fail
%DXC% -nologo -T ps_6_5 -E PSMeshletDepthNormalsAlphaTest -O3 -Qstrip_debug -Fo "%BUILD%\ps_meshlet_depthnormals_alphatest.cso" "%MESHLET%" || goto :fail
rem   + rendering layers (2026-12-02, decal layers): second target = URP rendering layers texture (uint)
%DXC% -nologo -T ps_6_5 -E PSMeshletDepthNormalsLayers -O3 -Qstrip_debug -Fo "%BUILD%\ps_meshlet_depthnormals_layers.cso" "%MESHLET%" || goto :fail
%DXC% -nologo -T ps_6_5 -E PSMeshletDepthNormalsLayersAlphaTest -O3 -Qstrip_debug -Fo "%BUILD%\ps_meshlet_depthnormals_layers_alphatest.cso" "%MESHLET%" || goto :fail
%DXC% -nologo -T ps_6_5 -E PSMeshletDepthNormals -D HMS_NO_IDS=1 -O3 -Qstrip_debug -Fo "%BUILD%\ps_meshlet_depthnormals_noids.cso" "%MESHLET%" || goto :fail
%DXC% -nologo -T ps_6_5 -E PSMeshletDepthNormalsAlphaTest -D HMS_NO_IDS=1 -O3 -Qstrip_debug -Fo "%BUILD%\ps_meshlet_depthnormals_alphatest_noids.cso" "%MESHLET%" || goto :fail
%DXC% -nologo -T ps_6_5 -E PSMeshletDepthNormalsLayers -D HMS_NO_IDS=1 -O3 -Qstrip_debug -Fo "%BUILD%\ps_meshlet_depthnormals_layers_noids.cso" "%MESHLET%" || goto :fail
%DXC% -nologo -T ps_6_5 -E PSMeshletDepthNormalsLayersAlphaTest -D HMS_NO_IDS=1 -O3 -Qstrip_debug -Fo "%BUILD%\ps_meshlet_depthnormals_layers_alphatest_noids.cso" "%MESHLET%" || goto :fail
%DXC% -nologo -T ps_6_5 -E PSMeshletDepthNormals -D HMS_LEAN=1 -O3 -Qstrip_debug -Fo "%BUILD%\ps_meshlet_depthnormals_lean.cso" "%MESHLET%" || goto :fail
%DXC% -nologo -T ps_6_5 -E PSMeshletDepthNormalsLayers -D HMS_LEAN=1 -O3 -Qstrip_debug -Fo "%BUILD%\ps_meshlet_depthnormals_layers_lean.cso" "%MESHLET%" || goto :fail
rem more unread outputs (2026-12-26, embedded by the third header below): alpha-clipped shadow / motion without LOD cross-fade keep uv but drop the primitive attribute
%DXC% -nologo -T ms_6_5 -E MSMeshletMotion -D HMS_NO_FADE=1 -O3 -Qstrip_debug -Fo "%BUILD%\ms_meshlet_motion_nofade.cso" "%MESHLET%" || goto :fail
%DXC% -nologo -T ms_6_5 -E MSMeshletMotion -D MAX_VERTS=64 -D HMS_NO_FADE=1 -O3 -Qstrip_debug -Fo "%BUILD%\ms_meshlet_motion64_nofade.cso" "%MESHLET%" || goto :fail
%DXC% -nologo -T ps_6_5 -E PSMeshletMotionAlphaTest -D HMS_NO_FADE=1 -O3 -Qstrip_debug -Fo "%BUILD%\ps_meshlet_motion_alphatest_nofade.cso" "%MESHLET%" || goto :fail
%DXC% -nologo -T ms_6_5 -E MSMeshletShadow -D HMS_NO_FADE=1 -O3 -Qstrip_debug -Fo "%BUILD%\ms_meshlet_shadow_nofade.cso" "%MESHLET%" || goto :fail
%DXC% -nologo -T ms_6_5 -E MSMeshletShadow -D MAX_VERTS=64 -D HMS_NO_FADE=1 -O3 -Qstrip_debug -Fo "%BUILD%\ms_meshlet_shadow64_nofade.cso" "%MESHLET%" || goto :fail
%DXC% -nologo -T ps_6_5 -E PSMeshletShadowAlphaTest -D HMS_NO_FADE=1 -O3 -Qstrip_debug -Fo "%BUILD%\ps_meshlet_shadow_alphatest_nofade.cso" "%MESHLET%" || goto :fail
rem   depth-normals: alpha clip without cross-fade reads the lean MS; without tangent (HMS_NO_TANGENT) MS and PS (color / G-buffer PS below)
%DXC% -nologo -T ps_6_5 -E PSMeshletDepthNormalsAlphaTest -D HMS_LEAN=1 -O3 -Qstrip_debug -Fo "%BUILD%\ps_meshlet_depthnormals_alphatest_lean.cso" "%MESHLET%" || goto :fail
%DXC% -nologo -T ps_6_5 -E PSMeshletDepthNormalsLayersAlphaTest -D HMS_LEAN=1 -O3 -Qstrip_debug -Fo "%BUILD%\ps_meshlet_depthnormals_layers_alphatest_lean.cso" "%MESHLET%" || goto :fail
%DXC% -nologo -T ms_6_5 -E MSMeshlet -D HMS_NO_TANGENT=1 -O3 -Qstrip_debug -Fo "%BUILD%\ms_meshlet_notangent.cso" "%MESHLET%" || goto :fail
%DXC% -nologo -T ms_6_5 -E MSMeshlet -D MAX_VERTS=64 -D HMS_NO_TANGENT=1 -O3 -Qstrip_debug -Fo "%BUILD%\ms_meshlet64_notangent.cso" "%MESHLET%" || goto :fail
%DXC% -nologo -T ps_6_5 -E PSMeshletDepthNormals -D HMS_NO_TANGENT=1 -O3 -Qstrip_debug -Fo "%BUILD%\ps_meshlet_depthnormals_notangent.cso" "%MESHLET%" || goto :fail
%DXC% -nologo -T ps_6_5 -E PSMeshletDepthNormalsAlphaTest -D HMS_NO_TANGENT=1 -O3 -Qstrip_debug -Fo "%BUILD%\ps_meshlet_depthnormals_alphatest_notangent.cso" "%MESHLET%" || goto :fail
%DXC% -nologo -T ps_6_5 -E PSMeshletDepthNormalsLayers -D HMS_NO_TANGENT=1 -O3 -Qstrip_debug -Fo "%BUILD%\ps_meshlet_depthnormals_layers_notangent.cso" "%MESHLET%" || goto :fail
%DXC% -nologo -T ps_6_5 -E PSMeshletDepthNormalsLayersAlphaTest -D HMS_NO_TANGENT=1 -O3 -Qstrip_debug -Fo "%BUILD%\ps_meshlet_depthnormals_layers_alphatest_notangent.cso" "%MESHLET%" || goto :fail
rem G-buffer targets + stencil diagnostic (2026-12-23): 7 render targets with known values (Tests\gbufferTargetsTest.cs)
%DXC% -nologo -T ps_6_5 -E PSMeshletGBufferTest -O3 -Qstrip_debug -Fo "%BUILD%\ps_meshlet_gbuffer_test.cso" "%MESHLET%" || goto :fail
rem color pass throughput diagnostics (2026-12-02, HMS_SetPerfDiag): Shaders\MeshletPerfDiag.hlsl + AS without mesh groups
set PERFDIAG=%ROOT%Shaders\MeshletPerfDiag.hlsl
%DXC% -nologo -T as_6_5 -E ASMeshlet -D HMS_DIAG_AS_NO_MESH=1 -O3 -Qstrip_debug -Fo "%BUILD%\as_meshlet_diag_nomesh.cso" "%MESHLET%" || goto :fail
%DXC% -nologo -T ms_6_5 -E MSDiagPosFull -O3 -Qstrip_debug -Fo "%BUILD%\ms_diag_posfull.cso" "%PERFDIAG%" || goto :fail
%DXC% -nologo -T ms_6_5 -E MSDiagPosMin -O3 -Qstrip_debug -Fo "%BUILD%\ms_diag_posmin.cso" "%PERFDIAG%" || goto :fail
%DXC% -nologo -T ms_6_5 -E MSDiagEmpty -O3 -Qstrip_debug -Fo "%BUILD%\ms_diag_empty.cso" "%PERFDIAG%" || goto :fail
%DXC% -nologo -T ms_6_5 -E MSDiagTriStats -O3 -Qstrip_debug -Fo "%BUILD%\ms_diag_tristats.cso" "%PERFDIAG%" || goto :fail
%DXC% -nologo -T ps_6_5 -E PSDiagConst -O3 -Qstrip_debug -Fo "%BUILD%\ps_diag_const.cso" "%PERFDIAG%" || goto :fail
%DXC% -nologo -T ps_6_5 -E PSDiagCheap -O3 -Qstrip_debug -Fo "%BUILD%\ps_diag_cheap.cso" "%PERFDIAG%" || goto :fail
rem   vertex output reduction comparison (2026-12-03): 1.0.1 output layout, new layout without ids
%DXC% -nologo -T ms_6_5 -E MSDiagLegacy -O3 -Qstrip_debug -Fo "%BUILD%\ms_diag_legacy.cso" "%PERFDIAG%" || goto :fail
%DXC% -nologo -T ps_6_5 -E PSDiagCheapLegacy -O3 -Qstrip_debug -Fo "%BUILD%\ps_diag_cheap_legacy.cso" "%PERFDIAG%" || goto :fail
%DXC% -nologo -T ps_6_5 -E PSDiagCheapNoIds -O3 -Qstrip_debug -Fo "%BUILD%\ps_diag_cheap_noids.cso" "%PERFDIAG%" || goto :fail
rem uncompressed vertices (HMS_FULL_VERTEX, 2026-12-23): every mesh shader that reads vertices again with the 48 byte layout -
rem   assets that cannot be packed and MeshletVertexPacking.enabled = false (same-session A/B). kDrawFlagPackedVertices selects
call :fullvertex ms_meshlet MSMeshlet "%MESHLET%" "" || goto :fail
call :fullvertex ms_meshlet64 MSMeshlet "%MESHLET%" "-D MAX_VERTS=64" || goto :fail
call :fullvertex ms_meshlet_noids MSMeshlet "%MESHLET%" "-D HMS_NO_IDS=1" || goto :fail
call :fullvertex ms_meshlet64_noids MSMeshlet "%MESHLET%" "-D MAX_VERTS=64 -D HMS_NO_IDS=1" || goto :fail
call :fullvertex ms_meshlet_lean MSMeshlet "%MESHLET%" "-D HMS_LEAN=1" || goto :fail
call :fullvertex ms_meshlet64_lean MSMeshlet "%MESHLET%" "-D MAX_VERTS=64 -D HMS_LEAN=1" || goto :fail
call :fullvertex ms_meshlet_motion MSMeshletMotion "%MESHLET%" "" || goto :fail
call :fullvertex ms_meshlet_motion64 MSMeshletMotion "%MESHLET%" "-D MAX_VERTS=64" || goto :fail
call :fullvertex ms_meshlet_motion_lean MSMeshletMotion "%MESHLET%" "-D HMS_LEAN=1" || goto :fail
call :fullvertex ms_meshlet_motion64_lean MSMeshletMotion "%MESHLET%" "-D MAX_VERTS=64 -D HMS_LEAN=1" || goto :fail
call :fullvertex ms_meshlet_shadow MSMeshletShadow "%MESHLET%" "" || goto :fail
call :fullvertex ms_meshlet_shadow64 MSMeshletShadow "%MESHLET%" "-D MAX_VERTS=64" || goto :fail
call :fullvertex ms_meshlet_shadow_lean MSMeshletShadow "%MESHLET%" "-D HMS_LEAN=1" || goto :fail
call :fullvertex ms_meshlet_shadow64_lean MSMeshletShadow "%MESHLET%" "-D MAX_VERTS=64 -D HMS_LEAN=1" || goto :fail
call :fullvertex ms_meshlet_notangent MSMeshlet "%MESHLET%" "-D HMS_NO_TANGENT=1" || goto :fail
call :fullvertex ms_meshlet64_notangent MSMeshlet "%MESHLET%" "-D MAX_VERTS=64 -D HMS_NO_TANGENT=1" || goto :fail
call :fullvertex ms_meshlet_motion_nofade MSMeshletMotion "%MESHLET%" "-D HMS_NO_FADE=1" || goto :fail
call :fullvertex ms_meshlet_motion64_nofade MSMeshletMotion "%MESHLET%" "-D MAX_VERTS=64 -D HMS_NO_FADE=1" || goto :fail
call :fullvertex ms_meshlet_shadow_nofade MSMeshletShadow "%MESHLET%" "-D HMS_NO_FADE=1" || goto :fail
call :fullvertex ms_meshlet_shadow64_nofade MSMeshletShadow "%MESHLET%" "-D MAX_VERTS=64 -D HMS_NO_FADE=1" || goto :fail
call :fullvertex ms_diag_posfull MSDiagPosFull "%PERFDIAG%" "" || goto :fail
call :fullvertex ms_diag_posmin MSDiagPosMin "%PERFDIAG%" "" || goto :fail
call :fullvertex ms_diag_tristats MSDiagTriStats "%PERFDIAG%" "" || goto :fail
call :fullvertex ms_diag_legacy MSDiagLegacy "%PERFDIAG%" "" || goto :fail
rem HiZ occlusion culling (2026-11-27): depth -> R32F mip pyramid (single-sample / MSAA depth, then 2x2 reduce)
set HIZ=%ROOT%Shaders\MeshletHiZ.hlsl
%DXC% -nologo -T cs_6_5 -E CSHiZDepth -O3 -Qstrip_debug -Fo "%BUILD%\cs_hiz_depth.cso" "%HIZ%" || goto :fail
%DXC% -nologo -T cs_6_5 -E CSHiZDepth -D HIZ_MSAA=1 -O3 -Qstrip_debug -Fo "%BUILD%\cs_hiz_depth_ms.cso" "%HIZ%" || goto :fail
%DXC% -nologo -T cs_6_5 -E CSHiZReduce -O3 -Qstrip_debug -Fo "%BUILD%\cs_hiz_reduce.cso" "%HIZ%" || goto :fail

rem URP Lit PS: URP ShaderLibrary include junctions, 4 variants (metallic / specular setup x opaque / alpha test)
python -I "%ROOT%Tools\urp_includes.py" "%BUILD%\inc" "%PROJECT_DIR%" "%UNITY_DATA%" || goto :fail
set URPLIT=%ROOT%Shaders\MeshletUrpLit.hlsl
set URPFLAGS=-nologo -HV 2018 -D UNITY_VERSION=%UNITY_VER% -auto-binding-space 1 -O3 -Qstrip_debug -I "%BUILD%\inc" -I "%PROJECT_DIR%"
%DXC% %URPFLAGS% -T ps_6_5 -E PSMeshletUrpLit -Fc "%BUILD%\urp_lit_bindings.txt" -Fo "%BUILD%\ps_urp_lit.cso" "%URPLIT%" || goto :fail
%DXC% %URPFLAGS% -T ps_6_5 -E PSMeshletUrpLitAlphaTest -Fo "%BUILD%\ps_urp_lit_alphatest.cso" "%URPLIT%" || goto :fail
%DXC% %URPFLAGS% -D _SPECULAR_SETUP=1 -T ps_6_5 -E PSMeshletUrpLit -Fo "%BUILD%\ps_urp_lit_spec.cso" "%URPLIT%" || goto :fail
%DXC% %URPFLAGS% -D _SPECULAR_SETUP=1 -T ps_6_5 -E PSMeshletUrpLitAlphaTest -Fo "%BUILD%\ps_urp_lit_spec_alphatest.cso" "%URPLIT%" || goto :fail
rem   + the same 4 without meshlet / instance ids (HMS_NO_IDS, 2026-12-03 - same bindings, only the input signature differs)
%DXC% %URPFLAGS% -D HMS_NO_IDS=1 -T ps_6_5 -E PSMeshletUrpLit -Fo "%BUILD%\ps_urp_lit_noids.cso" "%URPLIT%" || goto :fail
%DXC% %URPFLAGS% -D HMS_NO_IDS=1 -T ps_6_5 -E PSMeshletUrpLitAlphaTest -Fo "%BUILD%\ps_urp_lit_alphatest_noids.cso" "%URPLIT%" || goto :fail
%DXC% %URPFLAGS% -D HMS_NO_IDS=1 -D _SPECULAR_SETUP=1 -T ps_6_5 -E PSMeshletUrpLit -Fo "%BUILD%\ps_urp_lit_spec_noids.cso" "%URPLIT%" || goto :fail
%DXC% %URPFLAGS% -D HMS_NO_IDS=1 -D _SPECULAR_SETUP=1 -T ps_6_5 -E PSMeshletUrpLitAlphaTest -Fo "%BUILD%\ps_urp_lit_spec_alphatest_noids.cso" "%URPLIT%" || goto :fail
rem   + opaque lean (HMS_LEAN, 2026-12-03 step 2): no primitive attribute input
%DXC% %URPFLAGS% -D HMS_LEAN=1 -T ps_6_5 -E PSMeshletUrpLit -Fo "%BUILD%\ps_urp_lit_lean.cso" "%URPLIT%" || goto :fail
%DXC% %URPFLAGS% -D HMS_LEAN=1 -D _SPECULAR_SETUP=1 -T ps_6_5 -E PSMeshletUrpLit -Fo "%BUILD%\ps_urp_lit_spec_lean.cso" "%URPLIT%" || goto :fail
rem   + alpha clip without cross-fade lean, and all 4 without tangent (HMS_NO_TANGENT, 2026-12-26)
%DXC% %URPFLAGS% -D HMS_LEAN=1 -T ps_6_5 -E PSMeshletUrpLitAlphaTest -Fo "%BUILD%\ps_urp_lit_alphatest_lean.cso" "%URPLIT%" || goto :fail
%DXC% %URPFLAGS% -D HMS_LEAN=1 -D _SPECULAR_SETUP=1 -T ps_6_5 -E PSMeshletUrpLitAlphaTest -Fo "%BUILD%\ps_urp_lit_spec_alphatest_lean.cso" "%URPLIT%" || goto :fail
%DXC% %URPFLAGS% -D HMS_NO_TANGENT=1 -T ps_6_5 -E PSMeshletUrpLit -Fo "%BUILD%\ps_urp_lit_notangent.cso" "%URPLIT%" || goto :fail
%DXC% %URPFLAGS% -D HMS_NO_TANGENT=1 -T ps_6_5 -E PSMeshletUrpLitAlphaTest -Fo "%BUILD%\ps_urp_lit_alphatest_notangent.cso" "%URPLIT%" || goto :fail
%DXC% %URPFLAGS% -D HMS_NO_TANGENT=1 -D _SPECULAR_SETUP=1 -T ps_6_5 -E PSMeshletUrpLit -Fo "%BUILD%\ps_urp_lit_spec_notangent.cso" "%URPLIT%" || goto :fail
%DXC% %URPFLAGS% -D HMS_NO_TANGENT=1 -D _SPECULAR_SETUP=1 -T ps_6_5 -E PSMeshletUrpLitAlphaTest -Fo "%BUILD%\ps_urp_lit_spec_alphatest_notangent.cso" "%URPLIT%" || goto :fail
rem URP G-buffer PS (2026-12-23): the same 16 variants. They read fewer URP resources than the color PS, so DXC numbers space1 differently -
rem   urp_bindings.py maps their registers to the color PS list (and stops the build when a variant does not fit)
%DXC% %URPFLAGS% -T ps_6_5 -E PSMeshletUrpGBuffer -Fc "%BUILD%\urp_gbuffer.txt" -Fo "%BUILD%\ps_urp_gbuffer.cso" "%URPLIT%" || goto :fail
%DXC% %URPFLAGS% -T ps_6_5 -E PSMeshletUrpGBufferAlphaTest -Fc "%BUILD%\urp_gbuffer_alphatest.txt" -Fo "%BUILD%\ps_urp_gbuffer_alphatest.cso" "%URPLIT%" || goto :fail
%DXC% %URPFLAGS% -D _SPECULAR_SETUP=1 -T ps_6_5 -E PSMeshletUrpGBuffer -Fc "%BUILD%\urp_gbuffer_spec.txt" -Fo "%BUILD%\ps_urp_gbuffer_spec.cso" "%URPLIT%" || goto :fail
%DXC% %URPFLAGS% -D _SPECULAR_SETUP=1 -T ps_6_5 -E PSMeshletUrpGBufferAlphaTest -Fc "%BUILD%\urp_gbuffer_spec_alphatest.txt" -Fo "%BUILD%\ps_urp_gbuffer_spec_alphatest.cso" "%URPLIT%" || goto :fail
%DXC% %URPFLAGS% -D HMS_NO_IDS=1 -T ps_6_5 -E PSMeshletUrpGBuffer -Fc "%BUILD%\urp_gbuffer_noids.txt" -Fo "%BUILD%\ps_urp_gbuffer_noids.cso" "%URPLIT%" || goto :fail
%DXC% %URPFLAGS% -D HMS_NO_IDS=1 -T ps_6_5 -E PSMeshletUrpGBufferAlphaTest -Fc "%BUILD%\urp_gbuffer_alphatest_noids.txt" -Fo "%BUILD%\ps_urp_gbuffer_alphatest_noids.cso" "%URPLIT%" || goto :fail
%DXC% %URPFLAGS% -D HMS_NO_IDS=1 -D _SPECULAR_SETUP=1 -T ps_6_5 -E PSMeshletUrpGBuffer -Fc "%BUILD%\urp_gbuffer_spec_noids.txt" -Fo "%BUILD%\ps_urp_gbuffer_spec_noids.cso" "%URPLIT%" || goto :fail
%DXC% %URPFLAGS% -D HMS_NO_IDS=1 -D _SPECULAR_SETUP=1 -T ps_6_5 -E PSMeshletUrpGBufferAlphaTest -Fc "%BUILD%\urp_gbuffer_spec_alphatest_noids.txt" -Fo "%BUILD%\ps_urp_gbuffer_spec_alphatest_noids.cso" "%URPLIT%" || goto :fail
%DXC% %URPFLAGS% -D HMS_LEAN=1 -T ps_6_5 -E PSMeshletUrpGBuffer -Fc "%BUILD%\urp_gbuffer_lean.txt" -Fo "%BUILD%\ps_urp_gbuffer_lean.cso" "%URPLIT%" || goto :fail
%DXC% %URPFLAGS% -D HMS_LEAN=1 -D _SPECULAR_SETUP=1 -T ps_6_5 -E PSMeshletUrpGBuffer -Fc "%BUILD%\urp_gbuffer_spec_lean.txt" -Fo "%BUILD%\ps_urp_gbuffer_spec_lean.cso" "%URPLIT%" || goto :fail
%DXC% %URPFLAGS% -D HMS_LEAN=1 -T ps_6_5 -E PSMeshletUrpGBufferAlphaTest -Fc "%BUILD%\urp_gbuffer_alphatest_lean.txt" -Fo "%BUILD%\ps_urp_gbuffer_alphatest_lean.cso" "%URPLIT%" || goto :fail
%DXC% %URPFLAGS% -D HMS_LEAN=1 -D _SPECULAR_SETUP=1 -T ps_6_5 -E PSMeshletUrpGBufferAlphaTest -Fc "%BUILD%\urp_gbuffer_spec_alphatest_lean.txt" -Fo "%BUILD%\ps_urp_gbuffer_spec_alphatest_lean.cso" "%URPLIT%" || goto :fail
%DXC% %URPFLAGS% -D HMS_NO_TANGENT=1 -T ps_6_5 -E PSMeshletUrpGBuffer -Fc "%BUILD%\urp_gbuffer_notangent.txt" -Fo "%BUILD%\ps_urp_gbuffer_notangent.cso" "%URPLIT%" || goto :fail
%DXC% %URPFLAGS% -D HMS_NO_TANGENT=1 -T ps_6_5 -E PSMeshletUrpGBufferAlphaTest -Fc "%BUILD%\urp_gbuffer_alphatest_notangent.txt" -Fo "%BUILD%\ps_urp_gbuffer_alphatest_notangent.cso" "%URPLIT%" || goto :fail
%DXC% %URPFLAGS% -D HMS_NO_TANGENT=1 -D _SPECULAR_SETUP=1 -T ps_6_5 -E PSMeshletUrpGBuffer -Fc "%BUILD%\urp_gbuffer_spec_notangent.txt" -Fo "%BUILD%\ps_urp_gbuffer_spec_notangent.cso" "%URPLIT%" || goto :fail
%DXC% %URPFLAGS% -D HMS_NO_TANGENT=1 -D _SPECULAR_SETUP=1 -T ps_6_5 -E PSMeshletUrpGBufferAlphaTest -Fc "%BUILD%\urp_gbuffer_spec_alphatest_notangent.txt" -Fo "%BUILD%\ps_urp_gbuffer_spec_alphatest_notangent.cso" "%URPLIT%" || goto :fail
set URP_LAYOUT_CS=%BUILD%\MeshletUrpLayout%GEN%.cs
set URP_SNAPSHOT=%BUILD%\MeshletUrpSnapshot%GEN%.compute
if /I not "%2"=="nodeploy" set URP_LAYOUT_CS=%RUNTIME_DIR%\MeshletUrpLayout%GEN%.cs
if /I not "%2"=="nodeploy" set URP_SNAPSHOT=%ROOT%..\Resources\MeshletUrpSnapshot%GEN%.compute
if /I not "%2"=="nodeploy" if not exist "%ROOT%..\Resources" mkdir "%ROOT%..\Resources"
python -I "%ROOT%Tools\urp_bindings.py" "%BUILD%\urp_lit_bindings.txt" "%BUILD%\UrpBindingsGenerated.h" "%URP_LAYOUT_CS%" "%URP_SNAPSHOT%" "%ROOT%Shaders\MeshletUrpKeywords.hlsl" %UNITY_VER% ^
  "%BUILD%\urp_gbuffer.txt" "%BUILD%\urp_gbuffer_alphatest.txt" "%BUILD%\urp_gbuffer_spec.txt" "%BUILD%\urp_gbuffer_spec_alphatest.txt" ^
  "%BUILD%\urp_gbuffer_noids.txt" "%BUILD%\urp_gbuffer_alphatest_noids.txt" "%BUILD%\urp_gbuffer_spec_noids.txt" "%BUILD%\urp_gbuffer_spec_alphatest_noids.txt" ^
  "%BUILD%\urp_gbuffer_lean.txt" "%BUILD%\urp_gbuffer_spec_lean.txt" "%BUILD%\urp_gbuffer_alphatest_lean.txt" "%BUILD%\urp_gbuffer_spec_alphatest_lean.txt" ^
  "%BUILD%\urp_gbuffer_notangent.txt" "%BUILD%\urp_gbuffer_alphatest_notangent.txt" ^
  "%BUILD%\urp_gbuffer_spec_notangent.txt" "%BUILD%\urp_gbuffer_spec_alphatest_notangent.txt" || goto :fail
echo DXC OK

rem .cso names relative to the build folder: with absolute paths this command passes the cmd 8191 character line limit (2026-12-03)
pushd "%BUILD%"
python -I "%ROOT%Tools\embed_shaders.py" "%BUILD%\ShadersGenerated.h" ^
  g_ASMain="as.cso" g_MSMain="ms.cso" g_PSMain="ps.cso" ^
  g_ASMeshlet="as_meshlet.cso" g_MSMeshlet="ms_meshlet.cso" g_MSMeshlet64="ms_meshlet64.cso" g_PSMeshlet="ps_meshlet.cso" ^
  g_MSMeshletNoIds="ms_meshlet_noids.cso" g_MSMeshlet64NoIds="ms_meshlet64_noids.cso" ^
  g_PSMeshletDepthNormalsNoIds="ps_meshlet_depthnormals_noids.cso" g_PSMeshletDepthNormalsAlphaTestNoIds="ps_meshlet_depthnormals_alphatest_noids.cso" ^
  g_PSMeshletDepthNormalsLayersNoIds="ps_meshlet_depthnormals_layers_noids.cso" g_PSMeshletDepthNormalsLayersAlphaTestNoIds="ps_meshlet_depthnormals_layers_alphatest_noids.cso" ^
  g_PSMeshletUrpLitNoIds="ps_urp_lit_noids.cso" g_PSMeshletUrpLitAlphaTestNoIds="ps_urp_lit_alphatest_noids.cso" ^
  g_PSMeshletUrpLitSpecNoIds="ps_urp_lit_spec_noids.cso" g_PSMeshletUrpLitSpecAlphaTestNoIds="ps_urp_lit_spec_alphatest_noids.cso" ^
  g_MSMeshletLean="ms_meshlet_lean.cso" g_MSMeshlet64Lean="ms_meshlet64_lean.cso" ^
  g_PSMeshletUrpLitLean="ps_urp_lit_lean.cso" g_PSMeshletUrpLitSpecLean="ps_urp_lit_spec_lean.cso" ^
  g_PSMeshletDepthNormalsLean="ps_meshlet_depthnormals_lean.cso" g_PSMeshletDepthNormalsLayersLean="ps_meshlet_depthnormals_layers_lean.cso" ^
  g_MSMeshletMotion64="ms_meshlet_motion64.cso" g_MSMeshletMotionLean="ms_meshlet_motion_lean.cso" ^
  g_MSMeshletMotion64Lean="ms_meshlet_motion64_lean.cso" g_PSMeshletMotionLean="ps_meshlet_motion_lean.cso" ^
  g_MSMeshletShadow64="ms_meshlet_shadow64.cso" g_MSMeshletShadowLean="ms_meshlet_shadow_lean.cso" ^
  g_MSMeshletShadow64Lean="ms_meshlet_shadow64_lean.cso" ^
  g_PSMeshletAlphaTest="ps_meshlet_alphatest.cso" g_CSCullInstances="cs_cull_instances.cso" ^
  g_CSCullLodChunks="cs_cull_lod_chunks.cso" g_CSLodChunkArgs="cs_lod_chunk_args.cso" g_CSHiZListArgs="cs_hiz_list_args.cso" ^
  g_CSHiZDepth="cs_hiz_depth.cso" g_CSHiZDepthMS="cs_hiz_depth_ms.cso" g_CSHiZReduce="cs_hiz_reduce.cso" ^
  g_MSMeshletMotion="ms_meshlet_motion.cso" g_PSMeshletMotion="ps_meshlet_motion.cso" ^
  g_PSMeshletMotionAlphaTest="ps_meshlet_motion_alphatest.cso" ^
  g_MSMeshletShadow="ms_meshlet_shadow.cso" g_PSMeshletShadowAlphaTest="ps_meshlet_shadow_alphatest.cso" ^
  g_PSMeshletDepthNormals="ps_meshlet_depthnormals.cso" g_PSMeshletDepthNormalsAlphaTest="ps_meshlet_depthnormals_alphatest.cso" ^
  g_PSMeshletDepthNormalsLayers="ps_meshlet_depthnormals_layers.cso" g_PSMeshletDepthNormalsLayersAlphaTest="ps_meshlet_depthnormals_layers_alphatest.cso" ^
  g_PSMeshletUrpLit="ps_urp_lit.cso" g_PSMeshletUrpLitAlphaTest="ps_urp_lit_alphatest.cso" ^
  g_PSMeshletUrpLitSpec="ps_urp_lit_spec.cso" g_PSMeshletUrpLitSpecAlphaTest="ps_urp_lit_spec_alphatest.cso" ^
  g_ASMeshletDiagNoMesh="as_meshlet_diag_nomesh.cso" g_MSDiagPosFull="ms_diag_posfull.cso" g_MSDiagPosMin="ms_diag_posmin.cso" ^
  g_MSDiagEmpty="ms_diag_empty.cso" g_MSDiagTriStats="ms_diag_tristats.cso" ^
  g_PSDiagConst="ps_diag_const.cso" g_PSDiagCheap="ps_diag_cheap.cso" ^
  g_MSDiagLegacy="ms_diag_legacy.cso" g_PSDiagCheapLegacy="ps_diag_cheap_legacy.cso" ^
  g_PSDiagCheapNoIds="ps_diag_cheap_noids.cso" g_PSMeshletGBufferTest="ps_meshlet_gbuffer_test.cso" ^
  g_PSMeshletUrpGBuffer="ps_urp_gbuffer.cso" g_PSMeshletUrpGBufferAlphaTest="ps_urp_gbuffer_alphatest.cso" ^
  g_PSMeshletUrpGBufferSpec="ps_urp_gbuffer_spec.cso" g_PSMeshletUrpGBufferSpecAlphaTest="ps_urp_gbuffer_spec_alphatest.cso" ^
  g_PSMeshletUrpGBufferNoIds="ps_urp_gbuffer_noids.cso" g_PSMeshletUrpGBufferAlphaTestNoIds="ps_urp_gbuffer_alphatest_noids.cso" ^
  g_PSMeshletUrpGBufferSpecNoIds="ps_urp_gbuffer_spec_noids.cso" g_PSMeshletUrpGBufferSpecAlphaTestNoIds="ps_urp_gbuffer_spec_alphatest_noids.cso" ^
  g_PSMeshletUrpGBufferLean="ps_urp_gbuffer_lean.cso" g_PSMeshletUrpGBufferSpecLean="ps_urp_gbuffer_spec_lean.cso" || goto :fail
rem second header: one embed_shaders.py command for everything would pass the cmd 8191 character line limit
python -I "%ROOT%Tools\embed_shaders.py" "%BUILD%\ShadersFullVertexGenerated.h" ^
  g_MSMeshletFull="ms_meshlet_full.cso" g_MSMeshlet64Full="ms_meshlet64_full.cso" g_MSMeshletNoIdsFull="ms_meshlet_noids_full.cso" ^
  g_MSMeshlet64NoIdsFull="ms_meshlet64_noids_full.cso" g_MSMeshletLeanFull="ms_meshlet_lean_full.cso" g_MSMeshlet64LeanFull="ms_meshlet64_lean_full.cso" ^
  g_MSMeshletMotionFull="ms_meshlet_motion_full.cso" g_MSMeshletMotion64Full="ms_meshlet_motion64_full.cso" g_MSMeshletMotionLeanFull="ms_meshlet_motion_lean_full.cso" ^
  g_MSMeshletMotion64LeanFull="ms_meshlet_motion64_lean_full.cso" g_MSMeshletShadowFull="ms_meshlet_shadow_full.cso" g_MSMeshletShadow64Full="ms_meshlet_shadow64_full.cso" ^
  g_MSMeshletShadowLeanFull="ms_meshlet_shadow_lean_full.cso" g_MSMeshletShadow64LeanFull="ms_meshlet_shadow64_lean_full.cso" g_MSDiagPosFullFull="ms_diag_posfull_full.cso" ^
  g_MSDiagPosMinFull="ms_diag_posmin_full.cso" g_MSDiagTriStatsFull="ms_diag_tristats_full.cso" g_MSDiagLegacyFull="ms_diag_legacy_full.cso" ^
  g_CSCullInstancesSource="cs_cull_instances_source.cso" g_CSPrepareClear="cs_prepare_clear.cso" g_CSPrepareArgs="cs_prepare_args.cso" || goto :fail
rem third header (2026-12-26): more unread outputs (HMS_NO_FADE / HMS_LEAN alpha clip / HMS_NO_TANGENT)
python -I "%ROOT%Tools\embed_shaders.py" "%BUILD%\ShadersReducedOutputGenerated.h" ^
  g_MSMeshletNoTangent="ms_meshlet_notangent.cso" g_MSMeshlet64NoTangent="ms_meshlet64_notangent.cso" ^
  g_MSMeshletNoTangentFull="ms_meshlet_notangent_full.cso" g_MSMeshlet64NoTangentFull="ms_meshlet64_notangent_full.cso" ^
  g_MSMeshletMotionNoFade="ms_meshlet_motion_nofade.cso" g_MSMeshletMotion64NoFade="ms_meshlet_motion64_nofade.cso" ^
  g_MSMeshletMotionNoFadeFull="ms_meshlet_motion_nofade_full.cso" g_MSMeshletMotion64NoFadeFull="ms_meshlet_motion64_nofade_full.cso" ^
  g_MSMeshletShadowNoFade="ms_meshlet_shadow_nofade.cso" g_MSMeshletShadow64NoFade="ms_meshlet_shadow64_nofade.cso" ^
  g_MSMeshletShadowNoFadeFull="ms_meshlet_shadow_nofade_full.cso" g_MSMeshletShadow64NoFadeFull="ms_meshlet_shadow64_nofade_full.cso" ^
  g_PSMeshletMotionAlphaTestNoFade="ps_meshlet_motion_alphatest_nofade.cso" g_PSMeshletShadowAlphaTestNoFade="ps_meshlet_shadow_alphatest_nofade.cso" ^
  g_PSMeshletDepthNormalsAlphaTestLean="ps_meshlet_depthnormals_alphatest_lean.cso" g_PSMeshletDepthNormalsLayersAlphaTestLean="ps_meshlet_depthnormals_layers_alphatest_lean.cso" ^
  g_PSMeshletDepthNormalsNoTangent="ps_meshlet_depthnormals_notangent.cso" g_PSMeshletDepthNormalsAlphaTestNoTangent="ps_meshlet_depthnormals_alphatest_notangent.cso" ^
  g_PSMeshletDepthNormalsLayersNoTangent="ps_meshlet_depthnormals_layers_notangent.cso" g_PSMeshletDepthNormalsLayersAlphaTestNoTangent="ps_meshlet_depthnormals_layers_alphatest_notangent.cso" ^
  g_PSMeshletUrpLitAlphaTestLean="ps_urp_lit_alphatest_lean.cso" g_PSMeshletUrpLitNoTangent="ps_urp_lit_notangent.cso" ^
  g_PSMeshletUrpLitAlphaTestNoTangent="ps_urp_lit_alphatest_notangent.cso" g_PSMeshletUrpLitSpecAlphaTestLean="ps_urp_lit_spec_alphatest_lean.cso" ^
  g_PSMeshletUrpLitSpecNoTangent="ps_urp_lit_spec_notangent.cso" g_PSMeshletUrpLitSpecAlphaTestNoTangent="ps_urp_lit_spec_alphatest_notangent.cso" ^
  g_PSMeshletUrpGBufferAlphaTestLean="ps_urp_gbuffer_alphatest_lean.cso" g_PSMeshletUrpGBufferNoTangent="ps_urp_gbuffer_notangent.cso" ^
  g_PSMeshletUrpGBufferAlphaTestNoTangent="ps_urp_gbuffer_alphatest_notangent.cso" g_PSMeshletUrpGBufferSpecAlphaTestLean="ps_urp_gbuffer_spec_alphatest_lean.cso" ^
  g_PSMeshletUrpGBufferSpecNoTangent="ps_urp_gbuffer_spec_notangent.cso" g_PSMeshletUrpGBufferSpecAlphaTestNoTangent="ps_urp_gbuffer_spec_alphatest_notangent.cso" || goto :fail
popd

call %VCVARS% >nul 2>nul
where cl >nul 2>nul || goto :fail
cl /nologo /utf-8 /LD /O2 /EHsc /std:c++17 /W3 /MT /DNDEBUG /I %UNITY_API% /I "%BUILD%" "%ROOT%Source\UnityMeshShader.cpp" /Fo"%BUILD%\\" /Fe"%BUILD%\%DLL_NAME%.dll" /link d3d12.lib || goto :fail

if /I "%2"=="nodeploy" (
  echo BUILD OK ^(nodeploy^): %BUILD%\%DLL_NAME%.dll
  exit /b 0
)

rem .meta with the plugin settings (Editor + Win64) first: Unity 6000.7 / 7 import a new DLL without calling OnPreprocessAsset
python -I "%ROOT%Tools\make_package.py" --dll-meta "%PLUGIN_DIR%\%DLL_NAME%.dll.meta" || goto :fail
copy /y "%BUILD%\%DLL_NAME%.dll" "%PLUGIN_DIR%\%DLL_NAME%.dll" >nul || goto :fail

> "%RUNTIME_DIR%\MeshShaderNativeName%GEN%.cs" (
  echo // Generated by Source~/build.bat - do not edit.
  if "%GEN%"=="" echo #if UNITY_6000_7_OR_NEWER
  if "%GEN%"=="" echo #else
  if not "%GEN%"=="" echo #if UNITY_7000_0_OR_NEWER
  if "%GEN%"=="U67" echo #elif UNITY_6000_7_OR_NEWER
  echo namespace HuskyLibs.Rendering.MeshShader
  echo {
  echo     internal static class MeshShaderNativeName
  echo     {
  echo         public const string Dll = "%DLL_NAME%";
  echo     }
  echo }
  echo #endif
)

if not defined HMS_KEEP_DLLS for %%F in ("%PLUGIN_DIR%\UnityMeshShader%GEN%.dll" "%PLUGIN_DIR%\UnityMeshShader%GEN%_*.dll") do (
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

rem :fullvertex <cso base name> <entry> <hlsl> <extra defines> - ms_6_5 with the 48 byte vertex layout -> <name>_full.cso
:fullvertex
%DXC% -nologo -T ms_6_5 -E %2 %~4 -D HMS_FULL_VERTEX=1 -O3 -Qstrip_debug -Fo "%BUILD%\%1_full.cso" %3
exit /b %ERRORLEVEL%

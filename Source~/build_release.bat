@echo off
rem Release build of the UnityMeshShader plugin for the distributable package (ASCII only).
rem - URP Lit PS compiled against the editor built-in universal-config (URP default MAX_VISIBLE_LIGHT_COUNT_DESKTOP = 256),
rem   not this project's embedded config (32). Measured 2026-11-30: same image and no extra cost vs 32.
rem - nodeploy: output goes to Build\release only (Plugins / Runtime / Resources of the module are not touched,
rem   so the editor does not need to be closed). Generated C# / compute for that DLL are written next to it:
rem   Build\release\UnityMeshShader.dll, MeshletUrpLayout.cs, MeshletUrpSnapshot.compute, MeshletShaderIds.cs
rem - from a Unity 7 project the outputs are named UnityMeshShaderU7.dll, MeshletUrpLayoutU7.cs, MeshletUrpSnapshotU7.compute (6000.7: U67);
rem   put all sets in one release folder to package them together
rem - then: python -I Tools\make_package.py --release-build Build\release
rem - project shaders (Assets\MeshletShaders) are left out: the release DLL holds the module's shaders only
rem usage: build_release.bat
setlocal
set HMS_URP_CONFIG=builtin
set HMS_PROJECT_SHADERS=0
set HMS_BUILD_DIR=%~dp0Build\release
call "%~dp0build.bat" default nodeploy
exit /b %ERRORLEVEL%

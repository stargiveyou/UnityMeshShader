@echo off
rem HuskyMeshopt.dll build (editor-only helper for the meshlet LOD builder; ASCII only)
rem   meshoptimizer v1.3 (..\ThirdParty\meshoptimizer, MIT) + clusterlod.h + HuskyMeshopt.cpp (C API HMO_*)
rem   output: ..\..\Editor\Native~\HuskyMeshopt.dll  ('~' folder: Unity does not import it; Editor\MeshletLodNative.cs
rem           loads it with LoadLibrary and frees it after each build, so rebuilding while the editor is open is fine)
rem usage: build_meshopt.bat
setlocal
set ROOT=%~dp0
set MESHOPT=%ROOT%..\ThirdParty\meshoptimizer\src
set BUILD=%ROOT%..\Build\meshopt
set OUT_DIR=%ROOT%..\..\Editor\Native~
set VCVARS="C:\Program Files\Microsoft Visual Studio\2022\Community\VC\Auxiliary\Build\vcvars64.bat"

if not exist "%BUILD%" mkdir "%BUILD%"
if not exist "%OUT_DIR%" mkdir "%OUT_DIR%"

call %VCVARS% >nul 2>nul
where cl >nul 2>nul || goto :fail
cl /nologo /utf-8 /LD /O2 /EHsc /std:c++17 /W3 /MT /DNDEBUG "%ROOT%HuskyMeshopt.cpp" "%MESHOPT%\*.cpp" /Fo"%BUILD%\\" /Fe"%BUILD%\HuskyMeshopt.dll" || goto :fail
copy /Y "%BUILD%\HuskyMeshopt.dll" "%OUT_DIR%\HuskyMeshopt.dll" >nul || goto :fail
echo BUILD OK: %OUT_DIR%\HuskyMeshopt.dll
exit /b 0

:fail
echo BUILD FAILED
exit /b 1

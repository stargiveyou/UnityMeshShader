@echo off
rem TessPoC build (ASCII only): DXC -> %TEMP%\hms-tess\build\*.cso, MSVC -> tess_poc.exe (same folder)
setlocal
set ROOT=%~dp0
set OUT=%TEMP%\hms-tess\build
set DXC="C:\Program Files (x86)\Windows Kits\10\bin\10.0.26100.0\x64\dxc.exe"
set VCVARS="C:\Program Files\Microsoft Visual Studio\2022\Community\VC\Auxiliary\Build\vcvars64.bat"
set MESHOPT=%ROOT%..\..\ThirdParty\meshoptimizer\src
if not exist "%OUT%" mkdir "%OUT%"
for %%E in (as_6_5:ASTess ms_6_5:MSTess as_6_5:ASTess2 ms_6_5:MSTess2 ms_6_5:MSTess3 vs_6_5:VSTess hs_6_5:HSTess ds_6_5:DSTess as_6_5:ASStatic ms_6_5:MSStatic ps_6_5:PSMain) do (
  for /f "tokens=1,2 delims=:" %%A in ("%%E") do (
    %DXC% -nologo -T %%A -E %%B -O3 -Qstrip_debug -Fo "%OUT%\%%B.cso" "%ROOT%tess_poc.hlsl" || goto :fail
  )
)
%DXC% -nologo -T as_6_5 -E ASTess2 -D TESS_V3=1 -O3 -Qstrip_debug -Fo "%OUT%\ASTess3.cso" "%ROOT%tess_poc.hlsl" || goto :fail
call %VCVARS% >nul 2>nul
cl /nologo /utf-8 /O2 /EHsc /std:c++17 /W3 /MT /DNDEBUG /D_CRT_SECURE_NO_WARNINGS /I "%MESHOPT%" "%ROOT%tess_poc.cpp" "%MESHOPT%\clusterizer.cpp" "%MESHOPT%\allocator.cpp" /Fo"%OUT%\\" /Fe"%OUT%\tess_poc.exe" /link d3d12.lib dxgi.lib || goto :fail
echo BUILD OK
exit /b 0
:fail
echo BUILD FAILED
exit /b 1

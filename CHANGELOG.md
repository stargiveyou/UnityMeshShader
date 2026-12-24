# Changelog

`com.huskylibs.rendering.meshshader` (HuskyLibs Mesh Shader) 패키지의 버전별 작업 기록.
형식은 [Keep a Changelog](https://keepachangelog.com/ko/1.1.0/) 를 따르고, 항목은 추가 / 변경 / 수정 / 검증 (그 버전에서 확인한 것) / 알려진 문제.

<!--
관리 메모 (패키지 뷰에는 보이지 않음):
- 이 파일이 원본이다. Source~/Tools/make_package.py 가 패키지 루트에 그대로 넣고, 맨 위 "## [X.Y.Z]" 항목의 버전을 패키지 버전으로 쓴다
  (--version 을 주면 맨 위 항목과 같아야 한다).
- 새 버전 = 맨 위에 항목 추가 → Source~/build_release.bat → python -I Source~/Tools/make_package.py --release-build Source~/Build/release --force [--zip]
-->

## [1.2.0] - 작업 중

정점 데이터 압축: GPU 에 올리는 에셋 버퍼 크기 약 절반. GPU 시간은 거의 그대로다 (Unity 7000.0.0b2 / 6000.7.1f1, RTX 4080: 이전의 0.96 ~ 1.01 배). 6000.7 용 (`U67`, 6000.7.1f1) 과 Unity 7 용 (`U7`, 7000.0.0b2) DLL 을 새로 빌드해 넣었다.

### 변경
- **정점 / 정점 번호 압축** (`Runtime/MeshletVertexPacking.cs`): 에셋 데이터는 그대로 두고 GPU 에 올릴 때 압축한다 (Rebuild 필요 없음, 디스크 / CPU 메모리는 그대로).
  - 정점 48 → 20 bytes: 위치 21 비트 × 3 + 탄젠트 부호, 노멀 팔면체 14 비트 × 2, 탄젠트 팔면체 12 비트 × 2, UV 22 비트 × 2.
  - meshlet 정점 번호 4 → 2 bytes (meshlet 안의 번호 차이가 65,535 를 넘으면 그 meshlet 만 4 bytes). meshlet 헤더 (16 bytes) 와 삼각형 (4 bytes) 크기는 그대로.
  - 정밀도 한계: 위치 오차 ≤ 간격 / 2 (간격 ≤ 가장 긴 축 / 2^20), 노멀 약 0.015°, 탄젠트 약 0.06°. UV 범위는 서브메시마다 따로 잡는다.
    간격이 2 의 거듭제곱이라 푼 위치가 정확히 표현된다 → 같은 위치의 정점은 어느 meshlet / LOD / 패스에서도 같은 값.
  - 한 서브메시의 UV 범위가 256 을 넘거나 유한하지 않은 값이 있는 에셋은 압축하지 않고 48 bytes 로 올린다 (`HMS_FULL_VERTEX` MS 변형, `MeshletDrawParams.k_DrawFlagPackedVertices` 없음).
  - 계산한 에셋 GPU 버퍼 크기 (정점 색 제외): 예제 LOD 에셋 Cherry 5,149 → 2,591 KB, Cliff 692 → 399 KB, Gate 1,360 → 717 KB, Hull 1,793 → 901 KB (−42 ~ −50 %).
  - 레이트레이싱 그림자를 켜면 압축 에셋은 위치만 담은 버퍼 (정점당 12 bytes) 를 따로 올린다 (가속 구조가 압축 정점을 읽지 못한다).
- C# ↔ DLL 배치 변경: `MeshletDrawData` 672 → 704 bytes, `MeshletDrawParams` 1128 → 1160 bytes. C# 과 DLL 을 함께 바꿔야 한다.
- `make_package.py`: 패키지 최소 버전을 6000.7 / URP 17.7.0 으로 올리고, 6000.6 용 DLL 이 없는 릴리스 빌드로도 패키지를 만든다.

### 추가
- `MeshletVertexPacking.enabled` (기본 켬): 실행 중에 끄면 예전 48 bytes 정점으로 다시 올린다 (비교 / 진단용).
- `Source~/Tests/msBottleneckDiag.cs`: 변형 번호 + 200 = 압축 끔. `variants=0,200` 이면 같은 세션에서 GPU 시간, 버퍼 크기, 화면 차이를 비교한다.

### 검증
- Unity 7000.0.0b2 와 6000.7.1f1, RTX 4080 (621.47), D3D12, Forward+, 1920x1080, 에디터 Play 모드. PR 2 만 있는 빌드와 PR 1 을 합친 빌드의 p10 비교 (표는 PR 1):
  LOD 켬 (Forest) 색 / 그림자 −1 ~ −4 %, 색 LOD 끔 0 ~ −4 %, 그림자 LOD 끔 0 ~ +1 %, 모션 벡터 LOD 끔 +0.2 ~ +1 %, LOD 켬 0 ~ −1 %.
- 올라간 버퍼 크기 (LOD 에셋): Gate 1,394,672 → 736,708, Cherry 5,615,636 → 2,996,412, Cliff 745,708 → 445,648, Hull 1,952,924 → 1,040,016 bytes.
- 압축을 끄면 19 장면이 이전 빌드와 픽셀까지 같다. 켜면 Cherry 근접 43.3 dB (7000.0.0b2) / 40.7 dB (6000.7.1f1), 나머지는 52 dB 이상. 레이트레이싱 그림자 정상 (7000.0.0b2).
- SSAO 볼륨 강도가 0 이거나 렌더러가 깊이 제한 너머면 프리패스가 빠진다 (두 버전, 프레임당 meshlet 드로우 8 → 4).

### 알려진 문제
- 6000.7.1f1 에서 데칼, 반사 프로브, HiZ, 플레이어는 확인하지 않았고 Unlit 은 URP 와 비교하지 않았다.
- Unity 6 은 6000.7.1f1 에 맞춘다. 6000.6 용 DLL 은 다시 빌드하지 않아 6000.6 이하에서는 그리지 않는다 (C# 과 DLL 의 크기 검사에서 거부). 6000.6 프로젝트는 1.1.0 을 쓴다.

## [Unreleased]

Unity 7 (7000.0.0b2, URP 17.7) 대응.

### 수정
- **추가 라이트 (점 / 스폿) 그림자 드리우기**: URP 17.7 이 섀도 패스를 `UniversalShadowData.shadowPassGroup` 으로 옮기고 필드 이름을 바꿔
  (`m_ShadowPassMode`, `m_RenderTargetWidth/Height`) meshlet 그림자가 경고 없이 꺼지던 것.
- **SSAO 프리패스**: URP 17.7 은 렌더러 기능의 설정 대신 볼륨 (`ScreenSpaceAmbientOcclusionVolumeOverride`) 만 본다. 켜짐 / 깊이 제한을 볼륨에서 읽는다
  (GTAO 는 깊이 제한 없음). 볼륨 프로퍼티가 `VolumeParameter` 가 아니라 값을 돌려주는데 잘못 읽어, 강도를 0 으로 둬도 프리패스를 깊이 제한 없이 넣던 것도 고쳤다.
- **URP Lit PS**: URP 17.7 헤더로 컴파일되지 않던 것. 17.7 부터는 옮겨 적은 식 대신 URP `UniversalFragmentPBR` 를 직접 불러 1/PI 정규화처럼 URP 가 바꾼 식을 따른다.
  수신 노멀 바이어스 (Unity 7 새 프로젝트의 기본값) 도 적용. 17.6 으로 컴파일한 결과는 그대로.
- 스냅샷 컴퓨트가 Unity 6.7 에서 `VertexPositionInputs` 로 실패하던 것. 6000.7 플레이어를 빌드할 때 쓰지 않는 6000.6 용 컴퓨트가 `Store` 오류 2 건을 내던 것.

### 추가
- URP 내부 멤버 점검 (`MeshletUrpReflection`): 없는 멤버와 꺼지는 기능, DLL 을 빌드한 버전과 에디터 버전이 다른 경우를 콘솔에 한 번 경고.
- Unity 7 의 **노출** (Use Exposure, 새 프로젝트의 기본값) 을 meshlet 색 패스와 Meshlet Lit / Unlit 셰이더에 적용. 전에는 meshlet 이 URP Lit 의 약 1/PI 밝기였다.
  Meshlet Lit / Unlit 의 Forward 패스에 전역 키워드 `_EXPOSURE` 가 늘었다.
- Unity 7 의 **Slope-Scale 깊이 바이어스**: meshlet 그림자 캐스터가 고정값 2.5 대신 URP 가 라이트마다 구한 경사 바이어스를 쓴다. 17.6 이하는 2.5 그대로.
- 7000.0.0b2 용 `UnityMeshShaderU7.dll` 과 6000.7.1f1 용 `UnityMeshShaderU67.dll`.

### 변경
- **한 저장소로 Unity 6 과 7 을 함께 지원**: 빌드 결과를 세대별로 나눈다 — 6000.6 이하 (이름 그대로), 6000.7 (`U67`), Unity 7 (`U7`).
  예를 들어 Unity 7 프로젝트에서 빌드하면 `UnityMeshShaderU7.dll`, `MeshShaderNativeNameU7.cs`, `MeshletUrpLayoutU7.cs`,
  `MeshletUrpSnapshotU7.compute` 를 쓰고 다른 세대의 파일은 그대로 둔다. 6000.7 과 Unity 7 은 URP 버전이 둘 다 17.7.0 이지만
  cbuffer 순서, 직접광 식 (1/PI), 그림자 함수가 달라 따로 빌드한다. 그 세대의 DLL 을 빌드하기 전에는 6000.6 용 DLL 을 쓴다.
- `build.bat`: 에디터 버전을 `ProjectVersion.txt` 에서, `dxc` / Visual Studio 는 설치된 것에서 찾는다 (`Tools/build_env.py`). 6000.6.9f1 고정 경로 제거.
- 새 DLL 의 `.meta` 를 `build.bat` 이 Editor + Win64 설정으로 만든다. Unity 6000.7 / 7 은 DLL 을 임포트할 때 `OnPreprocessAsset` 을 부르지 않아 `MeshShaderPluginImporter` 가 동작하지 않으므로 지웠다.
- `Shaders/Custom/VegetationSSS.hlsl` 이 쓰는 프로젝트 파일이 없어도 DLL 을 빌드할 수 있다. 그때는 이 셰이더의 추가 라이트 산란만 빠진다.

### 검증
- DXC 로 URP Lit PS 와 스냅샷 컴퓨트를 Graphics 저장소의 6000.6 / 6000.7 / master 헤더로 컴파일: 에러 0. 6000.6 의 알파 테스트 PS 는 수정 전과 같은 DXIL.
- 리플렉션 멤버는 7000.0.0b2 에 내장된 URP 소스와 하나씩 대조.
- Unity 7000.0.0b2 (RTX 4080, D3D12, Forward+) 에서 DLL 을 빌드하고 같은 물체를 MeshRenderer / MeshletRenderer 로 비교 (LOD 끔).
  물체 영역에서 2/255 넘게 다른 픽셀: 방향광, SSAO, GTAO, 앰비언트, 반사 프로브, Unlit, 포그 0 %, 점 / 스폿 그림자 0.001 %, 데칼 0.007 %, 방향광 그림자 (Caster 바이어스) 0.028 %.
  Use Exposure 를 켜도 같다 (최대 0.032 %). Play 모드와 Windows x64 플레이어에서도 표시되고 네이티브 오류 0.
- Unity 6000.7.1f1: 방향광, Unlit, 포그 0 %, 반사 프로브 0.017 %, 데칼, SSAO, GTAO, HiZ, MSAA 4x 0.029 % 이하, 방향광 그림자 0.047 % 이하. Play 모드와 Windows x64 플레이어에서도 표시되고 네이티브 오류 0.
  플레이어 빌드의 `Store` 오류 수정은 셰이더 컴파일로만 확인했다.
- MSAA 4x 는 Unity 7 에서도 0 %. SSAO 볼륨 강도를 0 으로 두면 두 버전 모두 프리패스가 빠진다.
- 기본 LOD 오차 (1 px) 에서는 원본과 차이가 보인다 (매듭 메시 하나: 8 m 에서 픽셀 12.7 %, 30 m 에서 약 40 %). 허용 오차를 줄이면 줄어든다.
- 레이트레이싱, 모션 벡터 / TAA 는 두 버전 모두 확인하지 않았고, 이번 변경 뒤의 6000.6 실행도 확인하지 않았다.

### 알려진 문제
- `U7` / `U67` DLL 은 7000.0.0b2 / 6000.7.1f1 의 URP 로 빌드한 것이다. 같은 세대라도 다른 에디터 버전에서 URP 셰이더가 바뀌었으면 밝기나 그림자가 다르거나 meshlet 이 검게 나올 수 있다. 그 프로젝트에서 `build.bat` 으로 다시 빌드한다.
- 플레이어에는 쓰지 않는 세대의 `UnityMeshShader*.dll` 도 함께 들어간다 (`make_package.py` 로 만든 패키지는 define 제약으로 뺀다, Unity 에서는 확인하지 않았다).
- URP 에셋의 Rendering Layers 가 꺼져 있으면 (URP 기본값) meshlet 이 직접광을 받지 못한다: URP 는 이때 라이트의 레이어 마스크를 0 으로 두는데 URP Lit PS 는 `_LIGHT_LAYERS` 를 늘 켜고 컴파일한다.
  Rendering Layers 를 켜면 나온다. 1.1.0 에도 있는 문제이고 다음 변경에서 고친다.
- Unity 7 의 새 옵션 중 PCSS 그림자, 이차 감쇠 (`_LIGHT_FALLOFF_QUADRATIC`), 볼류메트릭 / 분석 포그는 meshlet 에 적용되지 않는다.

## [1.1.0] - 2026-12-03

메시 셰이더 처리량: 정점 출력 줄이기 (1 ~ 3단계, 그림 그대로) — 색 / 그림자 / 모션 벡터 패스 시간 단축. 밉 스트리밍 텍스처 캐시 수정.

### 수정
- **밉 스트리밍 텍스처**: Unity 텍스처 밉 스트리밍이 밉을 올리거나 버리면 GPU 리소스가 새로 만들어지는데 `Texture.updateCount` 는 그대로라,
  플러그인의 텍스처 캐시 (`MeshletTextureCache`) 가 해제된 리소스를 묶을 수 있었다. 스트리밍 텍스처는 `loadedMipmapLevel` 도 캐시 키에 넣는다.
  (Play 모드에서 스트리밍 예산을 낮춰 밉 0 → 6 → 0 으로 바뀌는 동안 MeshRenderer 와 같은 그림 확인. 스트리밍을 쓰지 않는 텍스처는 결과 그대로)

### 변경
- **정점 출력 줄이기 (색 패스 처리량 1단계, 그림 그대로)**: LOD 를 끈 인스턴싱 장면에서 색 패스 시간 약 절반
  (Gate 2,500 overview 14.5 → 7.2 ms, BRG 6.3 ms / 구 10,000 overview 1.67 → 0.80 ms, BRG 1.29 ms — RTX 3070 Ti 1080p).
  - MS → PS 정점 속성 6 행 → 4 행 (`MeshletVaryings`: uv 를 노멀 / 월드 위치의 w 에), meshlet / 인스턴스 번호는 삼각형 속성으로.
  - 출력 정점 64 선언 MS: 드로우의 meshlet 이 모두 정점 64 이하면 (`MeshletDrawParams.k_DrawFlagSmallMeshlets`, `MeshletGpuAsset.MaxMeshletVertices`)
    색 / 깊이-노멀 PSO 가 64 선언 MS 를 쓴다. LOD 를 켠 에셋은 상위 레벨이 128 정점이라 해당 없었다 (→ 아래 3단계).
  - 번호 없는 출력 (`HMS_NO_IDS`): PS 가 번호를 쓰지 않는 드로우 (`k_DrawFlagNoIds` — 표준 셰이더, 정점 색 / 하이라이트 없음, 인스턴스 틴트를 쓴 적 없는 버퍼) 의
    URP Lit / 깊이-노멀 PSO 는 번호를 내보내지 않는다 (LOD 켬에서도 −12 ~ −14 %). 디버그 뷰 · 커스텀 셰이더 · 틴트는 예전처럼.
  - 결과와 해석: `Docs/CG-DEV-Study/Meshlet/ms-vertex-output-reduction.md` (시간은 선언한 출력 성분 수를 따른다).
- **남는 출력 빼기 + 그림자 / 모션 벡터 64 선언 (처리량 2단계, 그림 그대로)**: LOD 를 끈 인스턴싱 장면에서
  그림자 패스 −37 % (Gate 2,500 overview 15.3 → 9.7 ms, BRG 10.7 ms) / −18 % (구 10,000), 모션 벡터 패스 −34 ~ −39 %,
  색 패스 −5 % (Gate) / −13 % (구) — RTX 3070 Ti 1080p. LOD 켬은 그림자 −9 ~ −15 %, 색 변화 없음.
  - 불투명 PSO 의 PS 가 읽지 않는 MS 출력을 뺀 변형 (`HMS_LEAN`): 그림자 캐스터 (PS 없음) = 위치만, 모션 벡터 = uv · 삼각형 속성 없음,
    번호 없는 URP Lit / 깊이-노멀 = 삼각형 속성 없음. 알파 테스트 PSO (알파 클립 · LOD 크로스페이드) 는 그대로.
  - 그림자 / 모션 벡터 MS 도 출력 정점 64 선언 (`k_DrawFlagSmallMeshlets` — C# 은 이미 모든 패스에 켜고 있었다).
  - 진단 변형 `HMS_SetPerfDiag` 11 ~ 13 (출력 구성 비교, 모든 패스), `msBottleneckDiag.cs` 에 그림자 / 모션 벡터 패스 측정.
- **LOD 상위 레벨 meshlet 정점 64 (처리량 3단계)**: `MeshletLodSettings.upperLevelMaxVertices / upperLevelMaxTriangles` 기본값 128 / 128 → 0 / 0
  (레벨 0 과 같음). 모든 레벨이 정점 64 이하라 LOD 드로우도 출력 정점 64 선언 MS 를 쓴다. 예제 LOD 에셋 4 종을 다시 빌드했다.
  LOD 켬 (τ 1 px) 1080p: 색 패스 −18 ~ −49 % (Gate 2,500 overview 2.32 → 1.34 ms, 숲 14,400 aerial 27.3 → 22.3 ms), 모션 벡터 −14 ~ −40 %,
  그림자 −10 % 안팎, 실제 장면 (숲 + 마을 + 바위, 그림자 포함) −10 ~ −21 %. 그려지는 meshlet 은 약 2 배, 삼각형과 화질은 같은 수준.
  - 기존 LOD 에셋은 상위 레벨 값 (128) 이 저장돼 있다 → 인스펙터에서 상위 레벨 최대 정점 / 삼각형을 0 으로 바꾸고 Rebuild 해야 적용된다.
  - 먼 거리에서 상위 레벨이 덜 차는 에셋은 느려질 수 있다 (예제 Hull overview: 색 +6 %, 모션 벡터 +36 %). 그런 에셋은 128 로 둘 수 있다.
  - 결과와 해석: `Docs/CG-DEV-Study/Meshlet/ms-vertex-output-reduction.md` (3단계).

### 추가
- **색 패스 처리량 진단** (진단용, 평소 렌더링에는 영향 없음): export `HMS_SetPerfDiag(n)` 이 색 패스 PSO 의 셰이더를
  진단 변형 (`Source~/Shaders/MeshletPerfDiag.hlsl` — PS 싸게 / 위치만 출력 / 위치만 읽기 / 빈 MS / AS 만 / 삼각형 분류 통계 `Stats[12..15]`) 으로 바꾼다.
  하네스 `Source~/Tests/msBottleneckDiag.cs`, 결과 `Docs/CG-DEV-Study/Meshlet/ms-throughput-diagnosis.md` (정점 출력이 색 패스의 약 65 %).

## [1.0.1] - 2026-12-02

URP Lit 머티리얼 옵션: 스페큘러 하이라이트 / 환경 반사 끄기, 클리어코트, 투명.

### 추가
- **투명 머티리얼** (Surface Type Transparent — URP Lit / Complex Lit / Unlit / Meshlet Lit / Unlit): 투명 서브메시를 투명 패스
  (`MeshletRenderer.transparentPassEvent`, 기본 BeforeRenderingTransparents) 에서 머티리얼 블렌드 (`_SrcBlend` / `_DstBlend` / `_SrcBlendAlpha` /
  `_DstBlendAlpha` / `_BlendOp` / `_ZWrite`) 로 그린다. 투명 렌더러끼리는 카메라 거리로 뒤에서 앞으로 (`MeshletBatcher`).
  Preserve Specular (`_ALPHAPREMULTIPLY_ON`), Multiply (`_ALPHAMODULATE_ON`) 포함. URP 처럼 SSAO / DBuffer 데칼 / 깊이 프리패스 / 모션 벡터 / 그림자 드리우기 없음.
- **스페큘러 하이라이트 / 환경 반사 끄기** (`_SPECULARHIGHLIGHTS_OFF` / `_ENVIRONMENTREFLECTIONS_OFF`).
- **클리어코트** (`_CLEARCOAT` / `_CLEARCOATMAP`, `Universal Render Pipeline/Complex Lit` 을 URP Lit 경로로 읽는다).
- Meshlet Lit / Unlit 셰이더와 에디터: 위 옵션 (URP 와 같은 프로퍼티 / 키워드 / 블렌드 규칙 — `MeshletSurfaceGUI`).

### 변경
- 조명: URP `UniversalFragmentPBR` / `LightingPhysicallyBased` / `GlobalIllumination` / `GlossyEnvironmentReflection` 을 공유 HLSL
  (`MeshletLitFragmentPBR` 등) 로 옮겨 키워드 대신 머티리얼 플래그 (`materialFlags` bit 17..23) 로 분기한다 — 네이티브 PS 변형이 늘지 않는다.
  옵션을 쓰지 않는 머티리얼은 결과가 같다. URP 버전을 올리면 이 함수들을 다시 맞춘다.
- `MeshletDrawParams.hizPad` → `blendState` (크기 그대로). 플러그인 PSO 캐시 키에 블렌드 상태.
- 투명 머티리얼이 있는 렌더러는 배칭하지 않는다 (렌더러 단위 정렬).

### 검증
- `materialOptionsTest` (DLSS, SSAO, 그림자): URP 머티리얼 MeshRenderer vs MeshletRenderer — 하이라이트 끔 23.4 → 66.6, 환경 반사 끔 29.4 → 65.4,
  클리어코트 25.5 → 64.6, 투명 Alpha / Premultiply / Additive / Multiply / Unlit 10 ~ 19 → 93.7 dB ~ 바이트 동일, 투명 두 개 정렬 16.6 → 82.3 dB.
  MeshRenderer 에서 Meshlet Lit / Unlit == URP (픽셀 동일), meshlet 에서 두 머티리얼 동일.
- 기존 머티리얼 바이트 동일: regressionCapture 28/28, LOD 캡처 38/38, `meshletLitShaderTest` / `meshletUnlitShaderTest` 보고서 동일.
- 패키지: DLL == 릴리스 빌드 (URP 기본 설정, 라이트 256), `.meta` GUID == 모듈 (62 개), tgz == 패키지 폴더 == 바이너리 zip, 소스 zip 에 Tests / Build / SceneBackup 없음.

### 알려진 문제
- 투명 정렬은 렌더러 단위 (URP 투명 물체와는 섞지 않고 meshlet 이 먼저, 인스턴스 / meshlet 순서는 그대로, 렌더 큐 값 무시).
- 레이트레이싱 그림자의 가속 구조는 투명 서브메시를 빼지 않는다.

## [1.0.0] - 2026-12-02

첫 정식 버전: 0.7.0 까지의 기능 + Meshlet Unlit 셰이더, 네이티브 Unlit 을 URP Unlit 과 같은 식으로.
저장소: https://github.com/stargiveyou/UnityMeshShader (저장소 루트 = 이 모듈 폴더).

### 추가
- **Meshlet Unlit 셰이더** `Shader "HuskyWork/Meshlet Unlit"` (`Shaders/MeshletUnlit/`, 기본 머티리얼 `HuskyWork_Meshlet Unlit.mat`) + 머티리얼 에디터 `MeshletUnlitShaderGUI`.
  - URP Unlit 과 같은 프로퍼티 (불투명만), 색 패스 코드는 네이티브와 같은 파일 (`MeshletLitShared.hlsl` `MeshletUnlitSurface` / `MeshletUnlitShade`).
  - URP Unlit 과 달리 ShadowCaster 패스가 있다 (MeshletRenderer 처럼 렌더러의 Cast Shadows 로 그림자를 드리운다).

### 변경
- **네이티브 Unlit** (셰이더 이름에 "Unlit" — URP Unlit 포함): URP 조명 없는 근사 PS (베이스 색 + 이미션) 대신 URP Lit PS 의 Unlit 분기로 그린다.
  - 식은 URP `UnlitPassFragment` 와 같다: 베이스 색 → 알파 클립 (MSAA 알파 투 커버리지) → DBuffer 데칼 (베이스 색) → SSAO → 포그.
  - PSO / 구조체는 그대로다. URP 조명을 쓸 수 없을 때와 디버그 뷰는 예전 PS.
- URP Unlit / Meshlet Unlit 머티리얼은 SSAO 프리패스에서 양면 뒷면 노멀을 뒤집지 않는다 (URP `UnlitDepthNormalsPass` 와 같음).

### 검증
- `meshletUnlitShaderTest` (DLSS 선택, SSAO 켬): MeshRenderer 에서 Meshlet Unlit == URP Unlit (픽셀 동일, 포그만 66 픽셀 1/255), meshlet 에서 두 머티리얼 동일.
- URP Unlit MeshRenderer vs MeshletRenderer: 텍스처 50.6 → 67.1, 단색 (SSAO) 42.9 → 57.2, 포그 21.3 → 62.8, 데칼 2.6 → 50.4, 알파 클립 35.5 → 42.5, 알파 클립 MSAA 4 25.8 → 48.5 dB.
- URP Lit 머티리얼은 바이트 동일: regressionCapture 28/28, `meshletLitShaderTest` 보고서 동일. LOD 캡처 36/38 (다른 2 장 = Hull 의 URP Unlit 발광 서브메시에 SSAO — 의도한 변화).

## [0.7.0] - 2026-12-02

URP DBuffer 데칼, URP 전역 밉 바이어스 수정.

### 추가
- **DBuffer 데칼**: URP Decal 렌더러 기능 (DBuffer 기법) 의 데칼이 MeshletRenderer 에도 그려진다 (네이티브 + Meshlet Lit).
  - 깊이 프리패스: 카메라에 보이는 데칼 투영기가 있으면 SSAO 프리패스와 같은 패스를 그 데칼 깊이까지 넣는다 (`MeshletDecals`).
    URP 투영기가 meshlet 의 깊이 / 노멀을 보고 meshlet 표면에 데칼을 그린다. Decal Layers 면 렌더러 레이어를 URP 렌더링 레이어 텍스처에도 쓴다 (MRT).
  - 색 패스: URP `_DBufferTexture0..2` 를 URP `ApplyDecalToSurfaceData` 와 같은 식으로 섞는다 (`MeshletLitApplyDecals`).
    DBuffer 구성 (Albedo / + Normal / + MAOS) 은 런타임에 따른다 (PS 변형이 늘지 않는다). 표준 Lit 과 커스텀 셰이더 모두.
  - 전역 스위치 `MeshletDecals.enabled`, 진단용 `MeshletDecals.limitDepth`, 인스펙터 상태 줄 "데칼 (DBuffer)".
- **Meshlet Lit 셰이더**: `_DBUFFER_MRT1/2/3` (ForwardLit), DepthNormals 패스의 렌더링 레이어 출력 (`_WRITE_RENDERING_LAYERS`).

### 변경
- `MeshletLitLighting(…, decalMrt)` 이 데칼 → SH (bakedGI) → PBR 순서로 계산한다 (URP `LitPassFragment` 와 같은 순서). SH 계산을 `MeshletLitInputData` 에서 옮겼다.
- 깊이 프리패스의 최대 깊이 = SSAO Falloff 와 보이는 데칼 상자 중 먼 쪽.
- 네이티브 구조체: `MeshletDrawParams` 1120 → 1128 B (두 번째 색 타깃 `colorBuffer1`). DrawData 는 672 B 그대로 (`renderingLayers`, `mipBias` 가 패드 자리).
  URP SRV 7 → 10 (`_DBufferTexture0..2`, 드로우 슬롯 40 칸 안). 깊이-노멀 PSO 에 렌더링 레이어 MRT 변형. 이 버전의 스크립트는 이전 DLL 을 쓰지 않는다 (크기 검사로 거부).

### 수정
- **URP 전역 밉 바이어스**: URP 는 업스케일 중 (렌더 스케일 < 1, 또는 DLSS 같은 시간 업스케일러 선택 — 후처리를 끈 게임 카메라 포함) 모든 텍스처 샘플에
  `_GlobalMipBias` 를 더한다. 그림자 / SSAO·데칼 프리패스 / 모션 벡터 / 근사 Lit PS 는 이 값을 쓰지 않았다.
  그래서 알파 클립 경계가 URP 패스와 달랐다 (DLSS Quality 에서 바이어스 −1.58 → 알파 클립 나무 MeshRenderer vs meshlet 29.1 dB).
  이제 C# 이 카메라마다 URP 와 같은 식으로 구해 (`MeshletUrpLighting.GlobalMipBias`) 모든 패스가 쓴다. 업스케일하지 않으면 결과가 같다.

### 검증
- 데칼 (`decalTest`, 투영기 2 개, `PC_High` DBuffer · Albedo Normal MAOS · Decal Layers): MeshletRenderer vs URP Lit MeshRenderer 8 → 51 ~ 58 dB.
  큐브 / 구 (스페큘러) / Gate / MRT1 / MRT2 / MSAA 4 / SSAO 끔 (데칼만으로 프리패스) 를 확인했다. 데칼 레이어 86.6 dB. 데칼보다 먼 물체는 프리패스를 넣지 않고 결과가 같다.
  MeshRenderer 에서 Meshlet Lit == URP Lit (픽셀 동일), meshlet 에서 두 머티리얼 동일.
- 밉 바이어스 (DLSS 선택): `meshletLitShaderTest` 나무 알파 클립 29.1 → 46.2 dB, 같은 장면 MSAA 4 36.5 → 50.8 dB, Gate 57.5 → 64.2 dB.
- 데칼이 없고 업스케일하지 않는 경로는 0.6.0 DLL 과 바이트 동일: regressionCapture 28/28, LOD 캡처 38/38, `meshletLitShaderTest` (Bilinear) 숫자 동일.
- 패키지: DLL == 릴리스 빌드 (URP 기본 설정, 라이트 256), `.meta` GUID == 모듈, 자체 검사 통과.

### 알려진 문제
- 데칼은 DBuffer 기법만. 스크린 스페이스 / G 버퍼 데칼, 메시 데칼 (`DBufferMesh` 패스의 MeshRenderer) 은 확인하지 않았다.
- 데칼 프리패스 판정은 투영기 상자 단위라 화면에서 렌더러와 겹치지 않는 데칼도 깊이 제한을 넓힌다. DBuffer 기능이 켜진 렌더러에서는 카메라마다 투영기를 찾는다.
- 근사 Lit 경로 (URP Lit 셰이딩을 쓸 수 없을 때) 와 Unlit 머티리얼은 데칼을 받지 않는다.
- URP 17.6 은 시간 업스케일러가 선택돼 있으면 후처리를 끈 게임 카메라도 업스케일 해상도 (DLSS Quality = 2/3) 로 그리고 bilinear 로 늘린다 (URP 동작).
- 깨끗한 프로젝트 설치 확인은 아직.

## [0.6.0] - 2026-12-02

패럴랙스 맵, 머티리얼 텍스처 12 칸, URP Lit 이미션 색 수정.

### 추가
- **패럴랙스** (URP Lit `_PARALLAXMAP`): `_ParallaxMap` (높이 G) / `_Parallax` 로 표면 계산 전에 UV 를 옮긴다 (URP `ParallaxOffset1Step` 과 같은 식).
  - 색 패스와 SSAO 프리패스에 적용. 그림자 / 깊이 / 모션 벡터 패스는 URP Lit 처럼 옮기지 않는다.
  - 탄젠트 공간 뷰 방향: 네이티브는 픽셀에서 (MS 출력을 늘리지 않으려고), URP Lit / Meshlet Lit 은 정점에서 구해 보간.
- **Meshlet Lit 셰이더**에 패럴랙스: 프로퍼티 `_Parallax` / `_ParallaxMap`, 키워드 `_PARALLAXMAP` (ForwardLit / DepthNormals),
  머티리얼 에디터 Height Map (높이 맵이 있으면 키워드를 켠다 — URP Lit 에디터와 같은 규칙).
- **머티리얼 텍스처 8 → 12 칸**: 칸 8 = 패럴랙스 높이 맵 (t19), 칸 9 ~ 11 = 커스텀 셰이더 전용 (t20 ~ t22, `MESHLET_TEX8..11`,
  C# `MeshletTextureSlot.Parallax` / `Custom9..11`, `MeshletMaterialInfo.SetTexture(0..11)`).

### 변경
- 텍스처마다의 Clamp 샘플러 비트를 `materialFlags` (bit 16 ~ 23, 8 칸) 에서 DrawData 의 새 필드 `textureClampMask` (12 칸) 로 옮겼다.
  `materialFlags` bit 16 = `MAT_PARALLAX`, bit 17 ~ 23 은 비어 있다.
- 네이티브 구조체 크기: DrawData 656 → 672 B, `MeshletDrawParams` 1072 → 1120 B (칸 8 ~ 11 포인터는 구조체 끝에), 드로우 슬롯 디스크립터
  32 → 40 칸 (space0 SRV 테이블 19 → 23). 루트 시그니처 59 DWORD 그대로. 이 버전의 스크립트는 이전 DLL 을 쓰지 않는다 (크기 검사로 거부).

### 수정
- URP Lit 이미션 (`[HDR]` 색 프로퍼티) 이 어둡게 나오던 문제. Unity 는 `[HDR]` 색을 선형 색 공간에서도 변환 없이 셰이더에 넘기는데
  `MeshletMaterialReader` 가 한 번 더 감마 → 선형으로 바꿨다 (이미션 0.5 → 0.214). 이제 `[HDR]` 프로퍼티는 그대로 읽는다
  (베이스 색 / 스페큘러 색 / 커스텀 셰이더 read 함수의 `GetColor` 도 같은 규칙).

### 검증
- 패럴랙스 (`parallaxTest`, URP 샘플 HeightMapOn `_Parallax` 0.04, 그림자 + SSAO): MeshletRenderer vs URP Lit MeshRenderer
  큐브 / 구 / 비스듬한 시점 / Clamp 높이 맵 + 타일링 2 27 ~ 35 → 57 ~ 59 dB, Gate 34.1 → 52.1 dB, 텍스처 9 칸 (+AO / 이미션 / 디테일) 57.5 dB.
  Meshlet Lit 머티리얼 == URP Lit 머티리얼 (meshlet, 바이트 동일), MeshRenderer 에서 Meshlet Lit == URP Lit (몇 픽셀 1 LSB).
- 패럴랙스를 쓰지 않는 경로는 0.5.0 DLL 과 바이트 동일: regressionCapture 28/28, LOD 캡처 38/38 (크로스페이드 끔 / 0.5),
  `meshletLitShaderTest` 7/7, 커스텀 셰이더 (VegetationSSS) meshlet 이미지 전부.
- 패키지: DLL == 릴리스 빌드 (URP 기본 설정, 라이트 256), `.meta` GUID == 모듈, 자체 검사 통과.

### 알려진 문제
- 근사 Lit 경로 (URP Lit 셰이딩을 쓸 수 없을 때) 와 Unlit 머티리얼은 패럴랙스를 무시한다.
- SSAO 프리패스의 패럴랙스 뷰 방향은 원근 식 — 정사영 카메라에서는 프리패스만 조금 다르다.
- 패럴랙스 비용은 측정하지 않았다 (패럴랙스 머티리얼의 색 / 프리패스 PS 에 텍스처 샘플 1 회 + 몇 연산).
- 깨끗한 프로젝트 설치 확인은 아직.

## [0.5.0] - 2026-12-01

Meshlet Lit 셰이더, LOD 크로스페이드, LOD 레벨 상한.

### 추가
- **Meshlet Lit 셰이더** `Shader "HuskyWork/Meshlet Lit"` (`Shaders/MeshletLit/`) + 머티리얼 에디터 `MeshletLitShaderGUI`: 네이티브 표준 Lit 과 1:1 인
  Unity 셰이더. MeshRenderer 로 그려도, 같은 머티리얼을 MeshletRenderer 에 넣어도 같은 셰이딩이 된다.
  - 프로퍼티 / 키워드 = MeshletRenderer 가 표준 Lit 으로 읽는 것만, 이름은 URP Lit 과 같다 (URP Lit 머티리얼에서 셰이더만 바꿔도 값 유지).
  - 색 패스의 표면 / 조명 HLSL (`MeshletLitShared.hlsl`) 을 네이티브 PS 와 같이 쓴다 (한 파일).
  - 패스: ForwardLit, ShadowCaster, DepthOnly, DepthNormals (SSAO), MotionVectors.
  - `MeshletMaterialReader` 는 이 셰이더를 URP Lit 과 같은 경로로 읽는다.
- **LOD 크로스페이드**: `MeshletRenderer.lodCrossFade` / `lodCrossFadeWidth` (옥타브, 기본 0.5). 클러스터 LOD 컷 경계를 픽셀마다 다른 τ
  (정수 디더, R2 수열) 로 섞어 전환 팝핑을 카메라 거리 구간에 나눈다 (상태 없음, Unity LODGroup Cross Fade 와 같은 방식).
  - 색 / SSAO 프리패스 / 모션 벡터 / 그림자가 같은 디더를 쓴다. 켜면 모든 패스가 알파 테스트 PSO.
  - 구간 안 meshlet 은 두 레벨을 함께 그린다. 전역 `lodCrossFadeBandPosition` (기본 1 = [τ, τ·2^폭], Unity LODGroup 쪽).
- **LOD 레벨 상한**: `MeshletLodSettings.maxLevel` (-1 = 제한 없음). 그보다 거친 레벨을 만들지 않고 상한 레벨을 말단으로 만든다
  (더 멀어져도 그 레벨 — Unity LODGroup 의 마지막 LOD 처럼). 예: 레벨 0 ~ 3 만.
- MeshletRenderer 인스펙터: LOD Mode 가 켜져 있는데 에셋에 LOD 데이터가 없으면 경고 + 같은 원본 메시의 LOD 에셋으로 바꾸는 버튼.

### 변경
- 네이티브 URP Lit PS 의 표면 / 조명 코드를 `Shaders/MeshletLit/MeshletLitShared.hlsl` 로 옮김. 머티리얼 플래그 / 텍스처 슬롯 정의는
  `Shaders/MeshletLit/MeshletLitDefines.hlsl` (네이티브와 Unity 셰이더가 같이 include).
- 네이티브 구조체 크기 변화 없음 (DrawData 656 B 의 패드 자리를 크로스페이드 값으로). AS → MS 페이로드 +128 B, 모션 벡터 / 그림자 MS 에
  삼각형 속성 1 개 추가.
- `CHANGELOG.md` 를 모듈 파일로 두고 버전별 검증 / 알려진 문제를 함께 기록 (이전에는 패키징 스크립트가 생성).
- 배포 파일: tarball (바이너리) + zip 두 벌 — `…-0.5.0.zip` = 네이티브 소스 `Source~/` 포함 (빌드 결과 / 테스트 / 씬 백업 제외),
  `…-0.5.0_binary.zip` = 바이너리만 (tarball 과 같은 내용). README 에 "네이티브 소스" 절 (빌드 요구 사항, 프로젝트 의존 include).

### 검증
- Meshlet Lit (`meshletLitShaderTest`, Gate metallic / specular / detail + 벚나무 불투명 / 알파 클립 / MSAA 4 알파 투 커버리지, 6 장면):
  - MeshRenderer: Meshlet Lit == URP Lit (물체 · 그림자 픽셀 모두 동일).
  - MeshletRenderer: Meshlet Lit 머티리얼 == 원본 URP Lit 머티리얼 (동일).
  - MeshRenderer (Meshlet Lit) vs MeshletRenderer 41.5 ~ 66.5 dB — URP Lit MeshRenderer vs MeshletRenderer 와 같은 값 (래스터 / 정점 정밀도 차이).
  - 공유 파일로 옮긴 네이티브 URP Lit PS 4 변형의 DXIL 산술 명령이 이전과 같음.
- 크로스페이드:
  - 디더를 k 로 고정한 그림 == τ_k 컷 하나의 그림 130/130 바이트 동일 (에셋 4 × 거리 6 × k 5 + Indirect 청크 켬 / 끔).
  - GPU 통계 == CPU 예측 84/84, 모션 벡터 누락 / 새는 픽셀 0.
  - 팝핑 (한 스텝에 몰린 변화, 폭 0.5): Gate 0.69 → 0.077, 벚나무 2.36 → 0.30, Hull 0.55 → 0.083 (7 ~ 9 배 감소).
  - 끈 상태 == 0.4.1 DLL 바이트 동일 (regressionCapture 28/28, LOD 캡처 38/38 — 그림자 · SSAO 프리패스 · Direct / Indirect / 청크),
    `lodGpuTest` 72/72, 비용 차이 측정 오차 안.
  - 켠 비용 (폭 0.5, 1080p): 그리는 삼각형 평균 ×1.2, 숲 항공 8.7 → 12.1 ms, 숲 속 11.3 → 13.8 ms, Gate 1만 12.8 → 13.5 ms.
- 레벨 상한: 벚나무 LOD 에셋 maxLevel 3 (1,766 → 1,652 meshlet) — 검증기 크랙 0 / 단조성 위반 0, `lodGpuTest` 69/69, 다시 빌드해도 같은 결과 (결정적).
- 패키지: DLL == 릴리스 빌드 (URP 기본 설정, 라이트 256), Meshlet Lit `.meta` GUID == 모듈, 셰이더 include 는 상대 경로 / URP 패키지 경로만, 자체 검사 통과.

### 알려진 문제
- Meshlet Lit 의 그림자 / 깊이 / 모션 벡터 패스는 URP 코드를 쓴다 — `_SMOOTHNESS_TEXTURE_ALBEDO_CHANNEL_A` + 알파 클립을 같이 쓰면 그 패스의
  알파가 네이티브와 다를 수 있다. DOTS 인스턴싱 (GPU Resident Drawer / BRG) 블록과 Meta 패스는 없다.
- 크로스페이드를 켜면 모든 패스가 알파 테스트 PSO 라 비용이 늘어난다 (위 수치).
- 레벨 상한을 둔 에셋은 먼 거리에서도 상한 레벨을 그려 작업량이 커진다 (벚나무 maxLevel 3 숲, 1080p τ1: 항공 9.6 M → 98.6 M 삼각형).
- 깨끗한 프로젝트 설치 확인은 아직.

## [0.4.1] - 2026-12-01

Unity 7 에서 스냅샷 컴퓨트 셰이더 컴파일 에러 수정.

### 수정
- Unity 7 (7000.x) 에서 `Resources/MeshletUrpSnapshot.compute` 컴파일 에러 (`undeclared identifier 'urp_ReflProbes_Count'`,
  `'asuint': no matching 1 parameter intrinsic function`). Unity 7 URP 헤더 변경에 맞춰 Unity 7 에서만 (`UNITY_VERSION >= 70000000`)
  다르게 읽는다:
  - `urp_ReflProbes_Count` 는 복사하지 않음 (셰이더가 읽지 않는 값).
  - `_AdditionalLightsLightTypes` / `_AdditionalLightsCookieEnableBits` 는 `float4[]` 선언이라 `.x` 로 읽음.
  - Forward+ `urp_ZBins` / `urp_Tiles` 가 `StructuredBuffer<uint>` 이면 URP 의 `LoadZBin` / `LoadTileWord` 로 읽음 (이전 코드는 에러 없이
    잘못된 클러스터 데이터를 복사해 추가 라이트 / 반사 프로브가 깨질 수 있었다).

### 변경
- 네이티브 플러그인 변경 없음 (0.4.0 과 같은 소스로 다시 빌드한 DLL).

### 검증
- Unity 7 대용으로 Unity Graphics 저장소 master (URP 17.7.0) 셰이더 헤더에서 DXC / FXC 컴파일 — 보고된 두 에러를 그대로 재현한 뒤, 수정 후 에러 0.
- Unity 6: FXC / DXC 바이트코드가 이전과 바이트 동일, 6.6 에디터 컴파일 메시지 0.
- tarball: 0.4.0 과 다른 파일은 컴퓨트 셰이더, 문서 / package.json 버전, DLL (PE 타임스탬프 4 바이트) 뿐.

### 알려진 문제
- Unity 7 에디터에서 실행 확인은 아직. C# 쪽 (ReflectionProbeManager 아틀라스 접근, UrpMotion 리플렉션) 은 확인 전이고, URP 17.7 의
  반사 프로브 노출 배율은 17.6 으로 컴파일된 PS 에 적용되지 않는다.

## [0.4.0] - 2026-12-01

Freeze Culling 기즈모.

### 추가
- Freeze Culling 기즈모: 고정 중 거리 컬링 범위를 하늘색 와이어 구 (고정한 카메라 위치 중심, 반지름 = `instanceCullDistance`) 로 그린다.
  렌더러를 선택하면 인스턴스 구 색으로 GPU 와 같은 순서 / 규칙의 컬링 결과를 보여 준다 — 인스턴스 색 = 그려짐, 회색 = 거리 밖,
  빨간색 = 고정한 프러스텀 (측면 4 평면) 밖. 인스펙터 고정 안내에 범례 추가.

### 변경
- 네이티브 플러그인 / 셰이더 변경 없음 (0.3.0 과 같은 소스로 다시 빌드한 DLL, C# 만 변경).

### 검증
- 기즈모 분류 수 (그려짐 6 / 프러스텀 밖 14 / 거리 밖 205) == 같은 자세에서 플레이 모드 GPU 통계.
- 자세 1 에서 고정하고 자세 2 에서 그린 화면 == 자세 1 기준 숨김 화면, 이동 후에도 프러스텀 컬링 수 (14) 유지.

## [0.3.0] - 2026-12-01

GPU 인스턴싱 거리 컬링.

### 추가
- GPU 인스턴싱 (Direct / Indirect) 거리 컬링: `MeshletRenderer.instanceCullDistance` (인스펙터 GPU Instancing → Cull Distance, 월드 단위,
  0 = 끔). 카메라에서 인스턴스 바운딩 구의 가장 가까운 점까지가 이 거리보다 먼 인스턴스를 그리지 않는다 (구면 거리, Freeze Culling 이면
  고정한 카메라 위치).
  - 색 / 모션 벡터 / SSAO 프리패스 / 그림자 패스가 같은 카메라 위치로 판정 → 그려지지 않은 인스턴스는 그림자도 없다.
  - 모든 인스턴스가 거리 밖이면 그 카메라의 패스를 넣지 않는다 (CPU 조기 판정).
  - Instancing Off (배칭 그룹 포함) 와 레이트레이싱 그림자에는 적용되지 않는다.
- GPU 통계 `MeshletGpuStats.instancesDistanceCulled` (instancesCulled 에 포함), `MeshletRenderer.effectiveInstanceCullDistance` /
  `allInstancesBeyondCullDistance`.

### 변경
- 네이티브 구조체 크기: DrawData 640 → 656 B, `MeshletDrawParams` 1056 → 1072 B — 이 버전의 스크립트는 이전 DLL 을 쓰지 않는다
  (크기 검사로 거부).

### 검증
- 거리 컬링 화면 == "CPU 가 예측한 인스턴스를 숨긴" 화면 — 색 + 섀도 아틀라스 바이트 동일 (Indirect 225 인스턴스, 거리 25.8 m / 93.8 m,
  섀도 거리 안 / 밖, Lit / MeshletId). Direct == Indirect, 거리 0 == 거리 1e6.
- `instancesDistanceCulled` == CPU 예측 (210, Direct / Indirect), meshlet 통계 동일.
- 거리 0 일 때 regressionCapture 28/28 바이트 동일.

## [0.2.0] - 2026-12-01

Indirect 드로우 + 프레임 겹침 그림자 오류 수정.

### 수정
- Indirect 드로우 (Indirect 인스턴싱 / 배칭 그룹) 가 프레임이 겹칠 때 (maxQueuedFrames 2) 메인 라이트 그림자를 오래된 값으로 읽던 문제.
  그래픽스 루트 시그니처에서 Unity 가 매 프레임 다시 쓰는 입력 (섀도맵, URP CBV / SRV) 을 DATA_VOLATILE 로 바꿨다. 컬링 CS 는
  루트 시그니처를 따로 쓴다.

### 추가
- 진단 API `MeshShaderNative.SetDebugFlags` / `SetBindingLayout` (원인 나누기용, 평소에는 쓰지 않음).

### 검증
- 재현 장면 (`indirectInFlightTest`): Indirect vs Direct 29.2 dB → 99 dB (maxQueuedFrames 1 은 수정 전에도 99 dB).
- 인스턴싱 벤치마크 그림자 1000 m 12 장면: MS Indirect 의 PSNR 이 MS Direct 와 같아짐 (예: Gate 2,500 지상 29.2 → 55.6 dB).
- GPU 비용 +0.4 % (장면별 −0.3 ~ +1.8 %, 측정 잡음 수준).
- 0.1.0 과 다른 파일: DLL, `MeshShaderNative.cs`, 문서 / package.json. DLL `.meta` GUID 는 0.1.0 과 같다.

### 알려진 문제
- 0.1.0 에서 보고된 추가 라이트 셰이딩 오류는 지금 재현되지 않아 이 수정으로 고쳐졌는지 직접 확인하지 못했다. Indirect 화면이 Direct 와
  다르면 알려 주세요 (원인은 드라이버 쪽으로 추정, 미확정).

## [0.1.0] - 2026-11-30

첫 패키지. `Assets/_HuskyWork/MeshShader` 모듈 (2026-11-25 ~ 11-30 개발분) 을 UPM 패키지로 묶음.

### 추가
- D3D12 메시 셰이더 네이티브 플러그인 (`UnityMeshShader.dll`, Unity D3D12 커맨드 리스트에 `DispatchMesh` 기록) + MeshletAsset 빌더 / 검증기,
  `MeshletRenderer`, Convert To Meshlet Renderer 메뉴.
- 컬링: 프러스텀 / 노멀 콘 (AS), HiZ 오클루전 (2 단계). 클러스터 LOD (meshoptimizer clusterlod DAG, 화면 오차 τ 픽셀).
- GPU 인스턴싱 Direct / Indirect, 동적 인스턴스 (바뀐 범위만 업로드), 렌더러 자동 배칭.
- URP Lit 셰이딩 (URP 17.6 라이팅 코드 그대로), 메인 / 추가 라이트 그림자 (드리우기 / 받기), 알파 투 커버리지, 렌더링 레이어, 반사 프로브,
  포그, 레이트레이싱 그림자 (소프트 섀도 + 디노이즈), 모션 벡터, SSAO 프리패스, 커스텀 셰이더 (VegetationSSS).
- 샘플 Instance Wave (Burst 동적 인스턴스).
- 패키지 도구: `Source~/build_release.bat` (URP 기본 설정으로 릴리스 DLL), `Source~/Tools/make_package.py` (패키지 폴더 + tarball).

### 변경 (패키지 준비)
- 새 MeshletAsset 을 `Assets/Meshlets` 에 만듦 (패키지 폴더는 읽기 전용), `MeshShaderPaths.ToFullPath` 가 PackageCache 경로도 찾음.
- `MeshletAsset.sourceMesh` / `debugMesh` / `debugMaterial` 을 에디터 전용으로 (플레이어 빌드에 원본 메시가 들어가지 않음).
- URP 최대 라이트 수가 DLL 과 다르면 근사 Lit 으로 전환 + 경고 (`MeshletUrpLayout.MaxVisibleLights`).
- 배포 DLL 은 URP 기본 설정 (추가 라이트 최대 256) 으로 빌드.
- Unity 7 (7000.x) 에서 스냅샷 컴퓨트의 `unrecognized identifier 'VertexPositionInputs'` — Unity 7 에서만 Lighting.hlsl 앞에 Core.hlsl include
  (`UNITY_VERSION` 은 6000.6.9 = 60060009 형식이라 `>= 70000000` 으로 나눔).

### 검증
- URP 라이트 수 32 / 256: 같은 화면 (바이트 동일), 같은 비용 (점광원 31 개 숲 8.8 / 8.1 ms).
- Runtime / Editor / Samples / PlayerTest 를 에디터 · 플레이어 설정으로 csc 컴파일 — 오류 0.
- 자체 검사: 모든 파일 / 폴더 `.meta`, GUID 중복 없음, 모듈 경로 하드코딩 없음.

### 알려진 문제
- Indirect 드로우 (Indirect 인스턴싱 / 배칭 그룹) 가 프레임이 겹칠 때 추가 라이트 셰이딩이 틀릴 수 있음 (0.2.0 에서 그림자 쪽 수정).
- 깨끗한 프로젝트 설치 확인, 플레이어 빌드 크기 확인은 아직.

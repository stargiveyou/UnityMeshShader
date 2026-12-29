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
이 DLL 에는 아래 [Unreleased] 의 디퍼드 렌더러 지원과 meshlet 단위 HiZ 도 들어 있다. 사용법은 `USAGE.md`.
렌더러를 따로 그리거나 Direct 인스턴싱을 쓰는 장면은 드로우마다 넣던 배리어를 없애 GPU 시간이 크게 줄었다 (RTX 4080: Gate 60 개 4.50 → 0.27 ms).
Indirect 인스턴싱 렌더러가 많은 장면도 컬링을 패스 앞에 모아 크게 줄었다 (Gate 40 렌더러 × 25: 6.86 → 0.62 ms).
드로우를 준비하는 CPU 시간도 줄었다 (나무 76 렌더러 × 43 + 그림자, 드로우 2,028 개: 메인 스레드 8.6 → 1.4 ms, 렌더 스레드 10.9 → 2.5 ms).
렌더러가 많은 장면은 패스와 이벤트를 합쳐 한 번 더 줄었다 (Gate 200 렌더러 × 5: 메인 스레드 2.7 → 2.3 ms, 렌더 스레드 전체 5.0 → 3.5 ms).
읽지 않는 메시 셰이더 출력을 더 빼서 GPU 시간도 줄었다 (알파 클립 나무 1,000 그루: 카메라 전체 4.68 → 3.48 ms, 그림자를 켠 지면 시점 5.72 → 4.52 ms).

### 수정
- **이벤트 칸 (`NativeEventRing`) 이 넘쳐 에디터 / 플레이어가 죽을 수 있던 것** 두 가지.
  - 카메라 하나가 2,048 칸보다 많이 쓰면 (묶지 않은 렌더러 784 개) 렌더 스레드가 아직 읽지 않은 값을 덮었다. 이제 256 칸씩 늘리고, 뒤 카메라의 이벤트가
    실행된 것을 확인한 칸만 다시 쓴다 (새 export `HMS_GetLastEventData`).
  - 칸 번호가 int 라 2^31 번째 칸부터 버퍼 앞의 메모리에 썼다 (프레임당 300 칸, 60 fps 면 약 33 시간 뒤).
- **Meshlet Lit 셰이더를 쓴 MeshRenderer 가 Deferred / Deferred+ 에서 그려지지 않던 것** (그림자만 남았다). URP 는 디퍼드 카메라에서 불투명 물체를
  `UniversalGBuffer` 패스로만 그리는데 이 패스가 없었다. meshlet 과 같은 식 (`MeshletLitGBufferPack`) 으로 쓰는 GBuffer 패스를 더했다 (`MeshletLitGBufferPass.hlsl`). DLL 은 그대로다.
- **Meshlet Lit / Unlit 의 알파 클립이 그림자와 깊이에 적용되지 않던 것** (URP 17.7). URP 의 ShadowCaster / DepthOnly (Unlit 은 DepthNormalsOnly 도) 패스가 새로 부르는
  `SampleBaseMap` 이 없어 알파 클립 변형이 컴파일되지 않았다. 카메라 경로 (Forward / Deferred) 와는 관계없다.
- **URP 가 화면에 바로 그리는 카메라에서 meshlet 이 사라지던 것** (HDR, 후처리, MSAA, 렌더 스케일을 모두 끈 Forward / Forward+ 카메라). 플러그인은 중간 텍스처에만 그릴 수 있어
  패스가 조용히 빠졌다. 이제 meshlet 이 보이는 카메라에 중간 텍스처를 요청한다 (`requiresIntermediateTexture`). 타일 전용 (On-Tile) 모드의 렌더러는 예전과 같다.
- **Deferred / Deferred+ 의 Screen Space Shadows 에서 meshlet 그림자가 틀리던 것**: URP 가 meshlet 이 없는 깊이로 그림자를 만들어 meshlet 픽셀에 뒤쪽 배경의 그림자가 나왔다.
  이제 meshlet 을 그림자 거리까지 깊이 프리패스에 넣는다. Forward / Forward+ 는 섀도맵을 직접 읽으므로 바뀌지 않는다.
- **MSAA 카메라에서 화면 색을 읽는 기능에 meshlet 이 빠지던 것** (배경이 단색일 때): 플러그인이 MSAA 면에 직접 그린 것이 셰이더가 읽는 해상 (resolve) 사본에 반영되지 않았다.
  불투명 meshlet 뒤에 빈 래스터 패스를 하나 넣어 사본을 새로 만든다 (`Runtime/MeshletMsaaResolve.cs`). MSAA 를 끈 카메라에는 넣지 않는다.
- **Meshlet Lit / Unlit 에 Meta 패스가 없던 것**: 이 셰이더를 쓴 MeshRenderer 가 Surface Cache GI 와 라이트맵 굽기에서 빛을 튕기지 않았다. URP 의 Meta 패스 식을 그대로 부른다.

### 변경
- **드로우마다 넣던 배리어 제거**: 통계를 모으지 않는 드로우도 통계 버퍼를, 플러그인 인스턴스 버퍼를 쓰는 드로우는 그 버퍼까지 COMMON ↔ 셰이더 상태로 바꿨다.
  그때마다 GPU 가 앞 드로우를 기다렸다. 이제 통계 버퍼는 통계를 모으는 드로우만 바꾸고, 인스턴스 버퍼는 업로드할 때만 바꾼다
  (한 프레임에 두 번 업로드하면 새 버퍼에 옛 내용을 이어받는다).
- **Indirect 드로우를 패스 앞에서 한꺼번에 컬링** (2026-12-25, `Runtime/MeshletPrepare.cs`, 플러그인 `PrepareDraws`): 렌더러마다 컬링 CS / 복사 / 상태 전환이 드로우 사이에 끼어
  GPU 가 매번 앞 드로우를 기다렸고, HiZ 는 드로우를 셋으로 나눠 그것을 세 번 했다. 이제 카메라에서 같은 단계 (패스 종류 + 이벤트) 의 렌더러들을 이벤트 하나로 컬링하고,
  드로우는 `ExecuteIndirect` 만 한다. 색 / G 버퍼 (HiZ 1차, 2차), 그림자, SSAO 프리패스, 모션 벡터에 모두 적용된다. 그림은 픽셀까지 같다.
  - `MeshletPrepare.enabled` (기본 켬): 끄면 드로우마다 컬링한다. 예전 DLL 이거나 진단 플래그를 켜도 그렇다.
  - 컬링 결과는 렌더러마다 하나씩 두던 버퍼 대신 단계마다 하나인 버퍼에 쓴다 (프레임마다 돌려 쓰고, 120 프레임 동안 쓰지 않으면 해제). 렌더러의 컬링 버퍼는 드로우마다 컬링할 때만 만든다.
- **드로우 준비 CPU 시간 줄이기** (2026-12-25, `Runtime/MeshletCameraCache.cs`, `Runtime/MeshletDrawList.cs`, 플러그인 `DrawMeshletList`). 그림은 픽셀까지 같다.
  - 메인 스레드: 카메라가 정하는 값 (행렬, URP 입력, 그림자 캐스케이드, 머티리얼 값과 텍스처) 을 렌더러와 패스마다 다시 구하지 않고 카메라마다 한 번만 구한다.
    드로우 값은 관리 배열을 거치지 않고 이벤트 칸에 바로 쓴다 → 프레임마다 생기던 GC 할당 (드로우 2,000 개에 13 MB) 이 1 KB 아래로 줄었다. 인스펙터의 상태 글은 읽을 때 만든다.
  - 렌더 스레드: 렌더러의 패스 하나를 플러그인 이벤트 하나로 넘긴다 (새 export `HMS_GetListEventId`). 리소스 상태 요청은 리소스마다 한 번, 바인딩은 앞 드로우와 달라진 것만 한다.
    디스크립터는 프레임마다 머티리얼 / 카메라 / 버퍼별로 한 번만 만들고 드로우의 테이블은 복사로 만든다.
  - 드로우 슬롯 4,096 개가 모두 GPU 에 있으면 드로우를 건너뛰지 않고 가장 오래된 프레임을 기다린다 (한 프레임이 4,096 개를 넘으면 예전처럼 건너뛴다).
  - `MeshletEvents.lists` (기본 켬): 끄면 드로우마다 이벤트를 하나씩 넣는다. 예전 DLL 도 그렇게 그린다.
  - `MeshletUrpLighting.FillPerDraw` / `WritePerDraw(byte[])` 를 없앴다. 런타임 어셈블리는 이제 unsafe 코드를 쓴다 (`allowUnsafeCode`, 프로젝트 설정은 필요 없다).
- **화면에 보일 그림자만 캐스케이드에 그리기** (2026-12-27, `Runtime/MeshletShadowCulling.cs`): 메인 라이트 그림자를 그릴 때 캐스케이드 타일의 측면 4 평면으로만 물체를 골라, 카메라 뒤에 있어
  그림자가 화면에 닿지 않는 물체와 앞 캐스케이드가 그림자를 맡은 가까운 물체까지 캐스케이드마다 다시 그렸다. 이제 캐스케이드를 읽는 픽셀이 있는 카메라 절두체 조각을 빛 쪽으로 민 부피 밖의 물체는 그리지 않는다.
  화면은 같고, 섀도맵에서 아무도 읽지 않는 자리만 빈다. C# 만 바뀌었고 (컬링 평면의 값) DLL 은 그대로다.
  - 조각을 넓히는 거리: URP 소프트 섀도 커널, 깊이 / 노멀 바이어스, Unity 7 의 커널 크기 설정, PCSS 반그림자, 캐스케이드 블렌딩 구간, TAA 지터.
  - URP 의 Screen Space Shadows 는 렌즈 시프트가 있는 카메라에서 시프트를 뺀 역행렬로 위치를 되살려, 화면 밖일 수도 있는 다른 점의 그림자를 읽는다 (URP 의 문제, 6000.7.1f1 에서 확인. meshlet 이 없어도 그림자가 어긋난다).
    이 기능이 켜져 있으면 그 점까지 넣어, 어긋난 그림자도 컬링을 켜고 끈 것이 같다.
  - 쓰지 않는 경우 (예전처럼 그린다): Unity 7 볼륨 안개 (섀도맵 전체를 흐려서 읽는다), 일반적인 원근 / 직교가 아닌 투영, 렌즈 시프트처럼 비대칭인 절두체에서
    캐스케이드 구가 차례로 포개지지 않을 때 (URP 의 `ComputeCascadeIndex` 가 다른 캐스케이드를 고르는 픽셀이 생긴다). `MeshletShadows.receiverCullingSkipped` 가 이유를 준다.
  - `MeshletShadows.receiverCulling` (기본 켬): 직접 만든 패스가 섀도맵을 화면 밖의 점이나 URP 보다 넓은 필터로 읽으면 끈다.
  - 점 / 스폿 라이트의 그림자는 예전과 같다.
- **읽지 않는 메시 셰이더 출력 더 빼기** (2026-12-26). 그림은 같다. 메시 셰이더의 출력 시간은 선언한 출력 성분 수를 따르므로 셰이더가 읽지 않는 출력을 뺀 변형을 더했다. 켜고 끄는 설정은 없다.
  - LOD 크로스페이드가 꺼져 있으면 (기본값) 알파 클립 드로우도 페이드 정보 (삼각형 속성) 를 내보내지 않는다 (`HMS_NO_FADE`). 선언한 출력: 그림자 −25 %, 모션 벡터 −12 %, 색 / G 버퍼 / SSAO 프리패스 −11 %.
    커스텀 셰이더는 그림자와 모션 벡터만 줄어든다 (색 패스는 삼각형 번호를 읽는다).
  - 노멀맵, 디테일, 패럴랙스를 쓰지 않는 표준 머티리얼은 색 / G 버퍼 / SSAO 프리패스에서 탄젠트를 내보내지 않는다 (`HMS_NO_TANGENT`). 선언한 출력 −25 %.
  - `MeshletDrawParams.k_DrawFlagNoLodFade` / `k_DrawFlagNoTangent` 로 C# 이 알리고 플러그인이 고른다. 예전 DLL 은 이 값을 무시하고 예전처럼 그린다. 셰이더 변형 32 개가 늘었다.
  - 진단: `HMS_SetPerfDiag` 14 (둘 다 예전 그대로), 15 (탄젠트만 그대로). `Source~/Tests/outputReduceTest.cs` (화면, 노멀, 모션 벡터, G 버퍼가 바이트까지 같은가), `Source~/Tests/outputPerf.cs` (GPU 시간).
- **렌더러들의 패스를 하나로 합치기** (2026-12-27, `Runtime/MeshletPasses.cs`): 렌더러마다 넣던 URP 패스와 플러그인 이벤트를, 카메라에서 종류 (그림자, 깊이-노멀 프리패스, G 버퍼, 색, 모션 벡터, 투명) 와
  이벤트가 같으면 하나로 합친다. 렌더러가 많을 때 두 스레드가 패스마다 쓰던 시간이 줄어든다. 그림은 픽셀까지 같다. C# 만 바뀌었고 DLL 은 그대로다.
  - 같은 종류 안의 그리는 순서는 예전과 같다 (투명은 뒤에서 앞으로). `passEvent` 가 다른 렌더러는 따로 그린다. 다른 종류가 같은 이벤트에 있으면 렌더러마다 번갈아 돌던 것이 종류마다 모인다.
  - GPU 샘플러 이름: 합친 패스는 `Meshlet Color`, `Meshlet GBuffer`, `Meshlet Shadows` 등이다. 그 패스에 렌더러가 하나뿐이면 예전처럼 `Meshlet <오브젝트>`.
    `MeshletRenderer.samplerName` 은 지금 그리는 패스의 이름을, 새 `samplerRendererCount` 는 함께 그린 렌더러 수를 준다. 인스펙터의 GPU 시간은 그 렌더러들의 합이다.
  - `MeshletPasses.merge` (기본 켬): 끄면 렌더러마다 패스를 하나씩 넣는다.
- **`MeshletRenderer.collectStats` 기본값 끔**. 저장된 씬 / 프리팹에는 켜진 값이 남아 있으므로, 빌드한 플레이어에서는 `MeshletRenderer.collectStatsInPlayer = true` 를
  넣어야 통계를 모은다. 통계만 다른 렌더러들도 이제 한 그룹으로 묶고, 멤버 중 하나라도 켰으면 그룹 전체를 센다.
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
- **"Meshlet 셰이더 만들기" 창** (2026-12-29, `Tools > HuskyWork > Meshlet > Create Meshlet Shader`): 직접 만든 셰이더와 Shader Graph 를 meshlet 에 연결한다. 프로퍼티를 읽어 텍스처 슬롯과 파라미터를
  배정하고, 표면 함수 HLSL 과 머티리얼을 읽는 C# 을 만들고, 에디터를 켠 채로 DLL 을 빌드해 컴파일 오류를 콘솔에 파일과 줄 번호로 보여 준다. 사용법은 `USAGE.md` 12장.
  - 프로젝트의 셰이더 (ID 32 ~ 63) 는 모듈 밖의 폴더 (기본 `Assets/MeshletShaders`) 에 둔다. `build.bat` 이 그 폴더를 읽고 모듈에는 아무것도 쓰지 않는다. 모듈의 셰이더는 1 ~ 31 이다.
  - 새 export `HMS_GetShaderName`: C# 이 로드한 DLL 에 셰이더가 들어 있는지 확인한다. 없으면 오류를 남기고 표준 Lit 으로 그린다. 이 export 가 없는 예전 DLL 은 모듈의 셰이더만 있는 것으로 본다
    → 저장소의 DLL 은 새로 빌드하지 않았다.
  - 창으로 빌드한 DLL 은 `UnityMeshShaderU7_Project` / `U67_Project` 다. 다른 이름의 DLL 을 쓰던 프로젝트는 그 이름을 이어 쓴다. `make_package.py` 는 `_Project` DLL 을 넣은 패키지를 오류로 알린다.
  - `build.bat`: `HMS_KEEP_DLLS=1` 이면 예전 DLL 을 지우지 않는다. `HMS_PROJECT_SHADERS=0` 이면 프로젝트의 셰이더를 넣지 않는다 (`build_release.bat`).
  - 정점을 움직이는 계산과 Shader Graph 노드의 자동 변환은 없다.
  - `Source~/Tests/CustomShader` (예제 눈 셰이더와 옮긴 함수), `customShaderToolCreate.cs`, `customShaderToolCompare.cs` (연결한 예제를 MeshRenderer 와 비교).
- **Parallax Occlusion Mapping** (2026-12-26, `Shaders/MeshletLit/MeshletLitParallax.hlsl`): `HuskyWork/Meshlet Lit` 의 선택 옵션 (`Parallax Occlusion`, 기본 꺼짐). 지금까지의 패럴랙스는
  URP Lit 처럼 높이를 한 번만 읽어 UV 를 옮겼다. 켜면 시선을 따라 높이 맵과 만나는 곳을 찾아, 튀어나온 곳이 뒤를 가리고 비스듬히 봐도 깊이가 유지된다.
  - 색 (Forward / G 버퍼) 과 깊이-노멀 프리패스에 적용한다. 네이티브 PS 와 Unity 셰이더가 같은 파일을 쓴다.
  - 높이 1 (흰색) = 폴리곤 면, 0 = 가장 깊은 곳. 깊이는 기존 `_Parallax` (텍스처 한 장의 폭에 대한 비율, 0.08 이면 1 m 타일에서 8 cm).
  - `Max Steps` (`_ParallaxSteps`, 4 ~ 64, 기본 32) 는 상한이다. 실제로는 파인 깊이가 화면에서 차지하는 픽셀 수 (확대됐으면 텍셀 수) 만큼만 읽고, 1 픽셀이 안 되는 먼 곳에서는 읽지 않는다.
  - 표면 텍스처는 옮기기 전 UV 의 그래디언트로 읽는다 → 가려진 경계에서 밉이 튀지 않는다.
  - 키워드 `_PARALLAX_OCCLUSION`, 네이티브는 `shaderParams[6].x` (표준 Lit 이 쓰지 않던 칸) → `MeshletDrawData` 크기와 플러그인 C++ 은 그대로다. 셰이더가 바뀌었으므로 DLL 은 새로 빌드했다.
- **URP Screen Space Reflection** (2026-12-25, `Runtime/MeshletUrpFeatures.cs`): 불투명 meshlet 이 SSR 에 비치고 스스로도 반사를 받는다. 깊이-노멀 프리패스가 노멀 텍스처의 알파에
  매끄러움을 쓰고 (URP `_WRITE_SMOOTHNESS`), 색 / G 버퍼 셰이더가 URP 와 같은 식으로 반사 프로브와 섞는다. 이전 프레임을 쓰는 설정이면 모션 벡터도 SSR 앞에 그린다.
  Before / After Opaque, Forward / Deferred 를 모두 지원한다. 머티리얼의 `_SCREENSPACEREFLECTIONS_OFF` 를 읽는다. 투명 meshlet 은 받지 않는다.
- **Surface Cache GI** (2026-12-25, Unity 7 만): 불투명 meshlet 이 SH 대신 URP 의 화면 공간 간접광을 받는다. C# 은 `UNITY_7000_0_OR_NEWER`, 셰이더는 `UNITY_VERSION >= 70000000` 으로
  나눠 Unity 6 빌드에는 들어가지 않는다 (6000.7 의 URP 에도 기능은 있지만 meshlet 은 받지 않는다).
  - meshlet 이 주변의 간접광을 가리고 튕긴다 (`Runtime/MeshletSurfaceCacheGI.cs`): URP 는 씬의 MeshRenderer 만 모으므로, 에셋에서 만든 메시로 그려지지 않는 MeshRenderer 를 짝으로 세운다.
    LOD 에셋은 거친 컷을 쓴다. GI 가 켜진 카메라가 있을 때만 만들고, 렌더러마다 `surfaceCacheGIContribution` 으로 끈다. GPU 인스턴싱 렌더러는 넣지 않는다.
- Meshlet Lit 셰이더에 같은 기능 (`_SCREEN_SPACE_REFLECTION`, `_SCREEN_SPACE_IRRADIANCE`, `_WRITE_SMOOTHNESS`) 과 `Screen Space Reflections` 토글을 더했다.
- **Unity 7 내장 PCSS 그림자** (2026-12-24): URP 에셋에서 PCSS 를 켜고 소프트 섀도 품질이 High 인 라이트에 URP 와 같은 필터를 쓴다 (주광 / 스폿 / 포인트). 에셋에서 끄면 예전 필터 그대로. `U7` DLL 을 다시 빌드했다.
  - Unity 6 (6000.x) 에는 적용하지 않는다: 셰이더 `UNITY_VERSION >= 70000000` (`MeshletUrpKeywords.hlsl` 한 곳), C# `UNITY_7000_0_OR_NEWER`. 6000.7.1f1 로 빌드한 셰이더 90 개는 적용 전과 바이트까지 같아 `U67` DLL 은 그대로 둔다.
  - `U7` 의 섀도맵 비교를 Unity 와 같은 GREATER (깊이가 같으면 그림자) 로 바꿨다 (PCSS 를 꺼도 적용). GREATER_EQUAL 이면 스폿 라이트 PCSS 의 반그림자가 원본보다 밝다.
  - 원본 MeshRenderer 와 비교 (7000.0.0b2, URP Lit 평면, Forward+ / Deferred+, 캐스케이드 1 / 4 / 스폿 / 포인트): PCSS 켬 84 dB 이상, 끔 90 dB 이상, D3D12 디버그 레이어 오류 0. 드로우별 배리어를 없앤 코드와 합친 `U7` DLL 로 다시 잰 값도 같다 (켬 84.6 dB, 끔 90.8 dB 이상).
  - GPU 시간 (RTX 4080, 1920x1080, Forward+, Gate 60 개 + 주광 그림자, 카메라 전체): 끔 약 0.43 ms, 켬 약 0.57 ms (+0.13 ~ 0.16 ms). 측정이 흔들려 다섯 번 중 앞의 세 번만 쓴 대략의 값이다.
  - `U7` DLL 은 URP 예제의 `Assets/SharedAssets/Shaders/HLSL/CustomFunctionNodes.hlsl` 이 있는 프로젝트에서 빌드해야 한다. 없으면 빌드는 되지만 VegetationSSS 의 추가 라이트 산란이 빠진다.
- `MeshletVertexPacking.enabled` (기본 켬): 실행 중에 끄면 예전 48 bytes 정점으로 다시 올린다 (비교 / 진단용).
- `Source~/Tests/msBottleneckDiag.cs`: 변형 번호 + 200 = 압축 끔. `variants=0,200` 이면 같은 세션에서 GPU 시간, 버퍼 크기, 화면 차이를 비교한다.
- `Source~/Tests/cpuPerf.cs` (CPU 시간이 메인 / 렌더 스레드의 어디서 나오는가). 메인 스레드 구간은 스크립팅 정의 `HMS_CPU_TIMING` 이 있을 때만, 렌더 스레드 구간은
  진단 플래그 32 (`MeshShaderNative.k_DebugCpuTiming`) 를 켠 동안만 센다.
- `Source~/Tests/prepareTest.cs` (모아서 컬링한 것과 드로우마다 컬링한 것의 화면 / 통계 비교), `Source~/Tests/indirectPerf.cs` (Indirect 의 GPU 시간이 어디서 나오는가).
- `Source~/Tests/passMergeTest.cs` (패스를 합친 것과 렌더러마다 넣은 것의 화면 / 통계 / 이벤트 수 비교). `cpuPerf.cs` 에 합치기를 끈 변형 `P` 와 카메라 전체의 렌더 스레드 시간을 더했다.
- `Source~/Tests/eventRingTest.cs` (이벤트 칸이 넘칠 때), `Source~/Tests/drawBarrierPerf.cs` (드로우마다 넣던 배리어와 통계의 GPU 시간). 진단 플래그 16
  (`MeshShaderNative.SetDebugFlags`) 이 예전 배리어를 되살린다.
- `Source~/Tests/shadowCullTest.cs` (화면에 보일 그림자만 그린 것과 모두 그린 것의 화면 비교: 무작위 카메라와 태양, 그림자 설정 17 가지), `Source~/Tests/shadowCullPerf.cs` (그 GPU 시간).

### 검증
- **화면에 보일 그림자만 캐스케이드에 그리기** (7000.0.0b2 / 6000.7.1f1, RTX 4080, `shadowCullTest.cs`, `shadowCullPerf.cs`).
  - 화면: Forward+ 와 Deferred+ 에서 설정마다 무작위 카메라와 태양 32 자세를 켜고 끈 그림이 바이트까지 같다 (16 비트 float, 7000.0.0b2 32 가지 1,024 쌍, 6000.7.1f1 24 가지 768 쌍). D3D12 디버그 레이어 오류 0 (7000.0.0b2).
  - 패스 합치기와 함께: 두 버전에서 `shadowCullTest.cs` 의 주요 설정 448 쌍과 `passMergeTest.cs` 통과. 합친 그림자 패스 하나에 렌더러 16 개가 들어간다.
  - 확인하지 못한 것: Unity 7 볼륨 안개 (7000.0.0b2 의 URP 에는 `VOLUMETRIC_FOG` 가 꺼져 클래스가 없다).
  - GPU 시간 (ms, 끔 → 켬, 7000.0.0b2 Forward+, 1920x1080, 그림자 150 m, 캐스케이드 4 개, 태양 고도 45 도, 에디터 Play 모드, 6 번 반복의 중앙값):

    | 내용 | 시점 | 그림자 패스 | 카메라 전체 |
    |---|---|---|---|
    | 나무 1,000 그루, LOD 끔 | 지면, 숲 끝 | 2.46 → 0.95 | 4.55 → 3.04 |
    | | 지면, 숲 한가운데 | 2.20 → 1.05 | 3.58 → 2.56 |
    | | 공중 40 m | 2.44 → 0.71 | 4.65 → 2.92 |
    | 나무 3,000 그루, LOD 켬 | 지면, 숲 끝 | −54 % | −20 % |
    | | 지면, 숲 한가운데 | −58 % | −28 % |
    | | 공중 40 m | −70 % | −21 % |
    | Gate 1,000 개, LOD 끔 | 지면, 끝 | −60 % | −24 % |
    | | 지면, 한가운데 | −60 % | −30 % |
    | | 공중 40 m | −72 % | −19 % |

    아래 두 내용은 GPU 클럭이 흔들려 비율만 적는다 (켬과 끔을 번갈아 재서 비율은 맞다). 그림자 거리 밖의 높은 곳에서 전체를 내려다보면 그림자가 없어 차이도 없다.
    Deferred+ 와 6000.7.1f1 도 그림자 패스의 비율이 같다 (−55 ~ −72 %). 3840x2160 에서는 그림자 패스가 그대로 줄고 (나무 3,000 그루, 지면 한가운데 1.54 → 0.65), 카메라 전체는
    나무 두 내용에서 −13 ~ −28 % 다.
- Unity 7000.0.0b2 와 6000.7.1f1, RTX 4080 (621.47), D3D12, Forward+, 1920x1080, 에디터 Play 모드. PR 2 만 있는 빌드와 PR 1 을 합친 빌드의 p10 비교 (표는 PR 1):
  LOD 켬 (Forest) 색 / 그림자 −1 ~ −4 %, 색 LOD 끔 0 ~ −4 %, 그림자 LOD 끔 0 ~ +1 %, 모션 벡터 LOD 끔 +0.2 ~ +1 %, LOD 켬 0 ~ −1 %.
- 올라간 버퍼 크기 (LOD 에셋): Gate 1,394,672 → 736,708, Cherry 5,615,636 → 2,996,412, Cliff 745,708 → 445,648, Hull 1,952,924 → 1,040,016 bytes.
- 압축을 끄면 19 장면이 이전 빌드와 픽셀까지 같다. 켜면 Cherry 근접 43.3 dB (7000.0.0b2) / 40.7 dB (6000.7.1f1), 나머지는 52 dB 이상. 레이트레이싱 그림자 정상 (7000.0.0b2).
- SSAO 볼륨 강도가 0 이거나 렌더러가 깊이 제한 너머면 프리패스가 빠진다 (두 버전, 프레임당 meshlet 드로우 8 → 4).
- **디퍼드 / HiZ 와 합친 빌드** (저장소의 `U7` / `U67` DLL, 7000.0.0b2 / 6000.7.1f1, RTX 4080). 두 버전 모두 통과, 그려야 할 드로우의 네이티브 실패 0:
  - 압축을 켠 채 `gbufferTargetsTest.cs`, `gbufferLitTest.cs`, `gbufferPassTest.cs` (서브메시 나누기 포함), `hizMeshletTest.cs`. 압축을 끈 채 `gbufferLitTest.cs` 를 뺀 세 가지.
  - MeshRenderer 와 비교한 최종 화면의 가장 낮은 값: Deferred+ 66.1 / 66.3 dB, Forward+ 61.2 / 60.3 dB. `gbufferPassTest.cs` 는 압축을 켜면 66.1 / 66.2 dB, 끄면 72.0 / 71.2 dB (클리어코트, 나머지는 80 dB 이상).
    아래 [Unreleased] 의 77 ~ 86 dB 는 압축이 없는 빌드의 값이다. HiZ 켬 / 끔은 압축과 관계없이 픽셀까지 같다.
  - Windows 플레이어의 모션 벡터 (`MeshletPlayerMotionTest.cs`): MeshRenderer 와 최대 0.020 픽셀 차이.
  - D3D12 디버그 레이어 (7000.0.0b2, `gbufferPassTest.cs` / `hizMeshletTest.cs`): 오류 0.
  - 합친 빌드의 GPU 시간은 따로 재지 않았다 (위와 아래의 시간은 각 변경을 따로 잰 값).
- **드로우별 배리어와 통계** (`drawBarrierPerf.cs`, RTX 4080, 1920x1080, 에디터 Play 모드 `-batchmode`, 카메라 전체 GPU 시간 ms, 위에서 내려다본 시점).
  예전 기본값 = 통계 켬 + 드로우별 배리어. 예전 방식과 지금의 화면은 모든 장면에서 픽셀까지 같다.

  | 장면 | 예전 기본값 | 통계만 끔 | 지금 |
  |---|---|---|---|
  | 7000.0.0b2 Forward+, Gate 60 개 따로 | 4.50 | 4.12 | 0.27 |
  | 7000.0.0b2 Forward+, Cliff 300 개 따로 | 7.35 | 5.85 | 0.37 |
  | 7000.0.0b2 Forward+, Gate 60 개 따로 + 그림자 | 8.97 | 8.56 | 0.48 |
  | 7000.0.0b2 Forward+, Gate 40 렌더러 × 25 Direct | 3.06 | 2.64 | 0.58 |
  | 7000.0.0b2 Forward+, Gate 40 렌더러 × 25 Indirect | 7.11 | 6.75 | 6.95 |
  | 7000.0.0b2 Forward+, 위 + 그림자 | 6.87 | 6.60 | 6.60 |
  | 7000.0.0b2 Deferred+, Gate 60 개 따로 | 4.55 | 4.11 | 0.35 |
  | 7000.0.0b2 Deferred+, Gate 40 렌더러 × 25 Direct | 3.81 | 3.25 | 0.79 |
  | 6000.7.1f1 Forward+, Gate 60 개 따로 (URP Lit 머티리얼) | 4.81 | 4.41 | 0.34 |
  | 6000.7.1f1 Forward+, Cliff 300 개 따로 (URP Lit 머티리얼) | 10.91 | 9.64 | 0.40 |
  | 6000.7.1f1 Forward+, Gate 40 렌더러 × 25 Direct (URP Lit 머티리얼) | 3.60 | 3.30 | 0.73 |

  Indirect 의 차이는 측정 오차 안이다. 6000.7.1f1 의 Cliff 는 편차가 컸다 (통계만 끔 6.2 ~ 10.9 ms).
- 이벤트 칸과 인스턴스 버퍼 (7000.0.0b2 / 6000.7.1f1): `eventRingTest.cs` (따로 그린 렌더러 784 개, 카메라당 2,352 칸), `dynTest.cs`, `gbufferPassTest.cs`, `hizMeshletTest.cs` 통과, 네이티브 실패 0.
  D3D12 디버그 레이어 (7000.0.0b2, `eventRingTest.cs` / `dynTest.cs` / `hizMeshletTest.cs`): 오류 0. 새 DLL 로 플레이어를 빌드해 보지는 않았다.
- **드로우별 배리어 제거와 PCSS 를 합친 `U7` DLL** (저장소의 DLL, 7000.0.0b2): 위 네 테스트 통과. D3D12 디버그 레이어 (`eventRingTest.cs` / `gbufferPassTest.cs` / PCSS 비교) 오류 0.
  예전 기본값 → 지금: Gate 60 개 따로 4.09 → 0.25 ms, Gate 40 렌더러 × 25 Direct 2.89 → 0.55 ms.
- **Indirect 를 한꺼번에 컬링** (`indirectPerf.cs`, RTX 4080, 1920x1080, 에디터 Play 모드 `-batchmode`, 카메라 전체 GPU 시간 ms 의 중앙값). 예전 = `MeshletPrepare.enabled` 끔, Direct = 같은 배치를
  HiZ 없이 Direct 로. 그림자는 지면 시점에서 캐스케이드 4 개. 다섯 방식의 화면은 모든 장면에서 픽셀까지 같다.

  | 장면 | 예전 | 지금 | HiZ 끔: 예전 | HiZ 끔: 지금 | Direct |
  |---|---|---|---|---|---|
  | 7000.0.0b2 Forward+, Gate 40 렌더러 × 25 | 6.86 | 0.62 | 4.14 | 0.50 | 0.54 |
  | 7000.0.0b2 Forward+, Gate 200 × 5 | 33.33 | 1.08 | 20.00 | 0.78 | 0.63 |
  | 7000.0.0b2 Forward+, Gate 1 × 1000 | 0.98 | 0.85 | 0.86 | 0.79 | 0.78 |
  | 7000.0.0b2 Forward+, Cherry 76 × 43, LOD 없음 | 24.17 | 16.67 | 20.10 | 16.93 | 16.92 |
  | 7000.0.0b2 Forward+, Gate 40 × 25 + 그림자 | 13.42 | 0.91 | 9.75 | 0.98 | 1.34 |
  | 7000.0.0b2 Forward+, Cherry 77 × 40 + 그림자 | 28.85 | 5.02 | 22.78 | 5.27 | 8.26 |
  | 7000.0.0b2 Forward+, Cherry 76 × 43, LOD 없음 + 그림자 | 31.10 | 11.15 | 30.68 | 16.46 | 17.58 |
  | 7000.0.0b2 Deferred+, Gate 40 × 25 | 6.90 | 0.70 | 4.22 | 0.57 | 0.60 |
  | 6000.7.1f1 Forward+, Gate 40 × 25 (URP Lit 머티리얼) | 8.13 | 0.70 | 5.05 | 0.58 | 0.62 |
  | 6000.7.1f1 Forward+, Cherry 76 × 43, LOD 없음 + 그림자 (URP Lit 머티리얼) | 29.85 | 9.05 | 26.12 | 11.87 | 15.33 |

  - 메인 스레드 시간은 3 ~ 17 % 만 줄었다 (Gate 40 × 25: 7.4 → 6.2 ms, 드로우마다 약 12 µs, 에디터). 이제 그림자가 없는 Cherry (LOD 없음) 말고는 모두 CPU 가 GPU 보다 오래 걸린다.
  - 그리는 동안의 컬링 버퍼 (7000.0.0b2, 지면 시점): 1.6 ~ 1.8 MB, Cherry 77 × 40 + 그림자 14.5 MB.
  - 두 버전에서 `prepareTest.cs` (25 경우 × 16 프레임), `hizMeshletTest.cs`, `gbufferPassTest.cs`, `gbufferTargetsTest.cs`, `dynTest.cs`, `eventRingTest.cs` 통과. `indirectInFlightTest.cs` 와 `addShadowTest.cs` 는
    7000.0.0b2 에서 예전 방식과 값이 같다. D3D12 디버그 레이어 (7000.0.0b2, `prepareTest.cs` / `hizMeshletTest.cs`): 오류 0. 이 DLL 로 플레이어를 빌드해 보지는 않았다.
- **Meshlet Lit / Unlit 셰이더** (`gbufferLitTest.cs` / `gbufferPassTest.cs`, 7000.0.0b2 / 6000.7.1f1, RTX 4080): URP Lit MeshRenderer 와 셰이더만 바꾼 MeshRenderer 의 최종 화면이
  Deferred+ / Deferred / Forward+ 에서 99.0 dB (같음), 알파 테스트는 98.7 dB 이상. 고치기 전 (7000.0.0b2) 은 Deferred+ 5.4 ~ 12.8 dB, Forward+ 알파 테스트 47.4 / 48.9 dB. 두 버전에서 모든 패스가 알파 테스트 켬 / 끔으로 컴파일된다.
  클리어코트를 켠 Meshlet Lit 은 Complex Lit 과 25.0 / 25.9 dB (아래 알려진 문제).
- **URP 화면 공간 기능과 백버퍼 카메라** (`screenFeaturesTest.cs`, 저장소의 `U7` / `U67` DLL, 7000.0.0b2 / 6000.7.1f1, RTX 4080): MeshRenderer 와 비교한 최종 화면. 두 버전 모두 통과, 네이티브 실패 0.
  - 화면에 바로 그리는 카메라 65 dB 이상. SSR 은 MSAA 없이 65 dB 이상 (Before / After Opaque, Forward+ / Deferred+ / Deferred, 시간 필터, 접촉 하드닝), MSAA 4x 는 70.0 / 71.6 dB,
    MSAA 4x + After Opaque 는 46.1 / 45.2 dB (가장자리와 바닥 반사의 점 무늬). HiZ 를 켜고 끈 화면은 SSR 이 있어도 픽셀까지 같다.
  - Screen Space Shadows: Deferred+ / Deferred 65 dB 이상 (그림자 거리 4 m 포함), Forward+ 57.4 / 55.7 dB.
  - Surface Cache GI (7000.0.0b2): 54.7 dB (Forward+), 53.1 dB (Deferred+). MeshRenderer 를 두 번 그린 것끼리도 53.0 / 53.4 dB 다. 간접광을 받기만 하면 41.4 / 41.0 dB, LOD 에셋은 49.4 / 51.3 dB.
  - Meta 패스의 출력은 URP Lit / Unlit 과 같다 (머티리얼 11 개, 두 버전). Meshlet Lit 의 Meta 변형 192 개가 모두 컴파일된다.
  - `gbufferPassTest.cs`, `hizMeshletTest.cs` (두 버전), 플레이어의 모션 벡터 (7000.0.0b2, SSR 렌더러 2 개 포함, 최대 0.020 픽셀 차이) 통과. D3D12 디버그 레이어 (7000.0.0b2) 오류 0.
  - 빌드한 플레이어의 Surface Cache GI 와 이 기능들의 GPU 시간은 확인하지 않았다.
- **드로우 준비 CPU 시간** (`cpuPerf.cs`, 저장소의 `U7` / `U67` DLL, RTX 4080 / i9-13900K, 1920x1080, 에디터 Play 모드 `-batchmode -force-gfx-mt -releaseCodeOptimization`, 프레임당 ms). 메인 = 카메라 한 번 그리는 시간에서
  meshlet 이 없을 때를 뺀 값, 렌더 = 렌더 스레드에서 플러그인이 쓴 시간. 디퍼드와 모션 벡터를 켠 장면도 비슷하다.

  | 장면 (드로우 수) | 메인, 예전 → 지금 | 렌더, 예전 → 지금 |
  |---|---|---|
  | 7000.0.0b2, Gate 40 렌더러 × 25 Indirect (468) | 1.84 → 0.65 | 3.07 → 1.03 |
  | 7000.0.0b2, Gate 200 × 5 Indirect (2,016) | 7.02 → 1.56 | 12.47 → 4.39 |
  | 7000.0.0b2, Cherry 76 × 43 Indirect, LOD 끔 + 그림자 (2,028) | 8.61 → 1.42 | 10.95 → 2.53 |
  | 7000.0.0b2, Gate 60 개 따로 + 그림자 (880) | 4.95 → 1.01 | 3.41 → 0.81 |
  | 6000.7.1f1, Gate 40 × 25 Indirect (468) | 3.82 → 0.62 | 2.97 → 0.91 |
  | 6000.7.1f1, Cherry 76 × 43 Indirect, LOD 끔 + 그림자 (2,028) | 14.57 → 1.63 | 10.01 → 1.97 |
  | 6000.7.1f1, Gate 60 개 따로 + 그림자 (880) | 7.31 → 1.06 | 3.38 → 0.67 |

  - 예전과 지금의 그림은 비교한 25 쌍이 모두 픽셀까지 같다. 새 C# 에 예전 DLL 을 넣어도 같다 (7000.0.0b2).
  - 두 버전에서 D3D12 디버그 레이어를 켜고 `prepareTest.cs`, `hizMeshletTest.cs`, `gbufferPassTest.cs`, `gbufferTargetsTest.cs`, `dynTest.cs`, `eventRingTest.cs`, `indirectInFlightTest.cs`,
    `addShadowTest.cs`, `shadowCasterTest.cs`, `screenFeaturesTest.cs`, `batchTest.cs`: 이상 없음, 레이어 오류 0. `MeshletEvents.lists` 를 끈 것은 앞의 셋만 7000.0.0b2 에서 확인했다.
  - 7000.0.0b2 Windows 플레이어 (D3D12, PlayerTest 씬): 48 초 동안 드로우 130 만 개, 실패 0, 로그 오류 0. 플레이어의 CPU 시간은 재지 않았다.
- **읽지 않는 메시 셰이더 출력 빼기**, 화면: `outputReduceTest.cs` 의 118 경우 (머티리얼 13 가지 + VegetationSSS, Forward+ / Deferred+, 크로스페이드 켬 / 끔, 정점 압축 켬 / 끔, 렌더링 레이어) 에서
  최종 화면, 노멀, 모션 벡터, G 버퍼가 예전 출력과 바이트까지 같다 (7000.0.0b2 / 6000.7.1f1). `gbufferLitTest.cs` (두 버전), `lodFadeTest.cs` / `gbufferPassTest.cs` (7000.0.0b2) 통과.
  D3D12 디버그 레이어 (7000.0.0b2, `outputReduceTest.cs`) 오류 0. 예전부터 있던 셰이더 93 개는 바이트까지 그대로다. 변형 때문에 DLL 이 `U7` 0.82 MB, `U67` 0.68 MB 커졌다.
- 같은 변경의 GPU 시간 (`outputPerf.cs`, RTX 4080, 1920x1080, 에디터 Play 모드 `-batchmode`, 10 번 번갈아 잰 비율의 중앙값, 예전 출력 = 1).
  전경은 위에서 내려다본 시점이고 그림자 거리 (150 m) 밖이라 그림자 패스가 없다. Cherry 는 모두 그림자를 켰고, 그림자 값의 "-" 는 그림자를 끈 경우다.

  | 장면 (1 렌더러) | 전경: 카메라 / 색 | 지면: 카메라 / 색 / 그림자 | 페이드 출력만 뺐을 때 카메라 (전경 / 지면) |
  |---|---|---|---|
  | 7000.0.0b2 Forward+, Cherry 1,000 알파 클립, LOD 끔 | 0.74 / 0.73 | 0.79 / 0.75 / 0.80 | 0.90 / 0.86 |
  | 7000.0.0b2 Forward+, Cherry 3,000 알파 클립, LOD 켬 | 0.76 / 0.74 | 0.82 / 0.77 / 0.86 | 0.91 / 0.91 |
  | 7000.0.0b2 Forward+, Cherry 1,000 알파 클립 + 노멀맵 | 0.90 / 0.89 | 0.86 / 0.91 / 0.81 | 0.90 / 0.86 |
  | 7000.0.0b2 Forward+, Gate 1,000 불투명, LOD 끔 | 0.84 / 0.83 | 0.91 / 0.85 / - | 1.00 / 1.00 |
  | 7000.0.0b2 Forward+, Gate 1,000 불투명, LOD 켬 | 0.87 / 0.81 | 0.91 / 0.85 / - | 1.00 / 0.99 |
  | 7000.0.0b2 Forward+, Gate 1,000 불투명 + 그림자 | 0.84 / 0.82 | 0.94 / 0.85 / 1.00 | 1.00 / 1.00 |
  | 7000.0.0b2 Deferred+, Cherry 1,000 알파 클립, LOD 끔 | 0.75 / 0.73 | 0.79 / 0.74 / 0.80 | 0.90 / 0.85 |
  | 7000.0.0b2 Deferred+, Gate 1,000 불투명, LOD 끔 | 0.85 / 0.82 | 0.90 / 0.84 / - | 1.00 / 1.00 |
  | 6000.7.1f1 Forward+, Cherry 1,000 알파 클립, LOD 끔 | 0.74 / 0.73 | 0.80 / 0.76 / 0.81 | 0.90 / 0.86 |
  | 6000.7.1f1 Forward+, Gate 1,000 불투명, LOD 끔 | 0.83 / 0.82 | 0.90 / 0.85 / - | 1.00 / 1.00 |

  - 모션 벡터 패스는 0.88 (전경) / 0.85 (지면) (7000.0.0b2, Cherry 1,000 알파 클립).
  - Gate 는 부하가 가벼워 GPU 클록이 흔들렸다. 그래서 ms 대신 비율로 적었다 (LOD 를 켠 Gate 가 가장 덜 정확하다).
  - 커스텀 셰이더 머티리얼의 GPU 시간과 빌드한 플레이어는 재지 않았다.
- **Parallax Occlusion Mapping** (`parallaxOcclusionTest.cs`, 저장소의 `U7` / `U67` DLL, 7000.0.0b2 / 6000.7.1f1, RTX 4080): 두 버전 모두 통과. `gbufferLitTest.cs` 도 두 버전 모두 통과.
  - 높이 맵대로 실제로 파인 메시 (정점 1024 x 1024) 와 비교 (7000.0.0b2, 가파른 시점 / 비스듬한 시점): 32 걸음 36.7 / 31.3 dB, 16 걸음 36.4 / 29.6 dB, 1 스텝 패럴랙스 19.5 / 18.2 dB, 높이 맵 없음 20.2 / 18.4 dB. 6000.7.1f1 은 32 걸음 35.9 / 30.8 dB, 1 스텝 18.9 / 17.4 dB.
    카메라를 조금씩 움직일 때 프레임 사이의 변화량도 실제 메시와 거의 같다 (3.51 / 2.60, 실제 메시 3.51 / 2.74, 1 스텝 6.76 / 6.00).
  - MeshRenderer 와 MeshletRenderer (Forward+, Deferred+, SSAO, 직교): 두 버전 모두 59.4 dB 이상. 알파 테스트는 54.3 dB 이상 (구멍 가장자리의 픽셀 몇 개, 정점 압축을 끄면 67.9 dB 이상).
  - 켜지 않은 머티리얼의 화면은 이전 DLL 과 바이트까지 같다 (두 버전 모두 20 / 20).
  - GPU 시간: 면 하나가 화면을 다 채울 때 32 걸음은 패럴랙스 없는 것보다 3840x2160 에서 +0.2 ~ 0.5 ms, 7680x4320 에서 +0.6 ~ 1.7 ms (7000.0.0b2). 6000.7.1f1 은 +0.1 ~ 0.4 ms, +0.4 ~ 1.5 ms. 다른 프로그램이 GPU 를 쓰는 중에 한 번씩 잰 대략의 값이다.
    켜지 않은 머티리얼은 측정 오차 안이다 (6000.7.1f1 에서 두 DLL 을 번갈아 세 번씩: 0 ~ +1.3 %, 회차별 −12 ~ +7 %).
  - 플레이어 빌드는 확인하지 않았다.
- **출력 빼기와 Parallax Occlusion Mapping 을 합친 빌드** (저장소의 `U7` / `U67` DLL, 3.20 / 2.82 MB, 7000.0.0b2 / 6000.7.1f1): `outputReduceTest.cs` 의 134 경우 (Parallax Occlusion Mapping 머티리얼 포함) 가
  예전 출력과 바이트까지 같고, `parallaxOcclusionTest.cs`, `gbufferLitTest.cs` 도 두 버전 모두 통과. 7000.0.0b2 에서 `gbufferPassTest.cs`, `lodFadeTest.cs` 통과, D3D12 디버그 레이어 (`outputReduceTest.cs` / `parallaxOcclusionTest.cs`) 오류 0.
  위 두 항목의 GPU 시간은 합치기 전에 따로 잰 값이다.
- **렌더러들의 패스 합치기**, 화면: `passMergeTest.cs` (켬 / 끔, Forward+ / Deferred+, HiZ 켬 / 끔, 점 / 스폿 그림자, SSAO, TAA, 겹치는 투명 3 개, 배칭 그룹, 이벤트가 다른 렌더러, G 버퍼와 Forward 렌더러를 섞은 카메라)
  에서 화면과 통계가 모두 같고 네이티브 실패 0 (7000.0.0b2 / 6000.7.1f1). 테스트 한 번의 플러그인 이벤트는 렌더러 9 개에서 733 → 272, 배칭 12 개와 SSAO 를 더하면 1,242 → 384.
  - 두 버전에서 `gbufferPassTest.cs`, `eventRingTest.cs`, `addShadowTest.cs`, `hizMeshletTest.cs`, 7000.0.0b2 에서 `prepareTest.cs`, `dynTest.cs`, `lodFadeTest.cs`, `batchTest.cs`, `shadowCasterTest.cs`, `gbufferLitTest.cs`: 이상 없음.
    `screenFeaturesTest.cs` 는 6000.7.1f1 에서 통과하고, 7000.0.0b2 에서는 한 검사가 실패한다 (합치기 전에도 똑같다, 아래 알려진 문제).
  - D3D12 디버그 레이어 (7000.0.0b2, `passMergeTest.cs` 의 여덟 부분 중 넷): 오류 0.
- 같은 변경의 CPU 시간 (`cpuPerf.cs`, RTX 4080 / i9-13900K, 1920x1080, 에디터 Play 모드 `-batchmode -force-gfx-mt -releaseCodeOptimization`, 프레임당 ms, meshlet 이 없을 때를 뺀 값, 9 번 번갈아 잰 중앙값을 두 번 재서 평균).
  렌더 = 카메라의 명령을 실행한 렌더 스레드 시간 전체라 위 표의 렌더 (플러그인 안의 시간만) 와 다르다. 메인도 PC 상태가 다른 날 잰 값이다. 같은 줄 안에서만 비교한다.

  | 장면 | 메인, 따로 → 합침 | 렌더, 따로 → 합침 | 플러그인 이벤트 |
  |---|---|---|---|
  | 7000.0.0b2 Forward+, Gate 40 렌더러 × 25 Indirect | 0.88 → 0.81 | 1.32 → 0.99 | 43 → 5 |
  | 7000.0.0b2 Forward+, Gate 200 × 5 Indirect | 2.71 → 2.34 | 4.96 → 3.48 | 172 → 5 |
  | 7000.0.0b2 Forward+, Cherry 76 × 43 Indirect, LOD 끔 + 그림자 | 2.38 → 2.04 | 4.02 → 2.87 | 155 → 7 |
  | 7000.0.0b2 Forward+, Gate 60 개 따로 + 그림자 | 1.44 → 1.28 | 1.54 → 0.80 | 110 → 2 |
  | 7000.0.0b2 Deferred+, Gate 200 × 5 Indirect | 3.11 → 2.61 | 5.32 → 3.48 | 172 → 5 |
  | 7000.0.0b2 Deferred+, Gate 60 개 따로 + 그림자 | 1.60 → 1.31 | 1.67 → 0.81 | 110 → 2 |
  | 7000.0.0b2 Forward+ 모션 벡터 켬, Gate 200 × 5 Indirect (한 번만 잼) | 3.68 → 2.73 | 7.08 → 4.44 | 341 → 7 |
  | 7000.0.0b2 Forward+ 모션 벡터 켬, Gate 60 개 따로 + 그림자 | 1.72 → 1.37 | 2.01 → 0.91 | 160 → 3 |
  | 6000.7.1f1 Forward+, Gate 200 × 5 Indirect | 4.43 → 3.46 | 5.18 → 3.50 | 172 → 5 |
  | 6000.7.1f1 Forward+, Gate 60 개 따로 + 그림자 | 2.35 → 1.71 | 1.60 → 0.75 | 110 → 2 |

  - 첫 줄의 메인 스레드 차이 (0.07 ms) 는 측정 오차 안이다. 렌더 스레드는 모든 장면에서 뚜렷하게 줄었다.
  - 6000.7.1f1 을 잴 때는 여유 메모리가 2.2 ~ 2.4 GB 로 적었다. GPU 시간은 클록이 300 ~ 700 MHz 에서 흔들려 비교하지 않았다. 플레이어에서는 재지 않았다.

### 알려진 문제
- Parallax Occlusion Mapping: 파인 곳에 그림자가 지지 않고 (self-shadow 없음), 깊이 버퍼와 물체 윤곽은 폴리곤 그대로다. 그림자 / 깊이 / 모션 벡터 패스의 알파 클립은 옮기지 않은 UV 를
  쓴다 (URP Lit 의 패럴랙스와 같다). URP Lit 머티리얼은 예전처럼 한 번 옮기는 패럴랙스만 쓴다. 가로와 세로 타일링이 다르면 깊이가 방향마다 다르게 보인다.
- 직교 (Orthographic) 카메라에서는 노멀 콘 컬링이 원근 카메라의 시선으로 판정해 물체 윤곽의 meshlet 이 빠질 수 있다 (처음부터 있던 문제, 2026-12-26 발견). 그런 카메라로 보는 렌더러는 `coneCulling` 을 끈다.
- LOD 데이터가 있는 장면을 위에서 내려다보면 HiZ 를 켠 쪽이 끈 쪽보다 0.06 ~ 0.30 ms 느리다 (가려지는 것이 적다). 지면 시점에서는 HiZ 가 같거나 빠르다.
- 렌더러가 많으면 렌더 스레드가 메인 스레드보다 오래 걸린다 (Gate 200 렌더러 × 5: 메인 2.3 ms, 렌더 3.5 ms). 드로우를 모아서 준비하는 플러그인 부분 (`PrepareDraws`) 이 그중 약 1.2 ms 다 (패스를 합치기 전에 잰 값).
- `screenFeaturesTest.cs` 의 Screen Space Shadows Forward+ 검사가 7000.0.0b2 에서 45.9 dB 로 실패한다 (MeshRenderer 와 비교, 기준 50 dB, 가장 큰 차이 115 / 255). 6000.7.1f1 은 55.7 dB 로 통과한다.
  패스 합치기 전의 코드도 같은 화면이고, 원인은 아직 확인하지 않았다.
- Deferred / Deferred+ 에서 Meshlet Lit 의 클리어코트를 MeshRenderer 로 그리면 코팅이 빠진다 (G 버퍼에 담을 자리가 없다). MeshletRenderer 는 Forward 로 그려 코팅이 나온다.
- 압축한 정점은 URP 와의 화면 차이를 조금 키운다 (위 "디퍼드 / HiZ 와 합친 빌드"). 픽셀까지 비교해야 하면 `MeshletVertexPacking.enabled = false`.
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
- **Rendering Layers 가 꺼진 URP 에셋 (URP 기본값) 에서 meshlet 의 직접광이 모두 빠지던 것** (Unity 6, 7 공통). URP 는 이 옵션이 켜져 있을 때만 라이트의
  레이어 마스크를 채우는데 URP Lit PS 는 늘 레이어로 걸러 마스크 0 인 라이트를 버렸다. 이제 URP 가 `_LIGHT_LAYERS` 를 켜는 카메라에서만 거른다.
- HiZ 텍스처의 리소스 상태에 `PIXEL_SHADER_RESOURCE` 가 빠져 D3D12 디버그 레이어가 HiZ 드로우마다 오류를 내던 것 (화면에는 차이가 없었다).
- 텍스처 칸이 빈 머티리얼에서 Unity 기본 흰 텍스처의 리소스 상태가 어긋나 디버그 레이어가 오류를 내던 것. 머티리얼 (모든 셰이더) 과 URP (픽셀 셰이더)
  가 같은 텍스처를 서로 다른 상태로 요청했다. 한 드로우 안에서도, 텍스처가 빈 Lit 과 Unlit 이 섞인 드로우 사이에서도 나왔다. 이제 모두 `ALL_SHADER_RESOURCE` 로 요청한다.

### 추가
- URP 내부 멤버 점검 (`MeshletUrpReflection`): 없는 멤버와 꺼지는 기능, DLL 을 빌드한 버전과 에디터 버전이 다른 경우를 콘솔에 한 번 경고.
- **G 버퍼 패스의 플러그인 기반** (`MeshletPassKind.GBuffer`, 디퍼드 지원 1 단계): 한 번에 색 타깃 7 개까지 묶고 스텐실을 쓴다. 타깃 번호의 뜻은 고정
  (`MeshletGBufferTarget`)이고 URP 구성에 없는 타깃은 비워 둔다. URP 17.6 과 17.7 의 G 버퍼 포맷 / 스텐실 비트가 같아 두 버전이 같은 코드를 쓴다.
  `MeshletDrawParams` 크기는 그대로라 예전 DLL 과도 맞고, `MeshShaderNative.supportsGBufferTargets` 로 지원 여부를 확인한다.
- **G 버퍼용 URP Lit 셰이더** (`PSMeshletUrpGBuffer`, 디퍼드 지원 2 단계): URP `LitGBufferPass` 와 같은 값 (알베도와 머티리얼 플래그, 스페큘러 / 반사율과 AO,
  노멀과 스무스니스, 이미션 + 간접광, 깊이, 렌더링 레이어, 섀도 마스크) 을 쓴다. Metallic / Specular × 불투명 / 알파 테스트, 커스텀 셰이더, DBuffer 데칼, 노출,
  Accurate G-buffer Normals 를 따른다. 표면 계산은 Forward 셰이더와 같은 함수다. Unlit, 클리어코트, 투명 머티리얼은 G 버퍼에 넣지 않는다.
  `build.bat` 이 이 셰이더의 URP 리소스 번호를 Forward 셰이더의 목록에 맞춰 준다 (`urp_bindings.py`). 맞출 수 없으면 빌드를 멈춘다.
  지원 여부는 `MeshShaderNative.supportsUrpGBuffer`.
- **디퍼드 렌더러 지원** (`MeshletRenderer.shadingPath`, 디퍼드 지원 3 단계): 기본값 Auto 는 카메라의 URP 렌더러가 Deferred / Deferred+ 면 불투명 머티리얼을
  G 버퍼에 그려 URP 의 디퍼드 조명을 받고, 아니면 지금처럼 Forward 로 그린다. **디퍼드 렌더러를 쓰는 프로젝트는 화면이 달라진다** — 예전 방식은 `Forward`
  (렌더러마다) 또는 `MeshletGBuffer.enabled = false` (전체).
  - HiZ 2 단계 컬링 (G 버퍼 단계에서 URP 물체의 깊이까지 넣어 만든다), 자동 배칭, 모션 벡터, DBuffer / G 버퍼 데칼, Decal Layers, 렌더링 레이어를 그대로 쓴다.
  - 디퍼드 카메라에서 SSAO / GTAO 에 meshlet 이 보인다 (전에는 넣지 않았다). Accurate G-buffer Normals 의 노멀 인코딩도 맞춘다.
  - 디퍼드 조명이 읽는 `_CameraDepthTexture` 를 meshlet 을 그린 뒤 카메라마다 한 번 다시 복사한다.
  - 다음은 디퍼드 카메라에서도 Forward 로 그린다: Unlit / 클리어코트 / 투명 머티리얼의 서브메시, 디버그 뷰, 레이트레이싱 그림자를 받는 렌더러
    (`GBuffer` 로 정하면 레이트레이싱 그림자 대신 섀도맵).
  - 한 렌더러에 섞여 있으면 서브메시마다 나눈다 (디퍼드 지원 4 단계): Unlit / 클리어코트 서브메시만 디퍼드 조명 뒤에 Forward 로 그리고 나머지는 G 버퍼에 그린다.
    색 패스가 하나 늘어나며, 통계 (`lastStats`) 는 G 버퍼에 그린 서브메시만 센다.
  - 셰이더가 바뀌었다. 직접 빌드한 DLL 을 쓰던 프로젝트는 다시 빌드해야 한다 (예전 DLL 이면 디퍼드 카메라에서도 Forward 로 그린다).
- **Meshlet 단위 HiZ 오클루전 컬링**: 1차 패스도 살아남은 인스턴스의 meshlet 을 지난 프레임 HiZ 로 판정한다. 가려진 meshlet 은 목록에 보류했다가 2차 패스가
  이번 프레임 HiZ 로 다시 판정해 보이는 것을 그린다. 전에는 1차 패스가 인스턴스만 걸렀다.
  - Direct 인스턴싱과 인스턴싱을 쓰지 않는 렌더러는 meshlet 단위로만 거르고, Indirect 렌더러가 HiZ 를 만드는 카메라에서만 함께 쓴다.
    이런 렌더러만 있는 카메라에서도 쓰려면 `MeshletHiZ.buildForDirect = true` (HiZ 빌드 비용이 이득보다 클 수 있다).
  - 모션 벡터 패스와 디퍼드 카메라의 Forward 패스도 이런 렌더러의 meshlet 을 이번 프레임 HiZ 로 거른다.
  - `MeshletHiZ.meshletCulling = false` 로 끈다. `MeshletDrawParams` 크기는 그대로이고, 예전 DLL 에서는 인스턴스 단위로만 거른다 (`MeshShaderNative.supportsHiZMeshlets`).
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
- 레이트레이싱은 7000.0.0b2 의 그림자만 확인했다 (1.2.0 항목). TAA 화면은 두 버전 모두, 6000.6 이하는 이번 변경 뒤로 확인하지 않았다.
- G 버퍼 패스: 이 변경 전후로 URP 헤더가 필요 없는 셰이더 50 개의 컴파일 결과가 바이트 단위로 같음. Unity 7000.0.0b2 (RTX 4080) 에서 새로 빌드한 DLL 로
  `Source~/Tests/gbufferTargetsTest.cs` 통과 (타깃 5 ~ 7 개, 빈 타깃, 스텐실 비트, 거절해야 하는 구성), Forward 비교 장면 12 개의 meshlet 이미지는 변경 전 DLL 과 픽셀까지 같음.
  Unity 6000.7.1f1 에서도 같은 테스트 통과, Forward 비교 장면 10 개 픽셀까지 같음. 6000.6 이하에서는 확인하지 않음.
- G 버퍼용 URP Lit 셰이더: 변형 10 개를 6000.6 / 6000.7 / master 헤더로 컴파일해 에러 0. 같은 헤더로 컴파일한 Forward 셰이더 30 개는 변경 전과 명령이 같고
  (선언 순서만 다름), URP 헤더가 필요 없는 셰이더 50 개는 바이트까지 같음.
  `Source~/Tests/gbufferLitTest.cs` 를 Unity 7000.0.0b2 와 6000.7.1f1 (RTX 4080, Deferred+) 에서 실행: 머티리얼 / 렌더러 설정 8 가지에서 MeshRenderer 와 비교해
  모든 타깃이 허용 오차 안, 최종 화면 81.9 ~ 84.6 dB (최대 차이 3/255). D3D12 디버그 레이어 (7000.0.0b2) 오류 0.
  라이트맵이 있는 디퍼드 장면, 커스텀 셰이더, 6000.6 이하에서는 확인하지 않았다.
- 디퍼드 렌더러 지원: `Source~/Tests/gbufferPassTest.cs` 를 Unity 7000.0.0b2 와 6000.7.1f1 (RTX 4080) 에서 실행. 7000.0.0b2 의 최종 화면은 MeshRenderer 와 비교해
  Deferred / Deferred+ 82 dB, SSAO / GTAO 77.9 ~ 84.8 dB, 데칼 82.9 ~ 84.3 dB. HiZ 켬 / 끔, 배칭 켬 / 끔, 조명 직전의 깊이 텍스처는 다른 픽셀 0. 디버그 레이어 오류 0.
  Forward 비교 장면은 두 버전 모두 변경 전과 픽셀까지 같음 (12 개 / 10 개).
- 서브메시마다 나눠 그리기 (`gbufferPassTest.cs` 의 split, Lit / 알파 테스트 / Unlit / 클리어코트 서브메시를 섞은 물체): MeshRenderer 와 비교해 7000.0.0b2 82.4 ~ 86.4 dB,
  6000.7.1f1 84.5 ~ 85.2 dB (Deferred+ / Deferred, SSAO, DBuffer 데칼). HiZ 켬 / 끔, 배칭 켬 / 끔은 다른 픽셀 0, 디버그 레이어 (7000.0.0b2) 오류 0.
  7000.0.0b2 의 값은 URP Unlit / Complex Lit 의 G 버퍼 패스를 끈 MeshRenderer 와 비교한 것이다. 켜 두면 MeshRenderer 쪽의 가장자리 픽셀 10 ~ 37 개가 달라져 54 ~ 61 dB.
- 모션 벡터 (`PlayerTest/MeshletPlayerMotionTest.cs`, 두 버전의 Windows 플레이어): Deferred+ / Forward+ × 인스턴싱 끔 / Direct / Indirect (HiZ) / 배칭에서
  카메라, 물체, 인스턴스가 움직일 때 MeshRenderer 와 최대 0.02 픽셀 차이.
- 디퍼드 카메라의 GPU 시간 (`Source~/Tests/gbufferPerf.cs`, RTX 4080, 카메라 전체, 점광원 0 / 64 / 200 개): G 버퍼가 Forward 보다 느린 장면은 없었다 (가장 나쁜 칸 +2 %,
  측정 오차 안). 겹쳐 그리는 픽셀이 많을수록 빠르다 — 나무 14,400 그루 땅 높이 -11 ~ -14 % (4K -21 %), 절벽 2,500 개 낮은 시점 -15 ~ -33 %, 나머지는 -14 ~ +2 %.
  Unity 7000.0.0b2 와 6000.7.1f1 이 같은 경향. LOD 를 끈 물체 (성문 2,500 개) 는 어느 방식이든 MeshRenderer 가 더 빠르다 (meshlet 이 6 ~ 32 % 느림).
- Rendering Layers 를 끈 에셋의 Forward+ (MeshRenderer 와 비교, 수정 전 → 후): 7000.0.0b2 18.8 → 91.3 dB, 6000.7.1f1 17.3 → 79.8 dB. 켠 에셋의 결과는 픽셀까지 그대로.
  6000.6 이하용 코드는 컴파일만 확인했다.
- Meshlet 단위 HiZ (Unity 7000.0.0b2 와 6000.7.1f1, RTX 4080): `Source~/Tests/hizMeshletTest.cs` 를 7000.0.0b2 에서 다섯 번, 6000.7.1f1 에서 세 번 실행해 26 가지 경우 (Indirect / Direct / 인스턴싱 끔, LOD, 크로스페이드,
  목록이 넘치는 경우, Forward+ / Deferred+) 의 움직이는 카메라 24 프레임이 모두 HiZ 를 끈 화면과 픽셀까지 같음. 물체끼리 겹쳐 깊이가 같은 픽셀은 그리는 순서가 바뀌어
  드물게 달라질 수 있다 (인스턴스 단위 HiZ 에서도 같다).
  D3D12 디버그 레이어 (7000.0.0b2) 오류 0. 위의 모션 벡터 테스트를 meshlet 이 가려지는 상태 (25 개 배치의 1,150 개 중 187 개, 단일 물체 46 개 중 3 개) 로 두 버전의 플레이어에서
  실행해 MeshRenderer 와 최대 0.02 픽셀 차이.
  시간을 잴 때의 비교 42 번 중 2 번은 픽셀 1 개가 1/255 달랐다 (두 번의 실행 중 한 번씩만, 원인은 확인하지 않음).
  GPU 시간 (7000.0.0b2, 1920×1080, 멈춘 카메라, `hizMeshletGain.cs`, 색 패스 + HiZ 빌드 + 2차, 인스턴스 단위 HiZ → meshlet 단위 / HiZ 끔): 눈높이의 숲 14,400 그루 4.31 → 3.01 / 4.22 ms,
  Gate 2,500 개 LOD 끔 0.98 → 0.45 / 0.94 ms, Gate LOD 켬 0.49 → 0.43 / 0.42 ms, 절벽 2,500 개 0.16 → 0.15 / 0.15 ms.
  가려지는 것이 적은 시점에서는 0.01 ~ 0.04 ms (숲은 0.08 ~ 0.18 ms, 약 1 %) 늘어난다.

### 알려진 문제
- `U7` / `U67` DLL 은 7000.0.0b2 / 6000.7.1f1 의 URP 로 빌드한 것이다. 같은 세대라도 다른 에디터 버전에서 URP 셰이더가 바뀌었으면 밝기나 그림자가 다르거나 meshlet 이 검게 나올 수 있다. 그 프로젝트에서 `build.bat` 으로 다시 빌드한다.
- 플레이어에는 쓰지 않는 세대의 `UnityMeshShader*.dll` 도 함께 들어간다 (`make_package.py` 로 만든 패키지는 define 제약으로 뺀다, Unity 에서는 확인하지 않았다).
- Unity 7 의 새 옵션 중 이차 감쇠 (`_LIGHT_FALLOFF_QUADRATIC`), 볼류메트릭 / 분석 포그는 meshlet 에 적용되지 않는다.
- Forward 로 그리는 meshlet 은 점 / 스폿 라이트를 Forward+ / Deferred+ 의 클러스터에서 읽는다. 클러스터가 없는 Forward / Deferred 렌더러에서는 방향광만 받는다
  (예: Deferred 카메라의 클리어코트 서브메시). G 버퍼에 그린 서브메시는 URP 의 디퍼드 조명이 계산하므로 Deferred 에서도 모두 받는다.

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

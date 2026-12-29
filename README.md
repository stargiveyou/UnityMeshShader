# UnityMeshShader

Unity 6, 7에서 테스트용으로 사용할 DirectX12 MeshShader. Claude로 개발.

D3D12 메시 셰이더 (Amplification Shader + Mesh Shader) 로 Mesh 를 meshlet (기본 정점 64 개 / 삼각형 124 개 이하 묶음) 단위로 그리는 URP 렌더러입니다.
Unity 에는 메시 셰이더 API 가 없어서, 네이티브 플러그인 (`Plugins/x86_64/` 의 DLL) 이 Unity 의 D3D12 커맨드 리스트에
`DispatchMesh` 를 직접 기록합니다. 설치부터 설정까지의 사용법은 [USAGE.md](USAGE.md), 변경 기록은 [CHANGELOG.md](CHANGELOG.md).

## 요구 사항

| 항목 | 값 |
|---|---|
| Unity | Unity 6 은 6000.7.1f1, Unity 7 은 7000.0.0b2 를 기준으로 맞춥니다. 빌드 결과는 세대별 (6000.6 이하 / 6000.7 `U67` / Unity 7 `U7`) 로 따로 둡니다. 두 버전에서 빌드와 화면을 확인했고 확인한 범위는 `CHANGELOG.md` 에 있습니다. **6000.6 이하는 1.2.0 부터 지원하지 않습니다**: 저장소에 남아 있는 6000.6 용 DLL 은 1.1.0 때의 것이라 C# 과 배치가 맞지 않아 그리지 않습니다 (`MeshShaderNative.TryInitialize` 가 크기 불일치로 거부). 6000.6 프로젝트에서는 1.1.0 을 쓰거나 `Source~/build.bat` 으로 직접 빌드하세요 (확인하지 않음). `U67` / `U7` DLL 이 모두 들어 있어 두 버전에서는 빌드 없이 쓸 수 있습니다. 다른 에디터 버전에서는 URP 셰이더가 다를 수 있으므로 화면이 URP Lit 과 다르면 `Source~/build.bat` 으로 다시 빌드합니다 |
| URP | 17.7 (Forward+, Deferred / Deferred+) |
| 플랫폼 | Windows x64 (에디터 + Standalone Win64) |
| 그래픽 API | Direct3D12 (Player Settings → Graphics APIs 맨 위). D3D11 등에서는 아무것도 그리지 않습니다 |
| GPU | Mesh Shader Tier 1 + Shader Model 6.5 (NVIDIA Turing 이후, AMD RDNA2 이후, Intel Arc). 레이트레이싱 그림자는 DXR 1.1. 검증은 RTX 4080 (Unity 7, 6000.7) 과 RTX 3070 Ti (1.1.0 까지) |
| URP 라이트 수 | 이 저장소의 DLL 은 URP 기본값 `MAX_VISIBLE_LIGHT_COUNT_DESKTOP` = 256 으로 빌드했습니다 (아래 "URP 라이트 수") |

## 설치

저장소 루트가 곧 모듈 폴더입니다. 프로젝트의 `Assets` 아래 아무 위치에 두면 됩니다 (폴더 이름도 자유 — 경로는 asmdef 위치에서 찾습니다).

```bash
git clone https://github.com/stargiveyou/UnityMeshShader.git Assets/MeshShader
# 또는 서브모듈
git submodule add https://github.com/stargiveyou/UnityMeshShader.git Assets/MeshShader
```

- Player Settings → Graphics APIs 에서 Direct3D12 를 맨 위로 둡니다.
- 같은 내용의 UPM 패키지 (`com.huskylibs.rendering.meshshader`) 와 함께 두지 마세요. 스크립트 / 에셋 GUID 가 같아서 충돌합니다.

## 빠른 시작

1. 씬의 MeshFilter 컴포넌트 메뉴 (⋮) → **Convert To Meshlet Renderer (Mesh Shader)**.
   MeshletAsset 을 만들고 `MeshletRenderer` 를 붙인 뒤 원래 머티리얼을 옮기고 Lit 모드로 시작합니다 (원래 MeshRenderer 는 끕니다).
2. 또는 Project 창에서 메시 / 모델을 고르고 **Assets → HuskyWork → Create Meshlet Asset** (또는 Tools → HuskyWork → Meshlet) 으로 에셋만 만든 뒤
   `MeshletRenderer.asset` 에 지정합니다.
3. 새 MeshletAsset 은 이 모듈의 `Meshlets/` 폴더에 생깁니다 (UPM 패키지로 설치했을 때는 `Assets/Meshlets/`). 에셋 인스펙터에서 빌드 설정 (LOD 포함) 을 바꾸고 Rebuild / Validate 합니다.

`MeshletRenderer` 를 직접 붙이면 `debugMode` 기본값이 MeshletId (디버그 색) 입니다. 머티리얼로 보려면 **Lit (Material)** 로 바꿉니다.

## 기능

- **컬링**: 프러스텀 / 노멀 콘 (AS 단계), HiZ 오클루전 (Indirect 인스턴싱 · 배칭 그룹은 인스턴스와 meshlet 단위, 같은 카메라의 나머지는 meshlet 단위. 2 단계라 결과 그림은 끈 것과 같음), 인스턴스 거리 컬링
- **클러스터 LOD**: meshoptimizer clusterlod DAG, 화면 오차 τ 픽셀, 크랙 없음, 잎 면적 보존, LOD 크로스페이드 (픽셀 디더), 레벨 상한
- **인스턴싱**: GPU 인스턴싱 Direct / Indirect, 동적 인스턴스 (`SetInstanceTransforms` / 색 / 숨김 — 바뀐 범위만 업로드), 같은 설정 렌더러 자동 배칭
- **URP Lit 셰이딩**: URP 17.7 라이팅 코드 (`UniversalFragmentPBR`) 를 그대로 컴파일 — 메인 / 추가 라이트 (Forward+), 반사 프로브, 포그,
  렌더링 레이어, 알파 클립 / 알파 투 커버리지, 패럴랙스 (Meshlet Lit 은 Parallax Occlusion Mapping 도), 업스케일 중 URP 전역 밉 바이어스
- **디퍼드 렌더러**: 카메라의 URP 렌더러가 Deferred / Deferred+ 면 불투명 머티리얼을 URP G 버퍼에 그립니다 (`shadingPath` = Auto).
  Unlit / 클리어코트 / 투명 머티리얼의 서브메시, 디버그 뷰, 레이트레이싱 그림자를 받는 렌더러는 같은 카메라에서 Forward 로 그립니다.
  Forward 로 그리는 meshlet 은 클러스터가 있는 렌더러 (Forward+ / Deferred+) 에서만 점 / 스폿 라이트를 받습니다
- **머티리얼 옵션**: 투명 (Surface Type / Blend Mode / Preserve Specular — 투명 패스에서 렌더러 단위 뒤→앞 정렬), 스페큘러 하이라이트 / 환경 반사 끄기,
  클리어코트 (URP Complex Lit)
- **URP Unlit**: 셰이더 이름에 "Unlit" 이 든 머티리얼은 URP Unlit 과 같은 식 (베이스 색, 알파 클립, 데칼, SSAO, 포그, 투명)
- **URP DBuffer 데칼**: 데칼 투영기에 meshlet 깊이 / 노멀 (+ Decal Layers) 을 주고, 색 패스가 DBuffer 를 URP 와 같은 식으로 섞습니다
- **그림자**: URP 메인 / 추가 라이트 섀도맵에 드리우기 + 받기, 레이트레이싱 그림자 (선택, 소프트 섀도 + 디노이즈)
- **URP 화면 공간 기능**: Screen Space Reflection (불투명 meshlet 이 비치고 반사를 받음), Screen Space Shadows (Deferred / Deferred+), Surface Cache GI (Unity 7 에서만, 불투명 meshlet 이
  간접광을 받고 주변의 간접광을 가리거나 튕김). 켜진 카메라에서 meshlet 의 깊이 / 노멀 / 매끄러움 / 모션 벡터를 URP 텍스처에 넣습니다 (`Runtime/MeshletUrpFeatures.cs`)
- **기타**: 모션 벡터 (TAA / DLSS 등), 카메라 깊이 텍스처 갱신, URP SSAO 프리패스, 머티리얼 텍스처 12 칸
- **커스텀 셰이더**: 직접 만든 셰이더와 Shader Graph 의 표면 계산을 HLSL 함수로 옮겨 DLL 에 넣습니다. **Tools → HuskyWork → Meshlet → Create Meshlet Shader** 창이 프로퍼티를 읽어
  파일을 만들고 DLL 을 빌드합니다 ([사용법 12장](USAGE.md#12-직접-만든-셰이더-연결하기)). 프로젝트의 셰이더 파일은 모듈 밖 (기본 `Assets/MeshletShaders`) 에 둡니다. 모듈에는 `Shader Graphs/VegetationSSS_Graph` 하나가 들어 있습니다

## Meshlet Lit / Unlit 셰이더

MeshRenderer 로 그려도, 같은 머티리얼을 MeshletRenderer 에 넣어도 같은 그림이 나오는 Unity 셰이더입니다.

| 셰이더 | 위치 | 내용 |
|---|---|---|
| `HuskyWork/Meshlet Lit` | `Shaders/MeshletLit/` | URP Lit 과 같은 이름의 프로퍼티 중 meshlet 이 지원하는 것만. 패럴랙스, DBuffer 데칼, 투명, 클리어코트 포함. URP Lit 에 없는 옵션은 Parallax Occlusion Mapping 하나 |
| `HuskyWork/Meshlet Unlit` | `Shaders/MeshletUnlit/` | URP Unlit 과 같은 프로퍼티 (투명 포함). URP Unlit 과 달리 그림자를 드리웁니다 (렌더러의 Cast Shadows 로 끔) |

- URP Lit / Unlit 머티리얼에서 셰이더만 바꿔도 값이 그대로 남습니다. 머티리얼 에디터는 URP 에디터와 같은 규칙으로 키워드를 정합니다.
- 색 패스 HLSL (`Shaders/MeshletLit/MeshletLitShared.hlsl`) 은 DLL 안의 네이티브 셰이더와 같은 파일입니다.
  MeshRenderer 에서 URP Lit / Unlit 과 픽셀 단위로 같고, MeshletRenderer 는 두 머티리얼을 같은 값으로 읽습니다.
- Forward 와 Deferred / Deferred+ 렌더러에서 모두 쓸 수 있습니다. 다만 Deferred / Deferred+ 에서 MeshRenderer 로 그리면 Meshlet Lit 의 클리어코트는 빠집니다
  (G 버퍼에 코팅을 담을 자리가 없습니다). MeshletRenderer 는 이런 서브메시를 Forward 로 그려 코팅이 나옵니다.
- 각 폴더에 기본 머티리얼 (`HuskyWork_Meshlet Lit.mat`, `HuskyWork_Meshlet Unlit.mat`) 이 있습니다.

## 폴더 구성

| 폴더 | 내용 |
|---|---|
| `Runtime/` | `MeshletRenderer`, 배처, URP 연동 (그림자 / SSAO / SSR / Surface Cache GI / 데칼 / 레이트레이싱), 네이티브 호출 |
| `Editor/` | meshlet / LOD 에셋 빌더, 인스펙터, 머티리얼 에디터. `Native~/HuskyMeshopt.dll` = 에디터 전용 LOD 빌더 (meshoptimizer) |
| `Shaders/` | Meshlet Lit / Unlit 셰이더 + 네이티브와 같이 쓰는 HLSL |
| `Resources/` | URP 스냅샷 컴퓨트, 레이트레이싱 그림자 셰이더 |
| `Plugins/x86_64/` | 네이티브 플러그인. `UnityMeshShaderU67.dll` = 6000.7, `UnityMeshShaderU7.dll` = Unity 7, `UnityMeshShader.dll` = 6000.6 용 예전 빌드 |
| `Samples/` | Burst 잡으로 인스턴스를 매 프레임 갱신하는 동적 인스턴스 예제 |
| `Meshlets/` | 예제 MeshletAsset (URP 3D 샘플 메시로 만든 것 — 원본 메시는 이 저장소에 없습니다) |
| `Benchmark/` | 메시 셰이더 vs DrawMeshInstancedIndirect vs BRG 비교용 렌더러 |
| `PlayerTest/` | 플레이어 빌드 자동 테스트 (스크립팅 define `HMS_PLAYER_TEST` 일 때만 컴파일) |
| `Source~/` | 네이티브 소스, 빌드 도구, 테스트 스크립트 (`~` 로 끝나는 폴더라 Unity 가 임포트하지 않음) |

## 네이티브 빌드 (`Source~`)

DLL 안에 셰이더가 컴파일돼 있으므로, 커스텀 셰이더를 추가하거나 URP 라이트 수가 다른 프로젝트에서는 DLL 을 다시 빌드합니다.

- 필요: Visual Studio (C++ x64 도구), Windows SDK (`dxc.exe`), 프로젝트와 같은 버전의 Unity 에디터 (PluginAPI), Python 3. 경로는 `Source~/Tools/build_env.py` 가 찾고, `HMS_UNITY_DATA` / `HMS_DXC` / `HMS_VCVARS` 환경 변수로 바꿀 수 있습니다.
  프로젝트 / 모듈 경로는 bat 파일 위치에서 찾습니다.
- `Source~/build.bat [DLL 이름]`: 셰이더 (DXC) → DLL (MSVC) → `Plugins/x86_64/` 와 `Runtime/` 의 생성 C# 에 씁니다.
  에디터가 DLL 을 잠그므로 에디터를 켠 채로는 새 이름으로 빌드하고 (`build.bat UnityMeshShader_2`), 에디터를 다시 시작한 뒤 기본 이름으로 다시 빌드합니다.
  커스텀 셰이더만 바꿨으면 에디터의 `Create Meshlet Shader` 창에서 빌드하는 편이 쉽습니다 (에디터를 켠 채로, DLL 이름은 `UnityMeshShaderU7_Project` / `U67_Project`).
- 프로젝트 셰이더: `build.bat` 은 프로젝트의 `Assets/MeshletShaders` (`ProjectSettings/MeshletShaders.json` 의 `folder` 로 바꿈) 에서 `// @meshlet-shader id=NN` 줄이 있는 `.hlsl` 을 찾아 함께 넣습니다.
  ID 는 모듈의 셰이더가 1 ~ 31, 프로젝트의 셰이더가 32 ~ 63 입니다.
- `Source~/build_release.bat`: URP 기본 설정으로 `Source~/Build/release` 에만 빌드 (이 저장소의 DLL 이 이것). 프로젝트의 셰이더는 넣지 않습니다.
- 구성: `Shaders/` (AS / MS / PS / CS HLSL, 커스텀 셰이더), `Source/UnityMeshShader.cpp`, `Tools/` (셰이더 임베드, URP 바인딩 생성, 패키징),
  `ThirdParty/meshoptimizer`, `Meshopt/` (`HuskyMeshopt.dll` 소스), `Tests/` (Unity CLI `script eval` 로 돌리는 검증 스크립트 — 개발 프로젝트의 씬 / 에셋 경로를 씁니다).
- `Shaders/Custom/VegetationSSS.hlsl` 은 프로젝트의 `Assets/SharedAssets/Shaders/HLSL/CustomFunctionNodes.hlsl` 이 있으면 include 합니다.
  없는 프로젝트에서도 빌드되며, 이 셰이더의 추가 라이트 산란만 빠집니다.

## URP 라이트 수

DLL 의 URP Lit 셰이더는 `MAX_VISIBLE_LIGHT_COUNT_DESKTOP` (이 저장소 = 256, URP 기본값) 로 컴파일돼 있습니다. 쓰는 프로젝트의 값이 다르면
`MeshletUrpLighting` 이 URP Lit 셰이딩을 끄고 근사 Lit (메인 라이트 + SH) 으로 그립니다 (콘솔 경고 + 렌더러 상태에 이유 표시).
값을 바꾼 프로젝트 (`com.unity.render-pipelines.universal-config` 를 `Packages/` 에 임베드해 수정) 에서는 그 프로젝트에서 `Source~/build.bat` 으로 다시 빌드합니다.

## 제한 사항

- Windows x64 + Direct3D12 전용. XR, 라이트맵 / APV, 라이트 쿠키, 스크린 스페이스 데칼은 지원하지 않습니다. G 버퍼 데칼은 디퍼드 카메라에서 G 버퍼에 그린 meshlet 만 받습니다.
- 투명 meshlet 은 SSR 과 Surface Cache GI 를 받지 않습니다 (반사 프로브와 앰비언트 프로브로 그립니다). GPU 인스턴싱을 쓰는 렌더러는 Surface Cache GI 를 받기만 하고
  주변의 간접광에는 영향을 주지 않습니다. URP 렌더러의 On-Tile (타일 전용) 모드에서는 meshlet 을 그리지 않습니다.
- 투명은 렌더러 단위로 정렬합니다 (URP 투명 물체와 섞지 않고 meshlet 이 먼저, 한 렌더러 안의 인스턴스는 정렬 없음).
- URP 내부 필드를 리플렉션으로 읽는 기능이 있습니다. Unity 6000.7.1f1 과 7000.0.0b2 의 URP 17.7 에 맞춰져 있고, 다른 버전에서 멤버가 없으면 콘솔에 어떤 기능이 꺼지는지 경고합니다.
- 검증한 GPU 는 RTX 4080 과 RTX 3070 Ti 뿐입니다. AMD / Intel GPU 에서는 확인하지 않았습니다.

## 문제 해결

- 아무것도 안 그려짐: 그래픽 API 가 D3D12 인지, GPU 가 메시 셰이더를 지원하는지 확인합니다. `MeshletRenderer` 인스펙터의 상태 줄에 이유가 나옵니다.
- 디버그 색으로 보임: `debugMode` 를 Lit (Material) 로 바꿉니다.
- LOD 빌드 오류: 에디터 전용 `Editor/Native~/HuskyMeshopt.dll` 이 있는지 확인합니다.

## 서드파티

- [meshoptimizer](https://github.com/zeux/meshoptimizer) v1.3 (MIT, `Source~/ThirdParty/meshoptimizer/LICENSE.md`) — `Editor/Native~/HuskyMeshopt.dll` 은
  meshoptimizer 소스와 `demo/clusterlod.h` (일부 수정) 로 빌드했습니다.

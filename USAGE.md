# 사용법

UnityMeshShader 를 프로젝트에 넣고, 물체를 meshlet 으로 그리고, 성능과 화면을 조정하는 방법입니다.
기능 목록과 빌드 방법은 [README.md](README.md), 버전별 변경과 확인한 범위는 [CHANGELOG.md](CHANGELOG.md) 에 있습니다.

## 1. 쓸 수 있는 환경

| 에디터 | 상태 |
|---|---|
| Unity 7 (7000.0.0b2) | 빌드 없이 사용 (`UnityMeshShaderU7.dll`) |
| Unity 6000.7.1f1 | 빌드 없이 사용 (`UnityMeshShaderU67.dll`) |
| 다른 6000.7 / Unity 7 버전 | 먼저 그대로 써 보고, 화면이 URP Lit 과 다르면 DLL 을 다시 빌드 ([11장](#11-dll-을-다시-빌드해야-할-때)) |
| 6000.6 이하 | main 은 그리지 않습니다. `v1.1.0` 태그를 쓰세요 |

Windows x64, Direct3D 12, 메시 셰이더를 지원하는 GPU (NVIDIA RTX 20, AMD RX 6000, Intel Arc 이후), URP 가 필요합니다.
레이트레이싱 그림자는 DXR 1.1 을 지원하는 GPU 에서만 됩니다.

## 2. 설치와 업데이트

프로젝트의 `Assets` 아래에 저장소를 그대로 둡니다. 폴더 이름과 위치는 자유입니다.

```bash
git clone https://github.com/stargiveyou/UnityMeshShader.git Assets/MeshShader
```

그다음 **Project Settings → Player → Other Settings → Graphics APIs for Windows** 에서 Direct3D12 를 맨 위로 옮기고 에디터를 다시 시작합니다.

업데이트할 때는 **에디터를 닫고** `git pull` 하세요. 에디터가 켜져 있으면 DLL 이 잠겨 C# 만 새 버전이 됩니다. 둘이 맞지 않으면 아무것도 그리지 않습니다.

## 3. 첫 물체 그리기

1. 씬에서 MeshFilter 가 있는 물체를 고르고, MeshFilter 컴포넌트 메뉴 (⋮) 에서 **Convert To Meshlet Renderer (Mesh Shader)** 를 누릅니다.
   MeshletAsset 이 만들어지고, `MeshletRenderer` 가 붙고, 머티리얼이 옮겨지고, 원래 MeshRenderer 는 꺼집니다.
2. 만들어진 MeshletAsset (모듈의 `Meshlets` 폴더) 을 고르고 **Settings → Lod → Enabled** 를 켠 뒤 **Rebuild** 를 누릅니다.
   새 에셋은 LOD 가 꺼져 있습니다. 멀리서도 원본 삼각형을 모두 그리므로 켜는 것을 권합니다.
3. `MeshletRenderer` 인스펙터 맨 위의 상태 줄이 `활성: UnityMeshShaderU7…` (6000.7 은 `U67`) 이고 `fails 0` 이면 정상입니다.

여러 메시를 한꺼번에 바꾸려면 Project 창에서 메시나 모델을 고르고 **Assets → HuskyWork → Create Meshlet Asset** 으로 에셋만 만든 뒤 `MeshletRenderer.asset` 에 넣습니다.

`MeshletRenderer` 를 직접 붙였을 때 meshlet 마다 다른 색으로 보이면 `Debug Mode` 가 기본값 (MeshletId) 이기 때문입니다. **Lit (Material)** 로 바꾸세요.

스키닝 (SkinnedMeshRenderer 애니메이션) 은 지원하지 않습니다. 움직이는 물체는 Transform 으로 움직이는 것만 됩니다.

### 머티리얼

URP Lit, Complex Lit, Unlit 머티리얼을 그대로 넣으면 됩니다. MeshRenderer 와 같은 머티리얼을 함께 쓰는 셰이더로 `HuskyWork/Meshlet Lit` 과 `HuskyWork/Meshlet Unlit` 도 있습니다.
Shader Graph 와 직접 만든 셰이더는 연결하기 전에는 이름이 같은 프로퍼티 (`_BaseMap`, `_BaseColor`, `_BumpMap` 등) 만 읽어 Lit (셰이더 이름에 "Unlit" 이 있으면 Unlit) 으로 그리므로 화면이 다를 수 있습니다. 같은 화면을 내려면 [12장](#12-직접-만든-셰이더-연결하기) 처럼 연결합니다.

**표면에 깊이를 주려면 (Parallax Occlusion Mapping):** 머티리얼의 셰이더를 `HuskyWork/Meshlet Lit` 으로 두고 `Height Map` 을 넣은 뒤 `Parallax Occlusion` 을 켭니다. MeshRenderer 와 MeshletRenderer 에서 똑같이 보입니다.

- 높이 맵은 흰색이 폴리곤 면, 검은색이 가장 깊은 곳입니다. `Height Map` 옆의 값이 깊이이고, 텍스처 한 장의 폭에 대한 비율입니다 (0.05 면 1 m 타일에서 5 cm).
- 높이 맵 텍스처는 Import 설정에서 `sRGB` 를 끄고, 노멀맵도 함께 넣으세요. 메시에 탄젠트가 있어야 합니다.
- `Max Steps` 는 픽셀 하나가 높이 맵을 읽는 최대 횟수입니다. 가까이서 경계가 계단처럼 보이면 올리고, 화면을 크게 채우는 바닥의 GPU 시간이 부담이면 내립니다. 먼 곳은 자동으로 적게 읽습니다.
- 끄면 URP Lit 과 같은 방식 (UV 를 한 번 옮김) 입니다. URP Lit 머티리얼은 늘 이 방식입니다.

### 코드로 붙이기

```csharp
using System.Collections.Generic;
using HuskyLibs.Rendering.MeshShader;
using UnityEngine;

public class SpawnMeshlet : MonoBehaviour
{
    public MeshletAsset asset;
    public Material[] materials; // 서브메시 순서

    void Start()
    {
        var r = new GameObject("Meshlet").AddComponent<MeshletRenderer>();
        r.asset = asset;
        r.materials = new List<Material>(materials);
        r.debugMode = MeshletDebugMode.Lit; // 기본값은 meshlet 색
    }
}
```

## 4. 많이 그리기

**같은 물체가 여러 GameObject 로 있을 때:** 그대로 두면 됩니다. 에셋, 머티리얼, 설정, 레이어가 같은 `MeshletRenderer` 는 자동으로 묶여 한 번에 그려집니다 (`Batching`, 기본 켬).

**수천 개를 한 컴포넌트로 그릴 때:** `Instancing` 을 켭니다.

- **Indirect** 를 권합니다. GPU 가 보이는 인스턴스만 골라 그리고, HiZ 컬링 (6장) 도 인스턴스 단위로 됩니다. Indirect 렌더러가 여러 개여도 컬링은 패스 앞에서 한꺼번에 합니다.
- **Direct** 는 모든 인스턴스를 GPU 에서 검사합니다. 인스턴스가 적거나 거의 다 보일 때 쓸 수 있습니다.
- `Instance Source` 가 Grid 면 격자로 놓고, Matrices 면 코드로 위치를 줍니다. 위치는 이 렌더러의 로컬 좌표입니다.

```csharp
r.instancing = MeshletInstancingMode.Indirect;
r.SetInstances(matrices);                   // 전체 설정 (개수가 바뀔 때)
r.SetInstanceTransforms(start, changed);    // 일부만 옮기기. 바뀐 범위만 GPU 로 올라갑니다
r.SetInstanceColors(0, colors);             // 인스턴스마다 색
r.SetInstanceVisible(12, false);            // 숨기기
```

매 프레임 움직이는 예제는 `Samples/MeshletInstanceWaveSample.cs` 입니다. 멀리 있는 인스턴스를 그리지 않으려면 `Instance Cull Distance` 를 씁니다.

## 5. URP 렌더러 고르기

`Shading Path` 는 **Auto** (기본값) 로 두면 됩니다. 카메라가 쓰는 URP 렌더러에 맞춰 바뀝니다.

| URP Rendering Path | meshlet 이 그려지는 방식 | 점 / 스폿 라이트 |
|---|---|---|
| Forward+ | Forward | 받음 |
| Deferred+ | 불투명은 G 버퍼, Unlit / 클리어코트 / 투명은 Forward | 받음 |
| Deferred | 위와 같음 | G 버퍼에 그린 것만 받음 (클리어코트 / 투명은 방향광만) |
| Forward | Forward | **받지 않음** (방향광만) |

점 / 스폿 라이트를 쓰면 **Forward+ 나 Deferred+** 를 고르세요.

한 물체에 Lit 과 Unlit 서브메시가 섞여 있어도 됩니다. Deferred 카메라에서는 서브메시마다 알맞은 방식으로 나눠 그립니다.
레이트레이싱 그림자를 켠 렌더러는 Deferred 카메라에서도 Forward 로 그립니다. 지금 어떤 방식으로 그렸는지는 `MeshletRenderer.shadingPathStatus` 로 알 수 있습니다.

HDR, 후처리, MSAA 를 모두 끈 Forward 카메라처럼 URP 가 화면에 바로 그리는 카메라에서는, meshlet 이 보이면 중간 텍스처를 쓰도록 바뀝니다. 따로 설정할 것은 없습니다. URP 가 화면으로 복사하는 단계가 하나 늘어납니다.

## 6. HiZ 오클루전 컬링

앞의 물체에 완전히 가려진 인스턴스와 meshlet 을 그리지 않습니다. `Occlusion Culling` 이 기본으로 켜져 있고, 화면은 끈 것과 같습니다.

- Indirect 인스턴싱이나 자동 배칭된 물체가 있는 카메라에서 동작합니다. 같은 카메라의 나머지 렌더러는 meshlet 단위로 함께 걸러집니다.
- Indirect 나 배칭이 하나도 없는 카메라에서도 쓰려면 `MeshletHiZ.buildForDirect = true` 로 둡니다. 큰 물체가 많이 가려지는 장면이 아니면 오히려 느려질 수 있습니다.
- 숲이나 건물 사이처럼 많이 가려지는 눈높이 시점에서 이득이 큽니다. 위에서 내려다보는 시점은 이득이 거의 없습니다.
- `Pass Event` 를 기본값 (AfterRenderingOpaques) 에서 바꾸면 Forward 로 그리는 렌더러는 HiZ 를 쓰지 않습니다.

## 7. 그림자, SSAO, SSR, GI, 데칼

- **그림자:** URP 의 메인 / 추가 라이트 그림자를 드리우고 받습니다. `Shadow Casting` 과 `Receive Shadows` 는 MeshRenderer 의 같은 설정과 뜻이 같습니다. 메인 라이트 캐스케이드에는 화면에 보이는 곳에 그림자를 드리울 수 있는 meshlet 만 그립니다. 직접 만든 렌더 패스가 메인 라이트 섀도맵을 화면 밖의 점에서 읽거나 섀도맵 전체를 흐려서 읽으면 `MeshletShadows.receiverCulling` 을 끄세요 (Unity 7 볼륨 안개가 켜진 카메라에서는 자동으로 쓰지 않습니다).
- **PCSS (Unity 7 만):** URP 에셋에서 PCSS 를 켜고 소프트 섀도 품질이 High 인 라이트는 meshlet 에도 URP 와 같은 PCSS 그림자가 나옵니다. 따로 켤 설정은 없습니다.
- **레이트레이싱 그림자:** `Ray Tracing` 을 켜면 메인 라이트 그림자를 섀도맵 대신 레이로 계산합니다. 부드러움, 노이즈 제거 같은 전역 설정은 씬에 `Meshlet Ray Tracing Settings` 컴포넌트를 하나 두고 정합니다.
- **SSAO:** 카메라의 URP 렌더러에 SSAO 가 있으면 자동으로 들어갑니다. 지오메트리를 한 번 더 그리므로, 필요 없는 물체는 `Screen Space Ambient Occlusion` 을 Off 로 둡니다.
- **SSR (Screen Space Reflection):** URP 렌더러에 기능이 있고 볼륨에서 켜져 있으면 불투명 meshlet 이 다른 물체에 비치고 스스로도 반사를 받습니다. 머티리얼의 `Screen Space Reflections` 를 끄면 그 물체는 반사를 받지 않습니다. 투명 meshlet 은 반사 프로브만 씁니다.
- **Screen Space Shadows:** Deferred / Deferred+ 에서는 meshlet 깊이를 그림자 거리까지 미리 그려 URP 의 화면 공간 그림자에 넣습니다. Forward / Forward+ 에서는 meshlet 이 섀도맵을 직접 읽으므로 그림자 모양이 같고 추가 비용이 없습니다.
- **Surface Cache GI (Unity 7 만):** URP 렌더러에 기능이 있고 볼륨에서 켜져 있으면 불투명 meshlet 이 이 간접광을 받습니다. 6000.7 의 URP 에도 이 기능이 있지만 meshlet 은 받지 않고 앰비언트 프로브를 씁니다. meshlet 이 주변의 간접광을 가리고 튕기는 것도 MeshRenderer 와 같습니다: 기능이 켜져 있는 동안 화면에 그려지지 않는 MeshRenderer 를 자동으로 세워 URP 에 알립니다. Hierarchy 에 `Meshlet Surface Cache GI (auto)` 가 보이지만 씬에 저장되지 않으며, 에셋마다 메시 한 벌의 메모리가 더 듭니다. 필요 없는 물체는 `Surface Cache GI Contribution` 을 끕니다. GPU 인스턴싱을 쓰는 렌더러는 받기만 합니다.
- SSR 과 Surface Cache GI, Deferred 의 Screen Space Shadows 는 SSAO 처럼 meshlet 을 한 번 더 그립니다. SSAO 와 함께 켜도 한 번만 더 그립니다.
- **데칼:** Forward+ 는 URP Decal 의 DBuffer 기법만 됩니다. Deferred 는 DBuffer 와 G 버퍼 기법이 됩니다 (G 버퍼 기법은 G 버퍼에 그린 meshlet 만).

## 8. 자주 쓰는 설정

| 인스펙터 | 언제 바꾸나 |
|---|---|
| Lod Pixel Error (기본 1) | 멀리서 모양이 달라 보이면 0.5 처럼 줄이고, 더 빠르게 하려면 늘립니다 |
| Lod Cross Fade (기본 끔) | LOD 가 바뀌는 순간이 눈에 띄면 켭니다. 구간 안에서는 두 단계를 함께 그려 비용이 늘어납니다 |
| Motion Vectors (기본 Auto) | URP 의 TAA 가 아닌 업스케일러 (DLSS 플러그인 등) 에서 잔상이 보이면 Always 로 둡니다 |
| Collect Stats (기본 끔) | 컬링 통계를 인스펙터에 보여 줍니다. GPU 가 meshlet 마다 세므로 볼 때만 켭니다. 빌드한 플레이어에서는 켜 두어도 세지 않습니다 (아래 `collectStatsInPlayer`) |
| Freeze Culling | Game 카메라의 컬링을 고정하고 Scene 뷰에서 무엇이 걸러졌는지 둘러볼 때 |

전역 스위치는 static 이라 스크립트로 바꿉니다. 도메인 리로드 때 기본값으로 돌아가므로 시작할 때마다 넣어야 합니다.

| 스위치 | 기본값 | 끄면 |
|---|---|---|
| `MeshletHiZ.enabled` | true | HiZ 컬링 전체를 끕니다 |
| `MeshletHiZ.meshletCulling` | true | 인스턴스 단위로만 거릅니다 |
| `MeshletPrepare.enabled` | true | Indirect 렌더러들을 패스 앞에서 한꺼번에 컬링하지 않고 드로우마다 컬링합니다 (그림은 같고, 렌더러가 많으면 느립니다) |
| `MeshletEvents.lists` | true | 한 패스의 드로우를 플러그인 이벤트 하나로 넘기지 않고 드로우마다 하나씩 넘깁니다 (그림은 같고, 드로우가 많으면 CPU 시간이 늘어납니다) |
| `MeshletPasses.merge` | true | 종류와 이벤트가 같은 렌더러들의 패스를 하나로 합치지 않고 렌더러마다 하나씩 넣습니다 (그림은 같고, 렌더러가 많으면 CPU 시간이 늘어납니다). GPU 시간을 렌더러마다 나눠 볼 때 끕니다 |
| `MeshletGBuffer.enabled` | true | Deferred 카메라에서도 모두 Forward 로 그립니다 |
| `MeshletBatcher.enabled` | true | 렌더러를 묶지 않습니다 |
| `MeshletShadows.receiverCulling` | true | 그림자가 화면에 닿지 않는 meshlet 도 캐스케이드마다 그립니다 (화면은 같고 느려집니다) |
| `MeshletUrpFeatures.screenSpaceReflection` | true | meshlet 을 SSR 에 넣지 않습니다 |
| `MeshletUrpFeatures.screenSpaceShadows` | true | Deferred 의 Screen Space Shadows 용 깊이를 그리지 않습니다 (meshlet 의 그림자가 틀려집니다) |
| `MeshletUrpFeatures.surfaceCacheGI` | true | meshlet 이 Surface Cache GI 대신 앰비언트 프로브를 받고, 주변의 간접광에도 영향을 주지 않습니다 |
| `MeshletRenderer.collectStatsInPlayer` | false | (켜면) 빌드한 플레이어에서도 Collect Stats 를 켠 렌더러의 통계를 모읍니다 |
| `MeshletVertexPacking.enabled` | true | 정점을 압축하지 않고 올립니다 (에셋 GPU 버퍼 약 2배, 화면 비교용) |

```csharp
static class MeshletStartup
{
    [RuntimeInitializeOnLoadMethod]
    static void Apply() => HuskyLibs.Rendering.MeshShader.MeshletHiZ.buildForDirect = true;
}
```

## 9. 빠르게 쓰는 법

meshlet 이 늘 더 빠른 것은 아닙니다. RTX 4080 에서 잰 결과입니다.

- **LOD 를 켜세요.** LOD 를 끈 성문 2,500 개에서는 meshlet 이 MeshRenderer 보다 6 ~ 32 % 느렸습니다.
- **삼각형이 많고 많이 가려지는 장면에 쓰세요.** 눈높이의 숲 14,400 그루에서 HiZ 를 끄면 4.22 ms, 켜면 3.01 ms 였습니다.
- **노멀맵, 디테일, 패럴랙스는 필요한 머티리얼에만 쓰세요.** 셋 다 없으면 메시 셰이더가 탄젠트를 내보내지 않습니다. 알파 클립 나무 1,000 그루는 노멀맵이 있으면 4.19 ms, 없으면 3.48 ms 였습니다.
- **LOD 크로스페이드는 전환이 눈에 띌 때만 켜세요.** 끄면 (기본값) 알파 클립 물체의 페이드 출력이 빠져, 나무의 그림자 패스가 14 ~ 20 % 짧았습니다.
- **Deferred 카메라는 Auto 그대로 두세요.** G 버퍼로 그리는 쪽이 Forward 와 같거나 빨랐습니다 (숲 11 ~ 14 %).
- **정점 압축은 속도가 아니라 메모리를 줄입니다.** 에셋 GPU 버퍼가 40 ~ 47 % 줄고 GPU 시간은 거의 같습니다. 정밀도 때문에 압축할 수 없는 에셋은 자동으로 원본 크기로 올라갑니다. 화면 차이는 대부분 눈에 띄지 않지만, 잎을 아주 가까이서 보는 장면에서는 조금 더 큽니다 (비교 장면 가운데 가장 나쁜 값 약 41 dB).

프로젝트의 실제 장면에서 MeshRenderer 와 비교하고 정하는 것을 권합니다. `MeshletRenderer` 인스펙터에 패스의 GPU 시간과 컬링 통계 (Collect Stats 를 켰을 때) 가 나옵니다.

## 10. 플레이어 빌드

Windows x64 Standalone 만 됩니다. Player 의 Graphics APIs 에서도 Direct3D12 가 맨 위여야 합니다. 따로 넣을 파일은 없습니다.
쓰지 않는 버전의 `UnityMeshShader*.dll` 도 함께 들어가 빌드 크기가 몇 MB 늘어납니다.

`Screen Space Shadows` 가 켜진 URP 렌더러가 없는 플레이어에서는 레이트레이싱 설정의 `Scene Receivers` 가 동작하지 않습니다.

## 11. DLL 을 다시 빌드해야 할 때

- 7000.0.0b2 / 6000.7.1f1 이 아닌 에디터에서 밝기나 그림자가 URP Lit 과 다르거나 검게 나올 때
- 프로젝트가 URP 의 최대 라이트 수 (`MAX_VISIBLE_LIGHT_COUNT_DESKTOP`) 를 바꿨을 때
- 네이티브 셰이더를 고쳤을 때
- 직접 만든 셰이더를 연결하거나 고쳤을 때. 이때는 에디터를 닫지 않고 창의 버튼으로 빌드합니다 ([12장](#12-직접-만든-셰이더-연결하기))

에디터를 닫고 모듈의 `Source~/build.bat` 을 실행합니다. Visual Studio (C++), Windows SDK, Python 3 이 필요하고, 자세한 내용은 [README 의 네이티브 빌드](README.md#네이티브-빌드-source) 에 있습니다.

## 12. 직접 만든 셰이더 연결하기

meshlet 은 Unity 셰이더를 실행하지 않습니다. 그래서 셰이더의 표면 계산 (색, 노멀, 매끄러움 등) 을 HLSL 함수로 한 번 옮겨 DLL 에 넣어야 합니다.
**Tools → HuskyWork → Meshlet → Create Meshlet Shader** 창이 계산을 옮기는 것 말고는 모두 합니다. 조명, 그림자, 포그, SSAO, Deferred 는 공통 코드가 처리하므로 옮기지 않습니다.

1. 창에 셰이더나 Shader Graph 를 넣습니다. Project 창에서 셰이더를 고르고 **Assets → HuskyWork → Create Meshlet Shader** 를 눌러도 됩니다.
2. 프로퍼티마다 어디로 넘길지 정한 표가 나옵니다. 대부분 그대로 두면 됩니다. 필요 없는 프로퍼티는 끄고, 자리를 바꾸고 싶으면 고칩니다.
3. **파일 만들기** 를 누르면 `Assets/MeshletShaders` 에 `<이름>.hlsl` 과 `<이름>.cs` 가 생깁니다. 이때는 URP Lit 과 이름이 같은 프로퍼티만 화면에 반영됩니다.
4. `<이름>.hlsl` 의 함수 세 개에 원본의 계산을 옮깁니다 (아래 표).
5. 창의 **DLL 빌드** 를 누릅니다. 에디터를 켠 채로 뒤에서 빌드하고, 끝나면 스크립트가 다시 컴파일된 뒤 새 DLL 로 그립니다. 컴파일 오류는 콘솔에 파일과 줄 번호로 나오고, 실패하면 쓰던 DLL 이 그대로 남습니다.

빌드에 필요한 것은 11장과 같습니다 (Visual Studio C++, Windows SDK, Python 3).

| 함수 | 하는 일 |
|---|---|
| `<이름>_Alpha(uv)` | 알파 클립에 쓰는 알파. 그림자와 깊이에도 쓰입니다 |
| `<이름>_NormalTS(i)` | 탄젠트 공간 노멀. 깊이-노멀 프리패스 (SSAO 등) 에도 쓰입니다 |
| `<이름>_Surface(i)` | 색 패스의 `SurfaceData` (`albedo`, `metallic`, `smoothness`, `occlusion`, `emission`). URP 함수를 쓸 수 있습니다 |

| 원본 셰이더 | 옮긴 HLSL |
|---|---|
| `_SnowAmount`, `_SnowColor` 같은 프로퍼티 | 이름 그대로 (`_` 로 시작하지 않는 이름에는 앞에 `_` 가 붙습니다) |
| `SAMPLE_TEXTURE2D(_SnowMap, sampler_SnowMap, uv)` | `Sample_SnowMap(uv)` |
| `TRANSFORM_TEX(uv, _SnowMap)` | `<이름>_Surface` 에서는 그대로, 나머지 두 함수에서는 `uv * _SnowMap_ST.xy + _SnowMap_ST.zw` |
| `UnpackNormalScale(텍스처, 세기)` | `_NormalTS` 에서는 `MeshletUnpackNormalRGorAG(Sample_BumpMap(uv), 세기)` |
| `#if defined(_SNOW_SPARKLE)` (`[Toggle]` 프로퍼티의 키워드) | `if (_SnowSparkle > 0.5)`. 켜지면 1, 꺼지면 0 입니다 |
| 픽셀 위치, 노멀, 탄젠트, UV0 | `i.positionWS`, `i.normalWS` (정규화 전), `i.tangentWS`, `i.uv` (타일링 전) |
| 정점 색 | `MeshletVertexColor(i)`. 창에서 **정점 색 사용** 을 켭니다 |

옮긴 예제는 `Source~/Tests/CustomShader` 에 있습니다. `MeshletExampleSnow.shader` 가 원본, `MeshletExampleSnow.port.hlsl` 이 옮긴 함수입니다.

**나중에 셰이더를 바꿨을 때:** 계산만 고쳤으면 HLSL 을 고치고 다시 빌드합니다. 프로퍼티를 더하거나 뺐으면 창에서 그 셰이더를 다시 열어 **배정 저장** 을 누르고 빌드합니다. 창은 `meshlet-bindings` 와 `meshlet-undef` 로 묶은 부분만 다시 쓰고, 옮겨 적은 계산은 그대로 둡니다.

**알아 둘 것**

- 텍스처는 12개, 색과 숫자는 `Vector4` 8개까지 넘깁니다. 숫자는 `Vector4` 하나에 네 개씩 들어갑니다. 넘치는 프로퍼티는 표에서 꺼지고 이유가 나옵니다.
- 셰이더는 프로젝트마다 32개까지입니다. 셰이더 파일은 모듈 폴더에 쓰지 않으므로 모듈 저장소에 섞이지 않습니다. 폴더는 첫 셰이더를 만들기 전에 창에서 바꿀 수 있습니다.
- 정점을 움직이는 계산 (바람, 휘어짐) 은 연결되지 않습니다. 이름에 "Unlit" 이 든 셰이더와 2D 가 아닌 텍스처도 안 됩니다.
- 빌드한 DLL 의 이름은 `UnityMeshShaderU7_Project.dll` (6000.7 은 `U67`) 입니다. 쓰던 DLL 이 잠겨 있으면 뒤에 번호가 붙고, 쓰지 않는 예전 번호는 다음 빌드 때 지웁니다. 이 DLL 에는 프로젝트의 셰이더가 들어 있어 저장소의 `.gitignore` 에 넣었습니다.
- 빌드하면 모듈의 `Runtime/MeshShaderNativeName*.cs` 도 바뀝니다. 이 프로젝트가 쓸 DLL 이름이므로 모듈 저장소에 올리지 마세요. 모듈을 업데이트 (`git pull`) 한 뒤에는 DLL 을 다시 빌드해야 합니다.
- DLL 에 없는 셰이더는 콘솔에 오류를 남기고 표준 Lit 으로 그립니다.

## 13. 문제가 생겼을 때

| 증상 | 확인할 것 |
|---|---|
| 아무것도 안 보임 | 인스펙터 맨 위 상태 줄의 이유. `크기 불일치` 면 에디터를 닫고 다시 받거나 6000.6 이하인지 확인. `D3D12 가 아님` 이면 Graphics APIs |
| 알록달록한 색으로 보임 | `Debug Mode` 를 Lit (Material) 로 |
| 점 / 스폿 라이트가 안 비침 | URP 렌더러가 Forward 이거나, Deferred 에서 클리어코트 / 투명 머티리얼인지 (5장) |
| 근사 Lit 경고, 밝기가 다름 | URP 라이트 수나 에디터 버전이 DLL 과 다름 (11장) |
| 직접 만든 셰이더가 표준 Lit 처럼 보임 | 연결했는지, 창에 "빌드해야 화면에 나옵니다" 가 나오는지, 콘솔에 DLL 에 없다는 오류가 있는지 (12장) |
| 멀리서 모양이 뭉개짐 | `Lod Pixel Error` 를 줄이거나, 에셋의 `Lod → Max Level` 로 거친 단계를 제한 |
| 움직일 때 잔상 | `Motion Vectors` 가 Off 인지, 외부 업스케일러면 Always 로 (8장) |

## 14. 아직 안 되는 것

- XR, 라이트맵 / APV, 라이트 쿠키, 스키닝
- 직접 만든 셰이더의 정점 변형, Shader Graph 노드의 자동 변환 (표면 계산은 손으로 옮깁니다, 12장)
- Unity 7 의 이차 감쇠, 볼류메트릭 / 분석 포그
- Forward+ 의 스크린 스페이스 데칼
- Deferred / Deferred+ 에서 `HuskyWork/Meshlet Lit` 을 쓴 MeshRenderer 의 클리어코트 (MeshletRenderer 에서는 나옵니다)
- Parallax Occlusion Mapping 으로 파인 곳의 그림자와 윤곽 (물체의 외곽선, 다른 물체와 만나는 선, 드리우는 그림자는 폴리곤 모양 그대로입니다)
- 투명 meshlet 의 SSR 과 Surface Cache GI, GPU 인스턴싱 렌더러가 주변에 주는 간접광 (Surface Cache GI)
- 투명 meshlet 과 URP 투명 물체를 거리순으로 섞어 그리기 (meshlet 이 먼저 그려집니다)
- AMD / Intel GPU 와 레이트레이싱을 쓰는 6000.7.1f1 은 확인하지 않았습니다

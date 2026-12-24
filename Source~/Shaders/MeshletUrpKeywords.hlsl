// MeshletUrpLit.hlsl PS 와 생성되는 스냅샷 컴퓨트(Resources/MeshletUrpSnapshot.compute)가 함께 쓰는 URP 전역 키워드 (2026-11-26).
// 바꾸면 build.bat 을 다시 돌린다 (컴퓨트가 같은 cbuffer 선언을 갖도록).
// ---- 전역 키워드 (PC_High: Forward+, 메인 라이트 캐스케이드 그림자, 소프트 섀도, 추가 라이트 그림자, 반사 프로브 아틀라스,
//      SSAO, 라이트 레이어). 메인 라이트 캐스케이드는 C# 이 넘기는 수로 런타임 처리 (MeshletShadowCoord) ----
#define _MAIN_LIGHT_SHADOWS_CASCADE 1
#define _SHADOWS_SOFT 1
// Unity 7 내장 PCSS (URP 에셋의 Main / Additional Light Shadows PCSS, 2026-12-24): 늘 켜고, 실제로 쓸지는 URP 처럼 라이트의 소프트 품질 값
// (_MainLightShadowParams.y / _AdditionalShadowParams.y = 4) 이 정한다. 에셋에서 끄면 값이 3 이하라 예전 필터 그대로.
// Unity 6 의 URP 에는 PCSS 가 없다 → 정의하지 않는다. 이 키워드로 나뉘는 코드는 모두 #if defined(_SHADOWS_PCSS) 안에 있다
#if UNITY_VERSION >= 70000000
#define _SHADOWS_PCSS 1
#endif
#define _CLUSTER_LIGHT_LOOP 1
#define _ADDITIONAL_LIGHT_SHADOWS 1
#define _REFLECTION_PROBE_BLENDING 1
#define _REFLECTION_PROBE_BOX_PROJECTION 1
#define _REFLECTION_PROBE_ATLAS 1
#define _SCREEN_SPACE_OCCLUSION 1
#define _LIGHT_LAYERS 1
// Unity 7 URP (2026-12-23): 그림자 노멀 바이어스를 받는 쪽에서 (새 프로젝트의 기본값). 캐스터 방식이면 URP 가 바이어스 값을 0 으로 두므로 켜 둬도 같다.
// 이 키워드가 없는 URP (17.7 이하) 는 읽지 않는다
#define _SHADOW_RECEIVER_NORMAL_BIAS 1
// Unity 6.7 / 7 URP 의 노출 (Use Exposure, 2026-12-23): 늘 켜고, 실제로 곱할지는 D.urpFlags 로 정한다 (MeshletUrpLit.hlsl MeshletPreExposure).
// 이 키워드가 없는 URP (17.6 이하) 는 읽지 않는다
#define _EXPOSURE 1
// DBuffer 데칼 (2026-12-02): URP DBuffer.hlsl 이 텍스처 3 개 (_DBufferTexture0..2) 를 선언하게 MRT3 로 고정. 실제 텍스처 수 (URP 렌더러의
// DBuffer Surface Data: 1 Albedo / 2 + Normal / 3 + MAOS, 0 = 데칼 없음) 는 D.urpFlags 로 런타임에 (MeshletLitShared.hlsl MeshletLitApplyDecals).
#define _DBUFFER_MRT3 1


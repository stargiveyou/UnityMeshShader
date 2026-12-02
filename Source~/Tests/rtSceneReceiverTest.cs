// 레이트레이싱 그림자의 URP 수신자 (MeshletRayTracing.sceneReceivers) 검증 (unity script eval, EDIT mode, 2026-11-30).
// 임시 오브젝트 (DontSave) 를 (4000, 300, 4000) 에 두고 임시 카메라 → RT 로 그린다. 씬은 건드리지 않는다 (URP 에셋의 shadowDistance 는 잠깐 바꿨다 되돌린다).
// 장면: URP 바닥 평면 + URP 큐브 / 구 (MeshRenderer) + meshlet Gate (rayTracing 켬) + meshlet Gate B (rayTracing 끔, 그림자 안 드리움).
//   R1 그림자 영역 일치: "그림자 없는 이미지보다 어두운 픽셀" 과 레이트레이싱 그림자 텍스처 (< 0.5) 의 일치율 — sceneReceivers 끔 / 켬
//   R2 섀도 거리 밖: URP shadowDistance 를 줄여 장면이 섀도맵 밖일 때 — 끔 = 바닥 그림자 없음, 켬 = 그대로 있음
//   R3 되돌리기: 렌더 뒤의 전역 키워드 / _MainLightShadowParams 가 sceneReceivers 끈 렌더 뒤와 같은가
//   R4 스냅샷 순서: rayTracing 을 끈 meshlet (섀도맵 수신, 거리 페이드 구간) 의 픽셀이 sceneReceivers 켬 / 끔에서 같은가
//   R5 소프트 섀도 + URP 수신자 이미지
// 결과: %TEMP%/hms-rt/receiver_test.txt, 이미지 Captures/2026-11-30_rt-soft-receivers/receivers/
using UnityEngine;
using UnityEditor;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using HuskyLibs.Rendering.MeshShader;
using System.Text;
using System.Linq;
using System.Collections.Generic;

var sb = new StringBuilder();
string outDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "hms-rt");
System.IO.Directory.CreateDirectory(outDir);
string outFile = System.IO.Path.Combine(outDir, "receiver_test.txt");
string capDir = "Captures/2026-11-30_rt-soft-receivers/receivers";
System.IO.Directory.CreateDirectory(capDir);
void Log(string s) { sb.AppendLine(s); System.IO.File.WriteAllText(outFile, sb.ToString()); }
var temps = new List<Object>();
const int W = 1280, H = 720;
Vector3 O = new Vector3(4000f, 300f, 4000f);
float angleWas = MeshletRayTracing.lightAngularDiameter;
int editSamplesWas = MeshletRayTracing.editModeSamples;
MeshletRayTracing.editModeSamples = 1; // 플레이 모드와 같은 레이 수로 잰다 (편집 모드 최솟값 끔)
bool receiversWas = MeshletRayTracing.sceneReceivers, includeWas = MeshletRayTracing.includeSceneRenderers, asyncWas = ShaderUtil.allowAsyncCompilation;
var urp = (UniversalRenderPipelineAsset)GraphicsSettings.currentRenderPipeline;
float shadowDistanceWas = urp.shadowDistance;

try
{
    ShaderUtil.allowAsyncCompilation = false; // _MAIN_LIGHT_SHADOWS_SCREEN 변형을 바로 컴파일 (아니면 첫 렌더가 임시 셰이더)
    MeshletRayTracing.includeSceneRenderers = true;
    var rt = new RenderTexture(W, H, 24, RenderTextureFormat.ARGB32) { hideFlags = HideFlags.DontSave };
    rt.Create(); temps.Add(rt);
    var camGo = new GameObject("HMS_RtReceiverCam") { hideFlags = HideFlags.DontSave };
    temps.Add(camGo);
    var cam = camGo.AddComponent<Camera>();
    cam.enabled = false; cam.targetTexture = rt; cam.fieldOfView = 50f; cam.nearClipPlane = 0.1f; cam.farClipPlane = 500f;
    cam.clearFlags = CameraClearFlags.SolidColor; cam.backgroundColor = new Color(0.05f, 0.07f, 0.1f);
    var acd = camGo.AddComponent<UniversalAdditionalCameraData>();
    acd.renderPostProcessing = false; acd.antialiasing = AntialiasingMode.None; acd.renderShadows = true;
    var tex = new Texture2D(W, H, TextureFormat.RGBA32, false);
    var shadowTex = new Texture2D(W, H, TextureFormat.R8, false, true);
    temps.Add(tex); temps.Add(shadowTex);
    var sun = Object.FindObjectsByType<Light>().FirstOrDefault(l => l.type == LightType.Directional && l.isActiveAndEnabled);
    Vector3 lightBack = sun ? -sun.transform.forward : Vector3.up;
    Log($"main light: {(sun ? sun.name + " shadows " + sun.shadows + " strength " + sun.shadowStrength : "none")}, URP shadowDistance {shadowDistanceWas}, cascades {urp.shadowCascadeCount}, border {urp.cascadeBorder}, dll={MeshShaderNative.dllName}");

    Color32[] Grab(string png)
    {
        cam.Render(); cam.Render();
        var prev = RenderTexture.active; RenderTexture.active = rt;
        tex.ReadPixels(new Rect(0, 0, W, H), 0, 0); tex.Apply(); RenderTexture.active = prev;
        if (png != null) System.IO.File.WriteAllBytes(capDir + "/" + png, tex.EncodeToPNG());
        return tex.GetPixels32();
    }
    byte[] ReadShadow(string png = null)
    {
        RenderTexture s = MeshletRayTracing.GetShadowTexture(cam);
        if (s == null) throw new System.Exception("그림자 텍스처 없음: " + MeshletRayTracing.status);
        var prev = RenderTexture.active; RenderTexture.active = s;
        shadowTex.ReadPixels(new Rect(0, 0, W, H), 0, 0); shadowTex.Apply(); RenderTexture.active = prev;
        if (png != null) System.IO.File.WriteAllBytes(capDir + "/" + png, shadowTex.EncodeToPNG());
        return shadowTex.GetRawTextureData<byte>().ToArray();
    }
    float Lum(Color32 c) => (0.299f * c.r + 0.587f * c.g + 0.114f * c.b) / 255f;
    bool Bg(Color32 c) => Mathf.Abs(c.r - 13) <= 3 && Mathf.Abs(c.g - 18) <= 3 && Mathf.Abs(c.b - 26) <= 3;
    // 이미지의 그림자 (그림자 없는 이미지보다 15 % 넘게 어두움) 와 레이트레이싱 그림자 텍스처 (< 0.5) 의 일치.
    // 빛을 등진 면 (N·L ≤ 0) 은 이미지로 그림자를 알 수 없어 빛을 받는 픽셀 (그림자 없는 이미지가 충분히 밝은 것) 만 센다.
    string Agreement(Color32[] image, Color32[] unshadowed, byte[] shadow)
    {
        int n = 0, both = 0, imageOnly = 0, rtOnly = 0;
        for (int i = 0; i < image.Length; i++)
        {
            if (Bg(unshadowed[i])) continue;
            float lu = Lum(unshadowed[i]);
            if (lu < 0.25f) continue;
            n++;
            bool inImage = Lum(image[i]) < lu * 0.85f, inRt = shadow[i] < 128;
            if (inImage && inRt) both++; else if (inImage) imageOnly++; else if (inRt) rtOnly++;
        }
        return $"빛 받는 px {n}: 둘 다 그림자 {100.0 * both / n:F2}%, 이미지만 {100.0 * imageOnly / n:F2}%, 레이트레이싱 텍스처만 {100.0 * rtOnly / n:F2}%";
    }
    MeshletRenderer Make(string name, Vector3 pos, float scale)
    {
        var a = AssetDatabase.LoadAssetAtPath<MeshletAsset>("Assets/_HuskyWork/MeshShader/Meshlets/LOD/Gate_400_01_LOD0_Meshlets_LOD.asset");
        var go = new GameObject(name) { hideFlags = HideFlags.DontSave };
        temps.Add(go);
        go.SetActive(false);
        go.transform.position = pos; go.transform.localScale = Vector3.one * scale;
        var r = go.AddComponent<MeshletRenderer>();
        var model = AssetDatabase.LoadAssetAtPath<GameObject>(AssetDatabase.GetAssetPath(a.sourceMesh));
        r.asset = a; r.materials = model.GetComponentsInChildren<MeshRenderer>(true).First().sharedMaterials.ToList();
        r.renderInSceneView = false; r.collectStats = false; r.motionVectors = MeshletMotionVectorMode.Off; r.debugMode = MeshletDebugMode.Lit; r.SyncSubmeshVisibility();
        return r;
    }
    GameObject Primitive(PrimitiveType type, string name, Vector3 pos, Vector3 scale)
    {
        var go = GameObject.CreatePrimitive(type);
        go.name = name; go.hideFlags = HideFlags.DontSave; temps.Add(go);
        Object.DestroyImmediate(go.GetComponent<Collider>());
        go.transform.position = pos; go.transform.localScale = scale;
        return go;
    }

    var gateAsset = AssetDatabase.LoadAssetAtPath<MeshletAsset>("Assets/_HuskyWork/MeshShader/Meshlets/LOD/Gate_400_01_LOD0_Meshlets_LOD.asset");
    float gateScale = 6f / gateAsset.localBounds.extents.magnitude;
    Vector3 gateCenter = gateAsset.localBounds.center * gateScale;
    float groundY = O.y + Mathf.Min(gateCenter.y - gateAsset.localBounds.extents.y * gateScale, 0f);
    var gate = Make("HMS_RecvGate", O, gateScale);
    gate.gameObject.SetActive(true);
    var gateB = Make("HMS_RecvGateB", O + new Vector3(11f, 0f, 3f), gateScale * 0.6f);
    gateB.shadowCasting = ShadowCastingMode.Off; gateB.rayTracing = false;
    Primitive(PrimitiveType.Plane, "HMS_RecvGround", new Vector3(O.x, groundY, O.z), Vector3.one * 8f);
    var cube = Primitive(PrimitiveType.Cube, "HMS_RecvCube", new Vector3(O.x - 7f, groundY + 1.5f, O.z - 2f), Vector3.one * 3f);
    cube.transform.rotation = Quaternion.Euler(0f, 30f, 0f);
    Primitive(PrimitiveType.Sphere, "HMS_RecvSphere", new Vector3(O.x - 3.5f, groundY + 1f, O.z - 5f), Vector3.one * 2f);
    Primitive(PrimitiveType.Cube, "HMS_RecvFloating", new Vector3(O.x + 3f, groundY, O.z - 6f) + lightBack * 6f, Vector3.one * 1.5f);
    Vector3 look = O + gateCenter + new Vector3(0f, -1.5f, 0f);
    camGo.transform.position = look + new Vector3(3f, 8f, -20f); camGo.transform.LookAt(look);
    float camToScene = Vector3.Distance(camGo.transform.position, look);
    Log($"카메라 → 장면 중심 {camToScene:F1} m");

    string KeywordState() =>
        $"SCREEN={Shader.IsKeywordEnabled("_MAIN_LIGHT_SHADOWS_SCREEN")} MAIN={Shader.IsKeywordEnabled("_MAIN_LIGHT_SHADOWS")} CASCADE={Shader.IsKeywordEnabled("_MAIN_LIGHT_SHADOWS_CASCADE")} " +
        $"_MainLightShadowParams={Shader.GetGlobalVector("_MainLightShadowParams").ToString("F6")}";

    // ---- R1 그림자 영역 일치 (하드 섀도 — 가장자리가 또렷해 비교가 쉽다) ----
    MeshletRayTracing.lightAngularDiameter = 0f;
    MeshletRayTracing.sceneReceivers = false;
    gate.rayTracing = false;
    acd.renderShadows = false;
    var unshadowed = Grab("r1_no_shadows.png");
    acd.renderShadows = true;
    var shadowMap = Grab("r1_shadowmap.png");
    string stateShadowMap = KeywordState();
    gate.rayTracing = true;
    var receiversOff = Grab("r1_rt_receivers_off.png");
    var shadow = ReadShadow("r1_rt_shadow_texture.png");
    string stateOff = KeywordState();
    Log($"R1 섀도맵만 (rayTracing 끔): {Agreement(shadowMap, unshadowed, shadow)}");
    Log($"R1 rayTracing 켬, sceneReceivers 끔 (바닥 / 큐브는 섀도맵): {Agreement(receiversOff, unshadowed, shadow)}   [{MeshletRayTracing.sceneReceiverStatus}]");
    MeshletRayTracing.sceneReceivers = true;
    var receiversOn = Grab("r1_rt_receivers_on.png");
    string stateOn = KeywordState();
    Log($"R1 rayTracing 켬, sceneReceivers 켬: {Agreement(receiversOn, unshadowed, ReadShadow())}   [{MeshletRayTracing.sceneReceiverStatus}]");

    // ---- R3 되돌리기 ----
    Log($"R3 렌더 뒤 전역 상태\n   섀도맵만        : {stateShadowMap}\n   sceneReceivers 끔: {stateOff}\n   sceneReceivers 켬: {stateOn}\n   → {(stateOn == stateOff ? "같음 (되돌림 확인)" : "다름!")}");
    MeshletRayTracing.sceneReceivers = false;
    var again = Grab(null);
    int diff = 0;
    for (int i = 0; i < again.Length; i++) if (again[i].r != receiversOff[i].r || again[i].g != receiversOff[i].g || again[i].b != receiversOff[i].b) diff++;
    Log($"R3 다시 sceneReceivers 끔: 처음 끈 이미지와 다른 px {diff} (0 이어야 함)");

    // ---- R4 스냅샷 순서: rayTracing 끈 meshlet (Gate B) 이 섀도맵 거리 페이드 구간에 있을 때 ----
    {
        float distB = Vector3.Distance(camGo.transform.position, gateB.transform.position + gateCenter * 0.6f);
        urp.shadowDistance = distB / 0.93f; // Gate B 가 페이드 구간 (끝에서 7 % 안쪽) 에 오게
        MeshletRayTracing.sceneReceivers = false;
        var withoutB = Grab(null);
        gateB.gameObject.SetActive(true);
        var offB = Grab("r4_gateB_receivers_off.png");
        MeshletRayTracing.sceneReceivers = true;
        var onB = Grab("r4_gateB_receivers_on.png");
        int maskCount = 0, changed = 0, maxDiff = 0;
        for (int i = 0; i < offB.Length; i++)
        {
            // Gate B 의 픽셀 = B 를 켰을 때 달라진 픽셀 (B 는 그림자를 드리우지 않는다)
            if (Mathf.Abs(offB[i].r - withoutB[i].r) + Mathf.Abs(offB[i].g - withoutB[i].g) + Mathf.Abs(offB[i].b - withoutB[i].b) < 24) continue;
            maskCount++;
            int d = Mathf.Max(Mathf.Abs(onB[i].r - offB[i].r), Mathf.Max(Mathf.Abs(onB[i].g - offB[i].g), Mathf.Abs(onB[i].b - offB[i].b)));
            if (d > 0) changed++;
            maxDiff = Mathf.Max(maxDiff, d);
        }
        Log($"R4 Gate B (rayTracing 끔, 카메라에서 {distB:F1} m, shadowDistance {urp.shadowDistance:F1}): 픽셀 {maskCount}, sceneReceivers 켬 / 끔에서 다른 px {changed} (최대 차 {maxDiff}) — 0 이어야 함 (스냅샷이 되돌린 뒤의 값을 읽음)");
        gateB.gameObject.SetActive(false);
        urp.shadowDistance = shadowDistanceWas;
    }

    // ---- R2 섀도 거리 밖 ----
    {
        urp.shadowDistance = camToScene * 0.4f;
        MeshletRayTracing.sceneReceivers = false;
        var farOff = Grab("r2_beyond_shadow_distance_receivers_off.png");
        var farShadow = ReadShadow();
        Log($"R2 shadowDistance {urp.shadowDistance:F1} m (장면은 그 밖), sceneReceivers 끔: {Agreement(farOff, unshadowed, farShadow)}");
        MeshletRayTracing.sceneReceivers = true;
        var farOn = Grab("r2_beyond_shadow_distance_receivers_on.png");
        Log($"R2 같은 설정, sceneReceivers 켬: {Agreement(farOn, unshadowed, ReadShadow())}");
        int d2 = 0;
        for (int i = 0; i < farOn.Length; i++) if (Mathf.Abs(farOn[i].g - receiversOn[i].g) > 2) d2++;
        Log($"   섀도 거리 안이던 R1 (sceneReceivers 켬) 이미지와 다른 px {100.0 * d2 / farOn.Length:F3}% (URP 추가 라이트 / 캐스케이드 무관 — 0 에 가까워야 함)");
        urp.shadowDistance = shadowDistanceWas;
    }

    // ---- R5 소프트 섀도 + URP 수신자 ----
    MeshletRayTracing.lightAngularDiameter = 2f;
    MeshletRayTracing.sceneReceivers = true;
    for (int n = 0; n < 32; n++) cam.Render();
    Grab("r5_soft_2deg_receivers_on.png"); ReadShadow("r5_soft_2deg_shadow_texture.png");
    Log($"R5 방식: {MeshletRayTracing.modeStatus} | {MeshletRayTracing.sceneReceiverStatus}\n   {MeshletRayTracing.status}");
}
catch (System.Exception e) { Log("EXCEPTION: " + e); }
finally
{
    MeshletRayTracing.editModeSamples = editSamplesWas;
    urp.shadowDistance = shadowDistanceWas;
    MeshletRayTracing.lightAngularDiameter = angleWas; MeshletRayTracing.sceneReceivers = receiversWas; MeshletRayTracing.includeSceneRenderers = includeWas;
    ShaderUtil.allowAsyncCompilation = asyncWas;
    for (int i = temps.Count - 1; i >= 0; --i) if (temps[i] != null) Object.DestroyImmediate(temps[i]);
}
Log($"fails={MeshShaderNative.failCount} lastError='{MeshShaderNative.LastError}'");
Log("DONE");
return sb.ToString();

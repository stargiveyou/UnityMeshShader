// 레이트레이싱 그림자 URP 수신자 — 셰이더 변형 탐침 + URP Screen Space Shadows 와 같은 렌더러에서 공존 (unity script eval, EDIT mode, 2026-11-30).
// 임시 오브젝트 (DontSave) 를 (4000, 300, 4000) 에 두고 임시 카메라 → RT 로 그린다. 씬은 건드리지 않는다.
//   P 탐침: 에디터에서는 "변형 있음" 이 나와야 한다. 진단 스위치로 "없음" 을 흉내 내면 경고를 남기고 걸지 않아야 한다
//           (이미지가 sceneReceivers 끈 것과 픽셀 동일), 되돌리면 다시 건다.
//   C 공존: 활성 파이프라인 에셋의 렌더러 목록 끝에 임시 렌더러 (첫 렌더러의 사본 + Screen Space Shadows 기능) 를 잠깐 넣고
//           테스트 카메라가 그 렌더러를 쓴다. sceneReceivers 켬 → 그림자 영역이 레이트레이싱 텍스처와 일치하고, 섀도 거리 밖에서도
//           유지되고, 기본 렌더러에서 켠 이미지와 같아야 한다. 끝나면 임시 렌더러를 빼고 에셋 파일이 바이트 동일한지 확인한다.
// 결과: %TEMP%/hms-rt/coexist_test.txt, 이미지 Captures/2026-11-30_rt-soft-receivers/coexist/
using UnityEngine;
using UnityEditor;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using HuskyLibs.Rendering.MeshShader;
using System.Text;
using System.Linq;
using System.Reflection;
using System.Collections.Generic;

var sb = new StringBuilder();
string outDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "hms-rt");
System.IO.Directory.CreateDirectory(outDir);
string outFile = System.IO.Path.Combine(outDir, "coexist_test.txt");
string capDir = "Captures/2026-11-30_rt-soft-receivers/coexist";
System.IO.Directory.CreateDirectory(capDir);
void Log(string s) { sb.AppendLine(s); System.IO.File.WriteAllText(outFile, sb.ToString()); }
var temps = new List<Object>();
const int W = 1280, H = 720;
const string kTempRenderer = "Assets/_HuskyWork/MeshShader/PlayerTest/Scene/CoexistTestSssRenderer.asset";
Vector3 O = new Vector3(4000f, 300f, 4000f);
float angleWas = MeshletRayTracing.lightAngularDiameter;
int editSamplesWas = MeshletRayTracing.editModeSamples;
bool receiversWas = MeshletRayTracing.sceneReceivers, includeWas = MeshletRayTracing.includeSceneRenderers, asyncWas = ShaderUtil.allowAsyncCompilation;
var urp = (UniversalRenderPipelineAsset)GraphicsSettings.currentRenderPipeline;
string urpPath = AssetDatabase.GetAssetPath(urp);
string root = System.IO.Path.GetDirectoryName(Application.dataPath).Replace('\\', '/') + "/";
float shadowDistanceWas = urp.shadowDistance;
byte[] urpBackup = System.IO.File.ReadAllBytes(root + urpPath);
bool appended = false;
var forceMissing = typeof(MeshletRayTracing).GetField("s_DebugForceVariantMissing", BindingFlags.Static | BindingFlags.NonPublic);
int warnings = 0;
Application.LogCallback onLog = (condition, stack, type) => { if (type == LogType.Warning && condition.StartsWith("[MeshletRayTracing]")) { warnings++; Log("   [경고] " + condition); } };
Application.logMessageReceived += onLog;

try
{
    ShaderUtil.allowAsyncCompilation = false;
    MeshletRayTracing.includeSceneRenderers = true;
    MeshletRayTracing.lightAngularDiameter = 0f;
    MeshletRayTracing.editModeSamples = 1;
    var rt = new RenderTexture(W, H, 24, RenderTextureFormat.ARGB32) { hideFlags = HideFlags.DontSave };
    rt.Create(); temps.Add(rt);
    var camGo = new GameObject("HMS_RtCoexistCam") { hideFlags = HideFlags.DontSave };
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

    Color32[] Grab(string png)
    {
        cam.Render(); cam.Render();
        var prev = RenderTexture.active; RenderTexture.active = rt;
        tex.ReadPixels(new Rect(0, 0, W, H), 0, 0); tex.Apply(); RenderTexture.active = prev;
        if (png != null) System.IO.File.WriteAllBytes(capDir + "/" + png, tex.EncodeToPNG());
        return tex.GetPixels32();
    }
    byte[] ReadShadow()
    {
        RenderTexture s = MeshletRayTracing.GetShadowTexture(cam);
        if (s == null) throw new System.Exception("그림자 텍스처 없음: " + MeshletRayTracing.status);
        var prev = RenderTexture.active; RenderTexture.active = s;
        shadowTex.ReadPixels(new Rect(0, 0, W, H), 0, 0); shadowTex.Apply(); RenderTexture.active = prev;
        return shadowTex.GetRawTextureData<byte>().ToArray();
    }
    float Lum(Color32 c) => (0.299f * c.r + 0.587f * c.g + 0.114f * c.b) / 255f;
    bool Bg(Color32 c) => Mathf.Abs(c.r - 13) <= 3 && Mathf.Abs(c.g - 18) <= 3 && Mathf.Abs(c.b - 26) <= 3;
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
    int Diff(Color32[] a, Color32[] b)
    {
        int d = 0;
        for (int i = 0; i < a.Length; i++) if (a[i].r != b[i].r || a[i].g != b[i].g || a[i].b != b[i].b) d++;
        return d;
    }
    string KeywordState() =>
        $"SCREEN={Shader.IsKeywordEnabled("_MAIN_LIGHT_SHADOWS_SCREEN")} MAIN={Shader.IsKeywordEnabled("_MAIN_LIGHT_SHADOWS")} CASCADE={Shader.IsKeywordEnabled("_MAIN_LIGHT_SHADOWS_CASCADE")} " +
        $"_MainLightShadowParams={Shader.GetGlobalVector("_MainLightShadowParams").ToString("F6")}";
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
    var gate = Make("HMS_CoexGate", O, gateScale);
    gate.gameObject.SetActive(true);
    var gateB = Make("HMS_CoexGateB", O + new Vector3(11f, 0f, 3f), gateScale * 0.6f);
    gateB.shadowCasting = ShadowCastingMode.Off; gateB.rayTracing = false;
    Primitive(PrimitiveType.Plane, "HMS_CoexGround", new Vector3(O.x, groundY, O.z), Vector3.one * 8f);
    Primitive(PrimitiveType.Cube, "HMS_CoexCube", new Vector3(O.x - 7f, groundY + 1.5f, O.z - 2f), Vector3.one * 3f).transform.rotation = Quaternion.Euler(0f, 30f, 0f);
    Primitive(PrimitiveType.Cube, "HMS_CoexFloating", new Vector3(O.x + 3f, groundY, O.z - 6f) + lightBack * 6f, Vector3.one * 1.5f);
    Vector3 look = O + gateCenter + new Vector3(0f, -1.5f, 0f);
    camGo.transform.position = look + new Vector3(3f, 8f, -20f); camGo.transform.LookAt(look);
    float camToScene = Vector3.Distance(camGo.transform.position, look);

    // 기준 이미지 (기본 렌더러)
    MeshletRayTracing.sceneReceivers = false;
    gate.rayTracing = false;
    acd.renderShadows = false;
    var unshadowed = Grab(null);
    acd.renderShadows = true;
    gate.rayTracing = true;
    var defaultOff = Grab("p_default_renderer_receivers_off.png");

    // ---- P 탐침 ----
    MeshletRayTracing.ResetScreenShadowVariantCheck();
    Log($"P 시작: screenShadowVariantAvailable={(MeshletRayTracing.screenShadowVariantAvailable?.ToString() ?? "null (확인 전)")}");
    MeshletRayTracing.sceneReceivers = true;
    var defaultOn = Grab("p_default_renderer_receivers_on.png");
    Log($"P 처음 건 프레임 상태: {MeshletRayTracing.sceneReceiverStatus}");
    AsyncGPUReadback.WaitAllRequests();
    Log($"P 탐침 결과 (에디터): screenShadowVariantAvailable={MeshletRayTracing.screenShadowVariantAvailable} — True 여야 함");
    Log($"P sceneReceivers 켬: {Agreement(defaultOn, unshadowed, ReadShadow())}  [{MeshletRayTracing.sceneReceiverStatus}]");

    forceMissing.SetValue(null, true);
    MeshletRayTracing.ResetScreenShadowVariantCheck();
    cam.Render();
    AsyncGPUReadback.WaitAllRequests();
    Log($"P 변형 없음 흉내: screenShadowVariantAvailable={MeshletRayTracing.screenShadowVariantAvailable} — False 여야 함, 경고 {warnings}개");
    var missing = Grab("p_variant_missing.png");
    Log($"P 변형 없음: 상태 [{MeshletRayTracing.sceneReceiverStatus}]");
    Log($"P 변형 없음: sceneReceivers 끈 이미지와 다른 px {Diff(missing, defaultOff)} (0 이어야 함 — 걸지 않는다), 전역 상태 {KeywordState()}");
    forceMissing.SetValue(null, false);
    MeshletRayTracing.ResetScreenShadowVariantCheck();
    cam.Render();
    AsyncGPUReadback.WaitAllRequests();
    var restored = Grab(null);
    Log($"P 되돌림: screenShadowVariantAvailable={MeshletRayTracing.screenShadowVariantAvailable}, 처음 켠 이미지와 다른 px {Diff(restored, defaultOn)} (0 이어야 함)");
    string stateDefault = KeywordState();

    // ---- C 공존: 임시 렌더러 (Screen Space Shadows 포함) ----
    var uso = new SerializedObject(urp);
    var list = uso.FindProperty("m_RendererDataList");
    string source = AssetDatabase.GetAssetPath(list.GetArrayElementAtIndex(0).objectReferenceValue);
    AssetDatabase.DeleteAsset(kTempRenderer);
    if (!AssetDatabase.CopyAsset(source, kTempRenderer)) throw new System.Exception("렌더러 사본을 만들 수 없음: " + source);
    var rd = AssetDatabase.LoadAssetAtPath<ScriptableRendererData>(kTempRenderer);
    var featureType = typeof(UniversalRendererData).Assembly.GetType("UnityEngine.Rendering.Universal.ScreenSpaceShadows");
    var feature = (ScriptableRendererFeature)ScriptableObject.CreateInstance(featureType);
    feature.name = "ScreenSpaceShadows";
    AssetDatabase.AddObjectToAsset(feature, rd);
    AssetDatabase.SaveAssets();
    AssetDatabase.TryGetGUIDAndLocalFileIdentifier(feature, out string _, out long localId);
    var rso = new SerializedObject(rd);
    var features = rso.FindProperty("m_RendererFeatures");
    var map = rso.FindProperty("m_RendererFeatureMap");
    features.arraySize++;
    features.GetArrayElementAtIndex(features.arraySize - 1).objectReferenceValue = feature;
    map.arraySize++;
    map.GetArrayElementAtIndex(map.arraySize - 1).longValue = localId;
    rso.ApplyModifiedPropertiesWithoutUndo();
    EditorUtility.SetDirty(rd);
    list.arraySize++;
    int rendererIndex = list.arraySize - 1;
    list.GetArrayElementAtIndex(rendererIndex).objectReferenceValue = rd;
    uso.ApplyModifiedPropertiesWithoutUndo();
    EditorUtility.SetDirty(urp);
    AssetDatabase.SaveAssets();
    appended = true;
    acd.SetRenderer(rendererIndex);
    Log($"C 임시 렌더러 {rendererIndex}: 기능 [{string.Join(", ", rd.rendererFeatures.Select(f => f ? f.GetType().Name + (f.isActive ? "" : "(off)") : "null"))}]");

    MeshletRayTracing.sceneReceivers = false;
    var sssOff = Grab("c_sss_renderer_receivers_off.png");
    Log($"C sceneReceivers 끔 (URP Screen Space Shadows 가 섀도맵으로 만든 그림자): {Agreement(sssOff, unshadowed, ReadShadow())}");
    string stateSssOff = KeywordState();
    MeshletRayTracing.sceneReceivers = true;
    var sssOn = Grab("c_sss_renderer_receivers_on.png");
    Log($"C sceneReceivers 켬: {Agreement(sssOn, unshadowed, ReadShadow())}  [{MeshletRayTracing.sceneReceiverStatus}]");
    Log($"C 기본 렌더러에서 켠 이미지와 다른 px {Diff(sssOn, defaultOn)} / {sssOn.Length} (0 에 가까워야 함)");
    string stateSssOn = KeywordState();
    Log($"C 렌더 뒤 전역 상태\n   기본 렌더러 켬      : {stateDefault}\n   SSS 렌더러 끔       : {stateSssOff}\n   SSS 렌더러 켬       : {stateSssOn}\n   → {(stateSssOn == stateSssOff ? "같음" : "다름!")}");

    urp.shadowDistance = camToScene * 0.4f;
    var farOn = Grab("c_sss_renderer_far_receivers_on.png");
    Log($"C 섀도 거리 밖 (shadowDistance {urp.shadowDistance:F1} m, 장면 {camToScene:F1} m) 켬: {Agreement(farOn, unshadowed, ReadShadow())}");
    MeshletRayTracing.sceneReceivers = false;
    var farOff = Grab("c_sss_renderer_far_receivers_off.png");
    Log($"C 섀도 거리 밖 끔: {Agreement(farOff, unshadowed, ReadShadow())}");
    urp.shadowDistance = shadowDistanceWas;

    // rayTracing 을 끈 meshlet (섀도맵 페이드 구간) 이 켬 / 끔에서 같은가
    {
        float distB = Vector3.Distance(camGo.transform.position, gateB.transform.position + gateCenter * 0.6f);
        urp.shadowDistance = distB / 0.93f;
        MeshletRayTracing.sceneReceivers = false;
        var withoutB = Grab(null);
        gateB.gameObject.SetActive(true);
        var offB = Grab(null);
        MeshletRayTracing.sceneReceivers = true;
        var onB = Grab(null);
        int maskCount = 0, changed = 0;
        for (int i = 0; i < offB.Length; i++)
        {
            if (Mathf.Abs(offB[i].r - withoutB[i].r) + Mathf.Abs(offB[i].g - withoutB[i].g) + Mathf.Abs(offB[i].b - withoutB[i].b) < 24) continue;
            maskCount++;
            if (onB[i].r != offB[i].r || onB[i].g != offB[i].g || onB[i].b != offB[i].b) changed++;
        }
        Log($"C rayTracing 끈 meshlet (Gate B, {distB:F1} m, shadowDistance {urp.shadowDistance:F1}): 픽셀 {maskCount}, 켬 / 끔에서 다른 px {changed} (0 이어야 함)");
        gateB.gameObject.SetActive(false);
        urp.shadowDistance = shadowDistanceWas;
    }
}
catch (System.Exception e) { Log("EXCEPTION: " + e); }
finally
{
    Application.logMessageReceived -= onLog;
    forceMissing.SetValue(null, false);
    MeshletRayTracing.ResetScreenShadowVariantCheck();
    urp.shadowDistance = shadowDistanceWas;
    for (int i = temps.Count - 1; i >= 0; --i) if (temps[i] != null) Object.DestroyImmediate(temps[i]);
    if (appended)
    {
        var uso = new SerializedObject(urp);
        var list = uso.FindProperty("m_RendererDataList");
        int before = list.arraySize;
        list.DeleteArrayElementAtIndex(before - 1);
        if (list.arraySize == before)
            list.DeleteArrayElementAtIndex(before - 1);
        uso.ApplyModifiedPropertiesWithoutUndo();
        EditorUtility.SetDirty(urp);
        AssetDatabase.SaveAssets();
    }
    AssetDatabase.DeleteAsset(kTempRenderer);
    bool identical = System.IO.File.ReadAllBytes(root + urpPath).SequenceEqual(urpBackup);
    if (!identical)
    {
        System.IO.File.WriteAllBytes(root + urpPath, urpBackup);
        AssetDatabase.ImportAsset(urpPath, ImportAssetOptions.ForceUpdate);
    }
    Log($"정리: 임시 렌더러 제거, {urpPath} {(identical ? "바이트 동일" : "달라서 백업으로 복구")}");
    MeshletRayTracing.lightAngularDiameter = angleWas; MeshletRayTracing.editModeSamples = editSamplesWas;
    MeshletRayTracing.sceneReceivers = receiversWas; MeshletRayTracing.includeSceneRenderers = includeWas;
    ShaderUtil.allowAsyncCompilation = asyncWas;
}
Log($"fails={MeshShaderNative.failCount} lastError='{MeshShaderNative.LastError}'");
Log("DONE");
return sb.ToString();

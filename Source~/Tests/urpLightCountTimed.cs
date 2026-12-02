// Indirect 드로우 + 프레임 겹침 셰이딩 문제 재현 / 원인 나누기 (2026-11-30, PLAY mode). urpLightCountContinuous.cs 를 바탕으로
// 연속 렌더링 캡처를 프레임 수를 늘려 가며 (1, 3, 11, 51 프레임) 찍고 마지막에 수동 cam.Render 와 비교한다 (수동 = MeshRenderer 와 같은 정답).
// 결과 (2026-11-30, 32 설정 DLL): 3 프레임까지 같고 11 프레임부터 26.8 dB (추가 라이트 셰이딩 어두움, 실루엣 같음).
//   고쳐지는 조건: QualitySettings.maxQueuedFrames 1 (queue1), Direct 인스턴싱 (direct), 점광원 없음 (nolights), 매 프레임 ReadPixels (GPU 동기).
//   그대로인 조건: 씬의 다른 MeshletRenderer 끔 (isolate), 커스텀 셰이더 끔 (registryoff), meshlet SSAO 끔 (ssaooff), URP SSAO 끔 (urpssaooff),
//   HiZ 끔 (hizoff), 카메라 그림자 끔 (noshadows), 다른 Forward+ 렌더러 (renderer1), 스냅샷 버퍼 링 (코드 실험, 되돌림).
//   스냅샷 내용은 프레임마다 같다 (시간 값만 다름). → Indirect 경로의 프레임 간 GPU 경쟁 (플러그인 소유 컬링 버퍼?) 로 추정, 미해결.
// 변형은 %TEMP%/hms-lightcount/<이름>.txt 빈 파일로 켠다 (이름은 위 괄호). 출력: timed_<tag>_*.png + timed_<tag>.txt, 비교는 imgdiff (python).
using UnityEngine;
using UnityEditor;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using HuskyLibs.Rendering.MeshShader;
using MeshShaderPaths = HuskyLibs.Rendering.MeshShader.Editor.MeshShaderPaths;
using MeshletEditorUtility = HuskyLibs.Rendering.MeshShader.Editor.MeshletEditorUtility;
using System;
using System.IO;
using System.Text;
using System.Linq;
using System.Collections.Generic;
using Object = UnityEngine.Object;

string outDir = Path.Combine(Path.GetTempPath(), "hms-lightcount") + "/";
Directory.CreateDirectory(outDir);
if (!EditorApplication.isPlaying)
    return "needs Play mode";
// 변형 (출력 폴더의 빈 파일로 켬): isolate.txt = 씬의 다른 MeshletRenderer 끔, registryoff.txt = 커스텀 셰이더 등록 끔 (표준 Lit 표면),
// ssaooff.txt = MeshletSsao.enabled 끔
bool Flag(string n) => File.Exists(Path.Combine(Path.GetTempPath(), "hms-lightcount", n + ".txt"));
string tag = $"{UniversalRenderPipeline.maxVisibleAdditionalLights}_{MeshShaderNative.dllName}" + (Flag("isolate") ? "_iso" : "") +
             (Flag("registryoff") ? "_noreg" : "") + (Flag("ssaooff") ? "_nossao" : "");
bool registryWas = MeshletShaderRegistry.enabled, ssaoWas = MeshletSsao.enabled;
ScriptableRendererFeature urpSsao = null; bool urpSsaoWas = false;
if (Flag("urpssaooff"))
{
    var urpAsset = GraphicsSettings.currentRenderPipeline;
    var list = urpAsset?.GetType().GetField("m_RendererDataList", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)?.GetValue(urpAsset) as ScriptableRendererData[];
    urpSsao = list?[0]?.rendererFeatures.FirstOrDefault(f => f != null && f.GetType().Name.Contains("ScreenSpaceAmbientOcclusion"));
    urpSsaoWas = urpSsao != null && urpSsao.isActive;
    if (urpSsao != null) urpSsao.SetActive(false);
    tag += "_nourpssao";
}
if (Flag("nolights")) tag += "_nolights";
if (Flag("renderer1")) tag += "_r1";
int queuedWas = QualitySettings.maxQueuedFrames; if (Flag("queue1")) { QualitySettings.maxQueuedFrames = 1; tag += "_q1"; }
if (Flag("noshadows")) tag += "_noshadow";
if (Flag("direct")) tag += "_direct";
if (Flag("instid")) tag += "_instid";
bool hizWas = MeshletHiZ.enabled; if (Flag("hizoff")) { MeshletHiZ.enabled = false; tag += "_nohiz"; }
bool batchWas = MeshletBatcher.enabled;
if (Flag("registryoff")) MeshletShaderRegistry.enabled = false;
if (Flag("ssaooff")) MeshletSsao.enabled = false;
string outFile = outDir + $"timed_{tag}.txt";
File.Delete(outFile);
var log = new StringBuilder($"tag {tag} urpAvailable={MeshletUrpLighting.available} registry={MeshletShaderRegistry.enabled}\n");
var temps = new List<Object>();
var disabledCams = new List<Camera>();
var disabledRenderers = new List<MeshletRenderer>();
// 1 이면 테스트 동안 씬의 다른 MeshletRenderer 를 끈다 (Scene 뷰 카메라도 URP Lit meshlet 을 그려 스냅샷 버퍼를 같이 쓰는지 확인)
bool isolate = File.Exists(outDir + "isolate.txt");
const int W = 1920, H = 1080;
Vector3 O = new Vector3(4000f, 300f, 4000f);
void Cleanup()
{
    foreach (var c in disabledCams) if (c) c.enabled = true;
    foreach (var r in disabledRenderers) if (r) r.enabled = true;
    MeshletShaderRegistry.enabled = registryWas; MeshletSsao.enabled = ssaoWas; QualitySettings.maxQueuedFrames = queuedWas; if (urpSsao != null) urpSsao.SetActive(urpSsaoWas); MeshletHiZ.enabled = hizWas;
    for (int i = temps.Count - 1; i >= 0; --i) if (temps[i] != null) Object.DestroyImmediate(temps[i]);
}
GameObject mlGo, mrRoot;
RenderTexture rt;
Texture2D tex;
try
{
    var lodAsset = AssetDatabase.LoadAssetAtPath<MeshletAsset>(MeshShaderPaths.Meshlets + "/LOD/CherryTree_01_LOD0_Meshlets_LOD.asset");
    var mats = MeshletEditorUtility.FindSourceMaterials(lodAsset, null, out string from);
    Mesh mesh = lodAsset.sourceMesh;
    var asset = Object.Instantiate(lodAsset); asset.hideFlags = HideFlags.DontSave; temps.Add(asset);
    MeshletBuilder.AttachVertexColors(asset, out string colorsReason);

    var groundMat = new Material(Shader.Find("Universal Render Pipeline/Lit")) { hideFlags = HideFlags.DontSave }; temps.Add(groundMat);
    groundMat.SetColor("_BaseColor", new Color(0.42f, 0.45f, 0.36f, 1f));
    var root = new GameObject("HMS_LCC_Root") { hideFlags = HideFlags.DontSave }; temps.Add(root);
    root.transform.position = O;
    var ground = GameObject.CreatePrimitive(PrimitiveType.Plane); ground.hideFlags = HideFlags.DontSave;
    Object.DestroyImmediate(ground.GetComponent<Collider>());
    ground.transform.SetParent(root.transform, false); ground.transform.localScale = Vector3.one * 40f;
    ground.GetComponent<MeshRenderer>().sharedMaterial = groundMat;

    var rng = new System.Random(11);
    float Rand() => (float)rng.NextDouble();
    var trees = new List<Matrix4x4>();
    for (int i = 0; i < 30; i++)
        for (int j = 0; j < 30; j++)
        {
            var p = new Vector3(-90f + 6f * i + (Rand() - 0.5f) * 3f, 0f, -90f + 6f * j + (Rand() - 0.5f) * 3f);
            if (new Vector2(p.x, p.z).magnitude < 5f) continue;
            trees.Add(Matrix4x4.TRS(p, Quaternion.Euler(0f, Rand() * 360f, 0f), Vector3.one * (0.9f + 0.5f * Rand())));
        }

    mlGo = new GameObject("HMS_LCC_Meshlet") { hideFlags = HideFlags.DontSave };
    mlGo.SetActive(false);
    mlGo.transform.SetParent(root.transform, false);
    var ml = mlGo.AddComponent<MeshletRenderer>();
    ml.asset = asset; ml.materials = mats.ToList(); ml.renderInSceneView = false; ml.collectStats = false;
    ml.motionVectors = MeshletMotionVectorMode.Off; ml.debugMode = File.Exists(Path.Combine(Path.GetTempPath(), "hms-lightcount", "instid.txt")) ? MeshletDebugMode.InstanceId : MeshletDebugMode.Lit;
    ml.shadowCasting = ShadowCastingMode.On; ml.receiveShadows = true;
    ml.lodMode = MeshletLodMode.Off;
    ml.instancing = File.Exists(Path.Combine(Path.GetTempPath(), "hms-lightcount", "direct.txt")) ? MeshletInstancingMode.Direct : MeshletInstancingMode.Indirect;
    ml.SyncSubmeshVisibility();
    ml.SetInstances(trees, false);

    mrRoot = new GameObject("HMS_LCC_MeshRenderers") { hideFlags = HideFlags.DontSave };
    mrRoot.SetActive(false);
    mrRoot.transform.SetParent(root.transform, false);
    foreach (var m in trees)
    {
        var t = new GameObject("T") { hideFlags = HideFlags.DontSave };
        t.transform.SetParent(mrRoot.transform, false);
        t.transform.localPosition = m.GetColumn(3);
        t.transform.localRotation = m.rotation;
        t.transform.localScale = m.lossyScale;
        t.AddComponent<MeshFilter>().sharedMesh = mesh;
        t.AddComponent<MeshRenderer>().sharedMaterials = mats;
    }

    // urpLightCountPerf 와 같은 점광원 (시드 7, Gate 밭 31 개 다음)
    var rngL = new System.Random(7);
    float RandL() => (float)rngL.NextDouble();
    for (int i = 0; i < 31 * 4; i++) RandL();
    for (int i = 0; i < 31; i++)
    {
        var lgo = new GameObject("L" + i) { hideFlags = HideFlags.DontSave };
        lgo.transform.SetParent(root.transform, false);
        lgo.transform.localPosition = new Vector3(Mathf.Lerp(-10f, 60f, RandL()), Mathf.Lerp(1f, 6f, RandL()), Mathf.Lerp(-5f, 60f, RandL()));
        var l = lgo.AddComponent<Light>();
        l.type = LightType.Point; l.range = 12f; l.intensity = 3f; l.shadows = LightShadows.None;
        l.color = Color.HSVToRGB(RandL(), 0.5f, 1f);
        if (File.Exists(Path.Combine(Path.GetTempPath(), "hms-lightcount", "nolights.txt"))) l.enabled = false;
    }

    rt = new RenderTexture(W, H, 24, RenderTextureFormat.ARGB32) { hideFlags = HideFlags.DontSave, antiAliasing = 1 };
    rt.Create(); temps.Insert(0, rt);
    tex = new Texture2D(W, H, TextureFormat.RGB24, false) { hideFlags = HideFlags.DontSave }; temps.Add(tex);
    var camGo = new GameObject("HMS_LCC_Cam") { hideFlags = HideFlags.DontSave }; temps.Add(camGo);
    var cam = camGo.AddComponent<Camera>();
    cam.depth = 100; cam.targetTexture = rt; cam.fieldOfView = 60f; cam.nearClipPlane = 0.1f; cam.farClipPlane = 1500f;
    cam.clearFlags = CameraClearFlags.Skybox;
    var acd = camGo.AddComponent<UniversalAdditionalCameraData>();
    acd.renderPostProcessing = false; acd.antialiasing = AntialiasingMode.None; acd.renderShadows = true;
    if (File.Exists(Path.Combine(Path.GetTempPath(), "hms-lightcount", "renderer1.txt"))) acd.SetRenderer(1);
    if (File.Exists(Path.Combine(Path.GetTempPath(), "hms-lightcount", "noshadows.txt"))) acd.renderShadows = false;
    camGo.transform.position = O + new Vector3(0f, 1.7f, -3f);
    camGo.transform.LookAt(O + new Vector3(60f, 3f, 60f));
    foreach (var c in Camera.allCameras) if (c != cam && c.enabled) { c.enabled = false; disabledCams.Add(c); }
    if (isolate)
        foreach (var r in Object.FindObjectsByType<MeshletRenderer>(FindObjectsInactive.Exclude))
            if (r != ml && r.enabled) { r.enabled = false; disabledRenderers.Add(r); }
    log.AppendLine($"isolate {isolate}: disabled {disabledRenderers.Count} other MeshletRenderer(s)");
    log.AppendLine($"trees {trees.Count}, materials from {from}, colors '{colorsReason}'");
}
catch (Exception e)
{
    Cleanup();
    File.WriteAllText(outFile, log + "EXCEPTION " + e + "\nDONE");
    return "setup failed";
}

// ml = 연속 (켠 카메라), mlManual = 카메라를 끄고 cam.Render 3 번, mr = MeshRenderer 연속
var kinds = new[] { "ml", "ml", "ml", "ml", "mlManual" };
int[] waits = { 1, 2, 8, 40, 5 };
Camera camRef = Camera.allCameras.FirstOrDefault(c => c.name == "HMS_LCC_Cam");
int k = 0, frames = 0, last = Time.frameCount;
void Show() { mlGo.SetActive(kinds[k] != "mr"); mrRoot.SetActive(kinds[k] == "mr"); if (camRef) camRef.enabled = kinds[k] != "mlManual"; }
var camLog = new StringBuilder();
int camLogFrames = 0;
System.Action<ScriptableRenderContext, Camera> onBegin = (ctx, c) => { if (camLogFrames < 14) camLog.Append($"[f{Time.frameCount} {c.name} {c.cameraType} {c.pixelWidth}x{c.pixelHeight}] "); };
RenderPipelineManager.beginCameraRendering += onBegin;
Show();
EditorApplication.CallbackFunction tick = null;
tick = () =>
{
    try
    {
        if (Time.frameCount == last) return;
        last = Time.frameCount;
        if (++camLogFrames == 14) { RenderPipelineManager.beginCameraRendering -= onBegin; log.AppendLine("cameras: " + camLog); }
        if (++frames < waits[k]) return;
        if (kinds[k] == "mlManual") { camRef.Render(); camRef.Render(); camRef.Render(); }
        var prev = RenderTexture.active; RenderTexture.active = rt;
        tex.ReadPixels(new Rect(0, 0, W, H), 0, 0); tex.Apply();
        RenderTexture.active = prev;
        File.WriteAllBytes(outDir + $"timed_{tag}_{kinds[k]}_{k}.png", tex.EncodeToPNG());
        frames = 0;
        if (++k < kinds.Length) { Show(); return; }
        EditorApplication.update -= tick;
        Cleanup();
        File.WriteAllText(outFile, log + $"fails {MeshShaderNative.failCount} lastError '{MeshShaderNative.LastError}'\nDONE");
    }
    catch (Exception e)
    {
        EditorApplication.update -= tick;
        Cleanup();
        File.WriteAllText(outFile, log + "EXCEPTION " + e + "\nDONE");
    }
};
EditorApplication.update += tick;
return "started " + outFile;

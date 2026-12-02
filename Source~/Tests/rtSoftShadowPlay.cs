// 레이트레이싱 소프트 섀도 디노이즈 — PLAY 모드 검증 (2026-11-30, run in background). 임시 오브젝트 (4000, 300, 4000).
// 편집 모드 테스트 (rtSoftShadowTest.cs) 는 cam.Render() 를 직접 부른다. 여기서는 켜 둔 카메라가 실제 프레임 루프로 그릴 때:
//   P1 AA 없음, 60 프레임 뒤          : 그림자 텍스처 vs 기준 (픽셀당 16 레이 × 64 프레임)
//   P2 TAA (프레임마다 투영 지터), 60 프레임 뒤 : 같은 비교 — 다시 투영이 지터를 빼고 하므로 번지지 않아야 한다
//   P3 TAA + 큐브가 프레임마다 움직임 40 프레임, 멈추고 24 프레임 뒤 : 새 위치의 기준과 비교
//   전 과정 URP 수신자 (sceneReceivers) 켬 — Main Camera 도 같이 돈다 (카메라 2 대, 카메라마다 누적)
// 출력: %TEMP%/hms-rt/soft_play.txt, 이미지 Captures/2026-11-30_rt-soft-receivers/play/
using UnityEngine;
using UnityEditor;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using HuskyLibs.Rendering.MeshShader;
using System;
using System.IO;
using System.Text;
using System.Linq;
using System.Collections.Generic;
using Object = UnityEngine.Object;

string outFile = Path.Combine(Path.GetTempPath(), "hms-rt", "soft_play.txt");
Directory.CreateDirectory(Path.GetDirectoryName(outFile));
File.Delete(outFile);
if (!EditorApplication.isPlaying)
    return "needs Play mode";
string capDir = "Captures/2026-11-30_rt-soft-receivers/play";
Directory.CreateDirectory(capDir);
var log = new StringBuilder();
var temps = new List<Object>();
const int W = 1280, H = 720;
const float kAngle = 0.53f;
Vector3 O = new Vector3(4000f, 300f, 4000f);
float angleWas = MeshletRayTracing.lightAngularDiameter;
int samplesWas = MeshletRayTracing.samplesPerPixel;
bool denoiseWas = MeshletRayTracing.denoise, receiversWas = MeshletRayTracing.sceneReceivers, asyncWas = ShaderUtil.allowAsyncCompilation;
int errorCount = 0;
Application.LogCallback onLog = (condition, stack, type) => { if (type == LogType.Error || type == LogType.Exception) { errorCount++; if (errorCount <= 5) log.AppendLine("  [console] " + condition); } };
Application.logMessageReceived += onLog;
void Cleanup()
{
    Application.logMessageReceived -= onLog;
    MeshletRayTracing.lightAngularDiameter = angleWas; MeshletRayTracing.samplesPerPixel = samplesWas; MeshletRayTracing.denoise = denoiseWas;
    MeshletRayTracing.sceneReceivers = receiversWas; ShaderUtil.allowAsyncCompilation = asyncWas;
    for (int i = temps.Count - 1; i >= 0; --i) if (temps[i] != null) Object.DestroyImmediate(temps[i]);
}

Camera cam = null; UniversalAdditionalCameraData acd = null; Texture2D tex = null, shadowTex = null; RenderTexture rt = null; GameObject cube = null;
Vector3 cubeHome = Vector3.zero;
float[] reference = null, movedReference = null;
var steps = new List<(int wait, Action act)>();
try
{
    ShaderUtil.allowAsyncCompilation = false;
    rt = new RenderTexture(W, H, 24, RenderTextureFormat.ARGB32) { hideFlags = HideFlags.DontSave };
    rt.Create(); temps.Add(rt);
    var camGo = new GameObject("HMS_RtPlayCam") { hideFlags = HideFlags.DontSave };
    temps.Add(camGo);
    cam = camGo.AddComponent<Camera>();
    cam.enabled = false; cam.targetTexture = rt; cam.fieldOfView = 50f; cam.nearClipPlane = 0.1f; cam.farClipPlane = 500f; cam.depth = 100f;
    cam.clearFlags = CameraClearFlags.SolidColor; cam.backgroundColor = new Color(0.05f, 0.07f, 0.1f);
    acd = camGo.AddComponent<UniversalAdditionalCameraData>();
    acd.renderPostProcessing = true; acd.antialiasing = AntialiasingMode.None; acd.renderShadows = true;
    tex = new Texture2D(W, H, TextureFormat.RGBA32, false);
    shadowTex = new Texture2D(W, H, TextureFormat.R8, false, true);
    temps.Add(tex); temps.Add(shadowTex);
    var sun = Object.FindObjectsByType<Light>().FirstOrDefault(l => l.type == LightType.Directional && l.isActiveAndEnabled);
    Vector3 lightBack = sun ? -sun.transform.forward : Vector3.up;

    var gateAsset = AssetDatabase.LoadAssetAtPath<MeshletAsset>("Assets/_HuskyWork/MeshShader/Meshlets/LOD/Gate_400_01_LOD0_Meshlets_LOD.asset");
    float gateScale = 6f / gateAsset.localBounds.extents.magnitude;
    Vector3 gateCenter = gateAsset.localBounds.center * gateScale;
    var go = new GameObject("HMS_PlayGate") { hideFlags = HideFlags.DontSave };
    temps.Add(go);
    go.SetActive(false);
    go.transform.position = O; go.transform.localScale = Vector3.one * gateScale;
    var gate = go.AddComponent<MeshletRenderer>();
    var model = AssetDatabase.LoadAssetAtPath<GameObject>(AssetDatabase.GetAssetPath(gateAsset.sourceMesh));
    gate.asset = gateAsset; gate.materials = model.GetComponentsInChildren<MeshRenderer>(true).First().sharedMaterials.ToList();
    gate.collectStats = false; gate.debugMode = MeshletDebugMode.Lit; gate.rayTracing = true; gate.SyncSubmeshVisibility();
    go.SetActive(true);
    float groundY = O.y + Mathf.Min(gateCenter.y - gateAsset.localBounds.extents.y * gateScale, 0f);
    var ground = GameObject.CreatePrimitive(PrimitiveType.Plane);
    ground.hideFlags = HideFlags.DontSave; temps.Add(ground);
    Object.DestroyImmediate(ground.GetComponent<Collider>());
    ground.transform.position = new Vector3(O.x, groundY, O.z); ground.transform.localScale = Vector3.one * 8f;
    cube = GameObject.CreatePrimitive(PrimitiveType.Cube);
    cube.hideFlags = HideFlags.DontSave; temps.Add(cube);
    Object.DestroyImmediate(cube.GetComponent<Collider>());
    cubeHome = new Vector3(O.x - 7f, groundY, O.z - 3f) + lightBack * 14f;
    cube.transform.position = cubeHome; cube.transform.localScale = Vector3.one * 2.5f; cube.transform.rotation = Quaternion.Euler(20f, 35f, 10f);
    Vector3 look = O + gateCenter + new Vector3(1.5f, -1.5f, 0f);
    camGo.transform.position = look + new Vector3(4f, 7f, -19f); camGo.transform.LookAt(look);

    MeshletRayTracing.sceneReceivers = true;
    float[] ReadShadow(string png = null)
    {
        RenderTexture s = MeshletRayTracing.GetShadowTexture(cam);
        if (s == null) throw new Exception("그림자 텍스처 없음: " + MeshletRayTracing.status);
        var prev = RenderTexture.active; RenderTexture.active = s;
        shadowTex.ReadPixels(new Rect(0, 0, W, H), 0, 0); shadowTex.Apply(); RenderTexture.active = prev;
        if (png != null) File.WriteAllBytes(capDir + "/" + png, shadowTex.EncodeToPNG());
        var raw = shadowTex.GetRawTextureData<byte>();
        var f = new float[raw.Length];
        for (int i = 0; i < f.Length; i++) f[i] = raw[i] / 255f;
        return f;
    }
    void SavePng(string name)
    {
        var prev = RenderTexture.active; RenderTexture.active = rt;
        tex.ReadPixels(new Rect(0, 0, W, H), 0, 0); tex.Apply(); RenderTexture.active = prev;
        File.WriteAllBytes(capDir + "/" + name, tex.EncodeToPNG());
    }
    // 기준: 카메라를 끄고 (AA 없음) 직접 64 번 그린 평균
    float[] Reference()
    {
        bool was = cam.enabled; var aa = acd.antialiasing;
        cam.enabled = false; acd.antialiasing = AntialiasingMode.None;
        MeshletRayTracing.lightAngularDiameter = kAngle; MeshletRayTracing.samplesPerPixel = 16; MeshletRayTracing.denoise = false;
        cam.Render();
        var sum = new double[W * H];
        for (int n = 0; n < 64; n++)
        {
            cam.Render();
            var f = ReadShadow();
            for (int i = 0; i < sum.Length; i++) sum[i] += f[i];
        }
        MeshletRayTracing.samplesPerPixel = 1; MeshletRayTracing.denoise = true;
        cam.enabled = was; acd.antialiasing = aa;
        return sum.Select(v => (float)(v / 64)).ToArray();
    }
    string Compare(float[] r, float[] x)
    {
        double all = 0, pen = 0, bias = 0; int penCount = 0, outsideBad = 0;
        for (int i = 0; i < x.Length; i++)
        {
            float d = x[i] - r[i];
            all += d * d;
            if (r[i] > 0.02f && r[i] < 0.98f) { pen += d * d; bias += d; penCount++; }
            else if (Mathf.Abs(d) > 0.1f) outsideBad++;
        }
        return $"RMSE 전체 {Math.Sqrt(all / x.Length) * 255:F2}/255, 반그림자 ({100.0 * penCount / x.Length:F1}% px) RMSE {Math.Sqrt(pen / Math.Max(1, penCount)) * 255:F2}/255 · 평균 오차 {bias / Math.Max(1, penCount) * 255:+0.00;-0.00}/255, 반그림자 밖 |오차| > 25/255 인 px {100.0 * outsideBad / x.Length:F3}%";
    }

    steps.Add((2, () =>
    {
        reference = Reference();
        cube.transform.position = cubeHome + new Vector3(1.6f, 0f, 0.7f);
        movedReference = Reference();
        cube.transform.position = cubeHome;
        log.AppendLine($"dll={MeshShaderNative.dllName}, Time.frameCount {Time.frameCount}, 기준 2 장 준비");
        MeshletRayTracing.denoise = false; cam.Render(); MeshletRayTracing.denoise = true; // 누적 초기화
        cam.enabled = true;
    }));
    steps.Add((60, () =>
    {
        log.AppendLine($"P1 AA 없음, 60 프레임 뒤: {Compare(reference, ReadShadow("p1_shadow_no_aa.png"))}");
        log.AppendLine($"   방식: {MeshletRayTracing.modeStatus} | {MeshletRayTracing.sceneReceiverStatus}");
        SavePng("p1_color_no_aa.png");
        MeshletRayTracing.denoise = false; cam.Render(); MeshletRayTracing.denoise = true;
        acd.antialiasing = AntialiasingMode.TemporalAntiAliasing;
    }));
    steps.Add((60, () =>
    {
        log.AppendLine($"P2 TAA (지터), 60 프레임 뒤: {Compare(reference, ReadShadow("p2_shadow_taa.png"))}");
        SavePng("p2_color_taa.png");
    }));
    int moving = 0;
    for (int n = 0; n < 40; n++)
        steps.Add((0, () => { moving++; cube.transform.position = cubeHome + new Vector3(1.6f, 0f, 0.7f) * (moving / 40f); }));
    steps.Add((0, () =>
    {
        log.AppendLine($"P3 TAA + 큐브 이동 40 프레임 (프레임마다 4.4 cm) 직후: {Compare(movedReference, ReadShadow("p3_shadow_moving.png"))}");
        SavePng("p3_color_moving.png");
    }));
    steps.Add((24, () =>
    {
        log.AppendLine($"P3 멈추고 24 프레임 뒤: {Compare(movedReference, ReadShadow("p3_shadow_settled.png"))}");
        SavePng("p3_color_settled.png");
        var main = Camera.main;
        log.AppendLine($"Main Camera 그림자 텍스처: {(main != null && MeshletRayTracing.GetShadowTexture(main) != null ? "있음 (" + MeshletRayTracing.GetShadowTexture(main).width + "×" + MeshletRayTracing.GetShadowTexture(main).height + ")" : "없음")}");
        log.AppendLine($"콘솔 오류 {errorCount}개, 렌더 뒤 키워드: SCREEN={Shader.IsKeywordEnabled("_MAIN_LIGHT_SHADOWS_SCREEN")} MAIN={Shader.IsKeywordEnabled("_MAIN_LIGHT_SHADOWS")} CASCADE={Shader.IsKeywordEnabled("_MAIN_LIGHT_SHADOWS_CASCADE")}");
    }));
}
catch (Exception e)
{
    Cleanup();
    File.WriteAllText(outFile, log + "\nEXCEPTION " + e + "\nDONE");
    return "setup failed";
}

int index = 0, countdown = steps[0].wait, lastFrame = Time.frameCount;
EditorApplication.CallbackFunction tick = null;
void Finish(string extra)
{
    EditorApplication.update -= tick;
    Cleanup();
    log.AppendLine($"scene dirty {UnityEngine.SceneManagement.SceneManager.GetActiveScene().isDirty}");
    File.WriteAllText(outFile, log + extra + "\nDONE");
}
tick = () =>
{
    try
    {
        if (Time.frameCount == lastFrame) return;
        lastFrame = Time.frameCount;
        if (countdown > 0) { countdown--; return; }
        steps[index].act();
        index++;
        if (index < steps.Count) { countdown = steps[index].wait; return; }
        Finish($"fails={MeshShaderNative.failCount} lastError='{MeshShaderNative.LastError}'");
    }
    catch (Exception e) { Finish("EXCEPTION " + e); }
};
EditorApplication.update += tick;
return $"started: {steps.Count} steps";

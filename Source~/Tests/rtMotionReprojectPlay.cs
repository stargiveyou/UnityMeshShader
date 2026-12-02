// 레이트레이싱 그림자 디노이즈 — 모션 벡터로 다시 투영 (MeshletRayTracing.motionVectorReprojection) 검증. PLAY 모드 (run in background).
// 프레임 이력 (URP 의 이전 viewProj / 물체의 이전 변환, 렌더러의 이전 변환) 이 필요해 편집 모드의 Camera.Render 로는 볼 수 없다.
// 임시 오브젝트 (4000, 300, 4000): URP 지면, meshlet Gate (rayTracing, 자기 그림자가 있다), URP "ㄱ" 자 구조물 (기둥 + 지붕 — 자기 그림자).
// 카메라는 낮게 두어 물체 대부분이 단색 배경 앞에 온다 → "물체 위의 픽셀" 마스크 = 배경이 아닌 픽셀 중 물체를 껐을 때 배경인 픽셀.
//   M1 규약 / 분류: 멈춘 장면에서 카메라만 움직일 때 "모션 벡터로 다시 투영한 픽셀" (진단 3) 이 없어야 한다
//                   (URP 카메라 모션 = 우리 카메라 다시 투영, meshlet 픽셀의 쓸 수 없는 값은 걸러짐)
//   M2 움직이는 meshlet Gate (프레임마다 3 cm): 물체 위 반그림자 RMSE (그 프레임 자세의 기준 대비) — 모션 벡터 켬 / 끔 / 멈춘 상태
//   M3 움직이는 URP 구조물 (sceneReceivers): 같은 비교
//   M4 TAA 에서 M2 (모션 벡터 패스가 원래 도는 카메라 — 당겨 그려도 값이 같은지는 mvTest.cs 가 본다)
// 출력: %TEMP%/hms-rt/motion_play.txt, 이미지 Captures/2026-11-30_rt-soft-receivers/motion/
using UnityEngine;
using UnityEditor;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using HuskyLibs.Rendering.MeshShader;
using System;
using System.IO;
using System.Text;
using System.Linq;
using System.Reflection;
using System.Collections.Generic;
using Object = UnityEngine.Object;

string outFile = Path.Combine(Path.GetTempPath(), "hms-rt", "motion_play.txt");
Directory.CreateDirectory(Path.GetDirectoryName(outFile));
File.Delete(outFile);
if (!EditorApplication.isPlaying)
    return "needs Play mode";
string capDir = "Captures/2026-11-30_rt-soft-receivers/motion";
Directory.CreateDirectory(capDir);
var log = new StringBuilder();
var temps = new List<Object>();
const int W = 1280, H = 720;
const float kAngle = 2f;      // 반그림자가 넓어야 물체 위에서 차이가 보인다
Vector3 O = new Vector3(4000f, 300f, 4000f);
float angleWas = MeshletRayTracing.lightAngularDiameter;
int samplesWas = MeshletRayTracing.samplesPerPixel;
bool denoiseWas = MeshletRayTracing.denoise, receiversWas = MeshletRayTracing.sceneReceivers, motionWas = MeshletRayTracing.motionVectorReprojection, asyncWas = ShaderUtil.allowAsyncCompilation;
var debugMotion = typeof(MeshletRayTracing).GetField("s_DebugMotion", BindingFlags.Static | BindingFlags.NonPublic);
int errorCount = 0;
Application.LogCallback onLog = (condition, stack, type) => { if (type == LogType.Error || type == LogType.Exception) { errorCount++; if (errorCount <= 5) log.AppendLine("  [console] " + condition); } };
Application.logMessageReceived += onLog;
void Cleanup()
{
    Application.logMessageReceived -= onLog;
    debugMotion.SetValue(null, 0);
    MeshletRayTracing.lightAngularDiameter = angleWas; MeshletRayTracing.samplesPerPixel = samplesWas; MeshletRayTracing.denoise = denoiseWas;
    MeshletRayTracing.sceneReceivers = receiversWas; MeshletRayTracing.motionVectorReprojection = motionWas; ShaderUtil.allowAsyncCompilation = asyncWas;
    for (int i = temps.Count - 1; i >= 0; --i) if (temps[i] != null) Object.DestroyImmediate(temps[i]);
}

Camera cam = null; UniversalAdditionalCameraData acd = null; Texture2D tex = null, shadowTex = null; RenderTexture rt = null;
MeshletRenderer gate = null; GameObject structure = null; Transform mover = null;
Vector3 gateHome = Vector3.zero, structureHome = Vector3.zero, camHome = Vector3.zero; Quaternion camRot = Quaternion.identity;
int moveSteps = 0; Vector3 moveStep = Vector3.zero; bool orbit = false; int orbitStep = 0;
var steps = new List<(int wait, Action act)>();
try
{
    ShaderUtil.allowAsyncCompilation = false;
    rt = new RenderTexture(W, H, 24, RenderTextureFormat.ARGB32) { hideFlags = HideFlags.DontSave };
    rt.Create(); temps.Add(rt);
    var camGo = new GameObject("HMS_RtMotionCam") { hideFlags = HideFlags.DontSave };
    temps.Add(camGo);
    cam = camGo.AddComponent<Camera>();
    cam.enabled = false; cam.targetTexture = rt; cam.fieldOfView = 50f; cam.nearClipPlane = 0.1f; cam.farClipPlane = 500f; cam.depth = 100f;
    cam.clearFlags = CameraClearFlags.SolidColor; cam.backgroundColor = new Color(0.05f, 0.07f, 0.1f);
    acd = camGo.AddComponent<UniversalAdditionalCameraData>();
    acd.renderPostProcessing = true; acd.antialiasing = AntialiasingMode.None; acd.renderShadows = true;
    tex = new Texture2D(W, H, TextureFormat.RGBA32, false);
    shadowTex = new Texture2D(W, H, TextureFormat.R8, false, true);
    temps.Add(tex); temps.Add(shadowTex);

    var gateAsset = AssetDatabase.LoadAssetAtPath<MeshletAsset>("Assets/_HuskyWork/MeshShader/Meshlets/LOD/Gate_400_01_LOD0_Meshlets_LOD.asset");
    float gateScale = 6f / gateAsset.localBounds.extents.magnitude;
    Vector3 gateCenter = gateAsset.localBounds.center * gateScale;
    float groundY = O.y + Mathf.Min(gateCenter.y - gateAsset.localBounds.extents.y * gateScale, 0f);
    var go = new GameObject("HMS_MotionGate") { hideFlags = HideFlags.DontSave };
    temps.Add(go);
    go.SetActive(false);
    gateHome = O - new Vector3(gateCenter.x, 0f, gateCenter.z) + new Vector3(-5f, 0f, 0f);
    go.transform.position = gateHome; go.transform.localScale = Vector3.one * gateScale;
    gate = go.AddComponent<MeshletRenderer>();
    var model = AssetDatabase.LoadAssetAtPath<GameObject>(AssetDatabase.GetAssetPath(gateAsset.sourceMesh));
    gate.asset = gateAsset; gate.materials = model.GetComponentsInChildren<MeshRenderer>(true).First().sharedMaterials.ToList();
    gate.collectStats = false; gate.debugMode = MeshletDebugMode.Lit; gate.rayTracing = true; gate.SyncSubmeshVisibility();
    go.SetActive(true);

    GameObject Primitive(PrimitiveType type, string name, Transform parent, Vector3 pos, Vector3 scale)
    {
        var p = GameObject.CreatePrimitive(type);
        p.name = name; p.hideFlags = HideFlags.DontSave; temps.Add(p);
        Object.DestroyImmediate(p.GetComponent<Collider>());
        if (parent != null) p.transform.SetParent(parent, false);
        p.transform.localPosition = pos; p.transform.localScale = scale;
        return p;
    }
    Primitive(PrimitiveType.Plane, "HMS_MotionGround", null, new Vector3(O.x, groundY, O.z), Vector3.one * 8f);
    // URP 구조물: 기둥 + 넓은 지붕 (지붕 그림자가 기둥과 바닥판에 떨어진다 — 구조물과 같이 움직이는 그림자)
    structure = new GameObject("HMS_MotionStructure") { hideFlags = HideFlags.DontSave };
    temps.Add(structure);
    structureHome = new Vector3(O.x + 5f, groundY, O.z);
    structure.transform.position = structureHome;
    Primitive(PrimitiveType.Cube, "Pillar", structure.transform, new Vector3(0f, 2.5f, 0f), new Vector3(1.6f, 5f, 1.6f));
    Primitive(PrimitiveType.Cube, "Roof", structure.transform, new Vector3(0.6f, 5.6f, -0.6f), new Vector3(5f, 0.5f, 5f));
    Primitive(PrimitiveType.Cube, "Base", structure.transform, new Vector3(0f, 0.75f, 0f), new Vector3(4.5f, 1.5f, 4.5f));

    // 낮은 카메라: 물체 윗부분이 단색 배경 앞에 온다
    camHome = new Vector3(O.x, groundY + 1.2f, O.z - 22f);
    camGo.transform.position = camHome; camGo.transform.LookAt(new Vector3(O.x, groundY + 3.8f, O.z));
    camRot = camGo.transform.rotation;

    MeshletRayTracing.sceneReceivers = true;
    MeshletRayTracing.lightAngularDiameter = kAngle;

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
    Color32[] ReadColor(string png = null)
    {
        var prev = RenderTexture.active; RenderTexture.active = rt;
        tex.ReadPixels(new Rect(0, 0, W, H), 0, 0); tex.Apply(); RenderTexture.active = prev;
        if (png != null) File.WriteAllBytes(capDir + "/" + png, tex.EncodeToPNG());
        return tex.GetPixels32();
    }
    // 배경색: 화면 위쪽 구석 (늘 배경) 의 색으로 판정 (후처리가 켜져 있어 지정한 색과 조금 다를 수 있다)
    Color32 bg = default;
    bool Bg(Color32 c) => Mathf.Abs(c.r - bg.r) <= 6 && Mathf.Abs(c.g - bg.g) <= 6 && Mathf.Abs(c.b - bg.b) <= 6;
    // 지금 자세의 기준 (카메라를 끄고 직접: 픽셀당 16 레이 × 32) + 물체 마스크 (target 을 껐을 때 배경인, 지금은 배경이 아닌 픽셀)
    (float[] reference, bool[] mask) Reference(GameObject target)
    {
        bool was = cam.enabled; var aa = acd.antialiasing;
        cam.enabled = false; acd.antialiasing = AntialiasingMode.None;
        int samples = MeshletRayTracing.samplesPerPixel;
        MeshletRayTracing.samplesPerPixel = 16; MeshletRayTracing.denoise = false;
        cam.Render();
        var sum = new double[W * H];
        for (int n = 0; n < 32; n++)
        {
            cam.Render();
            var f = ReadShadow();
            for (int i = 0; i < sum.Length; i++) sum[i] += f[i];
        }
        Color32[] with = ReadColor();
        bg = with[(H - 6) * W + 6];
        target.SetActive(false);
        cam.Render();
        Color32[] without = ReadColor();
        target.SetActive(true);
        cam.Render(); // 가속 구조 / 렌더러 상태를 되돌린 렌더
        var mask = new bool[W * H];
        for (int i = 0; i < mask.Length; i++) mask[i] = !Bg(with[i]) && Bg(without[i]);
        MeshletRayTracing.samplesPerPixel = samples; MeshletRayTracing.denoise = true;
        cam.enabled = was; acd.antialiasing = aa;
        return (sum.Select(v => (float)(v / 32)).ToArray(), mask);
    }
    string Compare(float[] r, float[] x, bool[] mask)
    {
        double pen = 0, all = 0; int penCount = 0, n = 0;
        for (int i = 0; i < x.Length; i++)
        {
            if (!mask[i]) continue;
            n++;
            float d = x[i] - r[i];
            all += d * d;
            if (r[i] > 0.02f && r[i] < 0.98f) { pen += d * d; penCount++; }
        }
        return $"물체 px {n}, RMSE {Math.Sqrt(all / Math.Max(1, n)) * 255:F2}/255, 반그림자 ({penCount} px) RMSE {Math.Sqrt(pen / Math.Max(1, penCount)) * 255:F2}/255";
    }
    void ResetHistory() { MeshletRayTracing.denoise = false; cam.enabled = false; cam.Render(); cam.enabled = true; MeshletRayTracing.denoise = true; }
    void Home() { gate.transform.position = gateHome; structure.transform.position = structureHome; cam.transform.SetPositionAndRotation(camHome, camRot); mover = null; orbit = false; moveSteps = 0; orbitStep = 0; }

    // 한 구간: target 을 frames 프레임 동안 움직인 뒤 (또는 멈춘 채) 마지막 프레임의 그림자 텍스처를 그 자세의 기준과 비교
    void Section(string title, Transform target, GameObject maskObject, bool move, bool motionVectors, bool taa, string png)
    {
        steps.Add((2, () =>
        {
            Home();
            MeshletRayTracing.motionVectorReprojection = motionVectors;
            acd.antialiasing = taa ? AntialiasingMode.TemporalAntiAliasing : AntialiasingMode.None;
            ResetHistory();
            mover = move ? target : null;
            moveStep = new Vector3(0.03f, 0f, 0f);
        }));
        steps.Add((48, () =>
        {
            mover = null; // 이 틱부터 멈춤: 방금 그려진 프레임 (마지막 이동 자세) 의 결과를 읽는다
            float[] x = ReadShadow(png != null ? png + "_shadow.png" : null);
            string status = gate.motionVectorStatus; bool used = MeshletRayTracing.UsedMotionVectors(cam); string mode = MeshletRayTracing.modeStatus;
            var (reference, mask) = Reference(maskObject);
            log.AppendLine($"{title}: {Compare(reference, x, mask)}\n   모션 벡터 사용={used} [{mode}] | Gate 모션 벡터: {status}");
        }));
    }

    steps.Add((2, () =>
    {
        log.AppendLine($"dll={MeshShaderNative.dllName}, 각지름 {kAngle}°, Time.frameCount {Time.frameCount}");
        cam.enabled = true;
    }));

    // ---- M1 규약 / 분류: 멈춘 장면 + 움직이는 카메라 → 모션 벡터 경로를 타는 픽셀이 없어야 한다 ----
    steps.Add((20, () => { debugMotion.SetValue(null, 3); orbit = true; }));
    steps.Add((12, () =>
    {
        float[] moving = ReadShadow("m1_debug_moving_mask_camera_orbit.png");
        int n = moving.Count(v => v > 0.5f);
        log.AppendLine($"M1 멈춘 장면 + 카메라 이동 (프레임마다 0.3° + 4 cm): 모션 벡터로 다시 투영한 픽셀 {n} / {W * H} ({100.0 * n / (W * H):F3}%) — 0 에 가까워야 함, 모션 벡터 사용={MeshletRayTracing.UsedMotionVectors(cam)}");
        debugMotion.SetValue(null, 2);
    }));
    steps.Add((6, () =>
    {
        float[] d = ReadShadow("m1_debug_distance_camera_orbit.png");
        log.AppendLine($"M1 모션 벡터 위치와 카메라 다시 투영 위치의 거리 (전체 픽셀): 평균 {d.Average() * 4:F3} px, > 0.25 px 인 픽셀 {100.0 * d.Count(v => v * 4 > 0.25f) / d.Length:F2}% (meshlet 픽셀은 URP 가 배경 깊이로 쓴 값이라 다르다 — 걸러져야 하는 값)");
        orbit = false; debugMotion.SetValue(null, 3);
        cam.transform.SetPositionAndRotation(camHome, camRot);
        mover = gate.transform; moveStep = new Vector3(0.03f, 0f, 0f);
    }));
    steps.Add((12, () =>
    {
        float[] moving = ReadShadow("m1_debug_moving_mask_gate_moving.png");
        int n = moving.Count(v => v > 0.5f);
        log.AppendLine($"M1 Gate 이동 (카메라 멈춤): 모션 벡터로 다시 투영한 픽셀 {n} ({100.0 * n / (W * H):F2}%) — Gate 픽셀 수만큼 나와야 함 | Gate 모션 벡터: {gate.motionVectorStatus}");
        mover = structure.transform; gate.transform.position = gateHome;
    }));
    steps.Add((12, () =>
    {
        float[] moving = ReadShadow("m1_debug_moving_mask_structure_moving.png");
        int n = moving.Count(v => v > 0.5f);
        log.AppendLine($"M1 URP 구조물 이동: 모션 벡터로 다시 투영한 픽셀 {n} ({100.0 * n / (W * H):F2}%) — 구조물 픽셀 수만큼 나와야 함");
        debugMotion.SetValue(null, 0);
    }));

    // ---- M2 / M3 / M4 ----
    Section("M2 meshlet Gate 멈춤 (기준선)", gate.transform, gate.gameObject, false, true, false, null);
    Section("M2 meshlet Gate 이동, 모션 벡터 켬", gate.transform, gate.gameObject, true, true, false, "m2_gate_moving_mv_on");
    Section("M2 meshlet Gate 이동, 모션 벡터 끔", gate.transform, gate.gameObject, true, false, false, "m2_gate_moving_mv_off");
    Section("M3 URP 구조물 멈춤 (기준선)", structure.transform, structure, false, true, false, null);
    Section("M3 URP 구조물 이동, 모션 벡터 켬", structure.transform, structure, true, true, false, "m3_structure_moving_mv_on");
    Section("M3 URP 구조물 이동, 모션 벡터 끔", structure.transform, structure, true, false, false, "m3_structure_moving_mv_off");
    Section("M4 TAA, meshlet Gate 이동, 모션 벡터 켬", gate.transform, gate.gameObject, true, true, true, null);
    Section("M4 TAA, meshlet Gate 이동, 모션 벡터 끔", gate.transform, gate.gameObject, true, false, true, null);
    steps.Add((2, () => log.AppendLine($"콘솔 오류 {errorCount}개")));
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
        // 단계 먼저 (방금 그려진 프레임 = 지난 틱에서 움직인 자세의 결과를 읽는다), 그다음 이번 프레임에 그릴 자세로 한 칸
        if (countdown > 0)
            countdown--;
        else
        {
            steps[index].act();
            index++;
            if (index >= steps.Count)
            {
                Finish($"fails={MeshShaderNative.failCount} lastError='{MeshShaderNative.LastError}'");
                return;
            }
            countdown = steps[index].wait;
        }
        if (mover != null) { moveSteps++; mover.position += moveStep; }
        if (orbit) { orbitStep++; cam.transform.SetPositionAndRotation(camHome + new Vector3(0.04f * orbitStep, 0f, 0f), Quaternion.Euler(0f, 0.3f * orbitStep, 0f) * camRot); }
    }
    catch (Exception e) { Finish("EXCEPTION " + e); }
};
EditorApplication.update += tick;
return $"started: {steps.Count} steps";

// 레이트레이싱 소프트 섀도 + 디노이즈 검증 (unity script eval, EDIT mode, 2026-11-30).
// 임시 오브젝트 (DontSave) 를 (4000, 300, 4000) 에 두고 임시 카메라 → RT 로 그린다. 씬은 건드리지 않는다.
// 그림자 텍스처 (MeshletRayTracing.GetShadowTexture, R8) 를 직접 읽어 기준 (픽셀당 16 레이 × 64 프레임 평균 = 1,024 레이) 과 비교한다.
//   S1 정지 화면: 하드 / 소프트 노이즈 / 공간 필터만 / 시간 누적 + 공간 필터 (1, 2, 4, 8, 16, 32 프레임) / 4 레이 — 기준 대비 RMSE
//   S2 카메라 이동: 수렴 뒤 카메라를 프레임마다 돌린 마지막 프레임 — 새 위치의 기준 대비 (다시 투영이 맞으면 수렴 상태에 가깝다)
//   S3 가리개 이동: 큐브를 프레임마다 옮긴 마지막 프레임 — 잔상 (기준 대비 오차, 큐브가 지나간 자리)
//   S4 각지름 0.53 / 2 / 5 도 이미지
// 결과: %TEMP%/hms-rt/soft_test.txt, 이미지 Captures/2026-11-30_rt-soft-receivers/soft/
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
string outFile = System.IO.Path.Combine(outDir, "soft_test.txt");
string capDir = "Captures/2026-11-30_rt-soft-receivers/soft";
System.IO.Directory.CreateDirectory(capDir);
void Log(string s) { sb.AppendLine(s); System.IO.File.WriteAllText(outFile, sb.ToString()); }
var temps = new List<Object>();
const int W = 1280, H = 720;
Vector3 O = new Vector3(4000f, 300f, 4000f);
float angleWas = MeshletRayTracing.lightAngularDiameter;
int editSamplesWas = MeshletRayTracing.editModeSamples;
MeshletRayTracing.editModeSamples = 1; // 플레이 모드와 같은 레이 수로 잰다 (편집 모드 최솟값 끔)
int samplesWas = MeshletRayTracing.samplesPerPixel, historyWas = MeshletRayTracing.maxHistoryFrames, iterationsWas = MeshletRayTracing.filterIterations;
bool denoiseWas = MeshletRayTracing.denoise, temporalWas = MeshletRayTracing.temporalAccumulation, receiversWas = MeshletRayTracing.sceneReceivers;

List<Material> FindMaterials(Mesh mesh)
{
    var list = new List<Material>();
    var model = mesh ? AssetDatabase.LoadAssetAtPath<GameObject>(AssetDatabase.GetAssetPath(mesh)) : null;
    if (model == null) return list;
    foreach (var mf in model.GetComponentsInChildren<MeshFilter>(true))
        if (mf.sharedMesh == mesh) { var rr = mf.GetComponent<MeshRenderer>(); if (rr) list.AddRange(rr.sharedMaterials); break; }
    return list;
}

try
{
    var rt = new RenderTexture(W, H, 24, RenderTextureFormat.ARGB32) { hideFlags = HideFlags.DontSave };
    rt.Create(); temps.Add(rt);
    var camGo = new GameObject("HMS_RtSoftCam") { hideFlags = HideFlags.DontSave };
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
    Log($"main light: {(sun ? sun.name + " dir " + sun.transform.forward + " shadows " + sun.shadows + " strength " + sun.shadowStrength : "none")}, dll={MeshShaderNative.dllName}");
    Vector3 lightBack = sun ? -sun.transform.forward : Vector3.up;

    void SavePng(string name)
    {
        var prev = RenderTexture.active; RenderTexture.active = rt;
        tex.ReadPixels(new Rect(0, 0, W, H), 0, 0); tex.Apply(); RenderTexture.active = prev;
        System.IO.File.WriteAllBytes(capDir + "/" + name, tex.EncodeToPNG());
    }
    // 그림자 텍스처 (0..1). png 를 주면 저장
    float[] ReadShadow(string png = null)
    {
        RenderTexture s = MeshletRayTracing.GetShadowTexture(cam);
        if (s == null) throw new System.Exception("그림자 텍스처 없음: " + MeshletRayTracing.status);
        var prev = RenderTexture.active; RenderTexture.active = s;
        shadowTex.ReadPixels(new Rect(0, 0, W, H), 0, 0); shadowTex.Apply(); RenderTexture.active = prev;
        if (png != null) System.IO.File.WriteAllBytes(capDir + "/" + png, shadowTex.EncodeToPNG());
        var raw = shadowTex.GetRawTextureData<byte>();
        var f = new float[raw.Length];
        for (int i = 0; i < f.Length; i++) f[i] = raw[i] / 255f;
        return f;
    }
    void SaveShadow(float[] values, string png)
    {
        shadowTex.SetPixelData(values.Select(v => (byte)Mathf.RoundToInt(Mathf.Clamp01(v) * 255f)).ToArray(), 0); shadowTex.Apply();
        System.IO.File.WriteAllBytes(capDir + "/" + png, shadowTex.EncodeToPNG());
    }
    void Settings(float angle, int samples, bool denoise, bool temporal, int history = 16, int iterations = 3)
    {
        MeshletRayTracing.lightAngularDiameter = angle; MeshletRayTracing.samplesPerPixel = samples; MeshletRayTracing.denoise = denoise;
        MeshletRayTracing.temporalAccumulation = temporal; MeshletRayTracing.maxHistoryFrames = history; MeshletRayTracing.filterIterations = iterations;
    }
    // 누적을 지운다: 디노이즈를 끈 채 한 번 그리면 그 카메라의 누적이 무효가 된다
    void ResetHistory(float angle)
    {
        Settings(angle, 1, false, false);
        cam.Render();
    }
    // 기준: 픽셀당 16 레이 × frames 프레임 평균 (디노이즈 없음)
    float[] Reference(float angle, int frames = 64)
    {
        Settings(angle, 16, false, false);
        cam.Render();
        var sum = new double[W * H];
        for (int n = 0; n < frames; n++)
        {
            cam.Render();
            var f = ReadShadow();
            for (int i = 0; i < sum.Length; i++) sum[i] += f[i];
        }
        var r = new float[W * H];
        for (int i = 0; i < r.Length; i++) r[i] = (float)(sum[i] / frames);
        return r;
    }
    // 기준 대비: 전체 RMSE, 반그림자 (기준 0.02..0.98) RMSE / 평균 부호 오차, 반그림자 밖 최대 오차
    string Compare(float[] reference, float[] x)
    {
        double all = 0, pen = 0, bias = 0; int penCount = 0; float outsideMax = 0f; int outsideBad = 0;
        for (int i = 0; i < x.Length; i++)
        {
            float d = x[i] - reference[i];
            all += d * d;
            if (reference[i] > 0.02f && reference[i] < 0.98f) { pen += d * d; bias += d; penCount++; }
            else { outsideMax = Mathf.Max(outsideMax, Mathf.Abs(d)); if (Mathf.Abs(d) > 0.1f) outsideBad++; }
        }
        return $"RMSE 전체 {System.Math.Sqrt(all / x.Length) * 255:F2}/255, 반그림자 ({100.0 * penCount / x.Length:F1}% px) RMSE {System.Math.Sqrt(pen / System.Math.Max(1, penCount)) * 255:F2}/255 · 평균 오차 {bias / System.Math.Max(1, penCount) * 255:+0.00;-0.00}/255, " +
               $"반그림자 밖 |오차| > 25/255 인 px {100.0 * outsideBad / x.Length:F3}% (최대 {outsideMax * 255:F0})";
    }
    MeshletRenderer Make(string name, string assetName, Vector3 pos, float scale, List<Material> mats = null)
    {
        var a = AssetDatabase.LoadAssetAtPath<MeshletAsset>($"Assets/_HuskyWork/MeshShader/Meshlets/LOD/{assetName}_LOD.asset");
        var go = new GameObject(name) { hideFlags = HideFlags.DontSave };
        temps.Add(go);
        go.SetActive(false);
        go.transform.position = pos; go.transform.localScale = Vector3.one * scale;
        var r = go.AddComponent<MeshletRenderer>();
        r.asset = a; r.materials = mats ?? FindMaterials(a.sourceMesh); r.renderInSceneView = false; r.collectStats = false;
        r.motionVectors = MeshletMotionVectorMode.Off; r.debugMode = MeshletDebugMode.Lit; r.rayTracing = true; r.SyncSubmeshVisibility();
        return r;
    }

    // 장면: Gate (meshlet, 레이트레이싱 수신) + URP 바닥 평면 + 높이 뜬 큐브 (먼 가리개 → 넓은 반그림자) + CherryTree (알파 테스트)
    var gateAsset = AssetDatabase.LoadAssetAtPath<MeshletAsset>("Assets/_HuskyWork/MeshShader/Meshlets/LOD/Gate_400_01_LOD0_Meshlets_LOD.asset");
    float gateScale = 6f / gateAsset.localBounds.extents.magnitude;
    Vector3 gateCenter = gateAsset.localBounds.center * gateScale;
    var gate = Make("HMS_SoftGate", "Gate_400_01_LOD0_Meshlets", O, gateScale);
    gate.gameObject.SetActive(true);
    var sceneTree = Object.FindObjectsByType<MeshletRenderer>(FindObjectsInactive.Include).FirstOrDefault(r => r.asset != null && r.asset.name.Contains("CherryTree") && r.materials.Count > 3 && (r.hideFlags & HideFlags.DontSave) == 0);
    var tree = Make("HMS_SoftTree", "CherryTree_01_LOD0_Meshlets", O + new Vector3(9f, 0f, 2f), 1f, sceneTree ? sceneTree.materials.ToList() : null);
    tree.gameObject.SetActive(true);
    float groundY = O.y + Mathf.Min(gateCenter.y - gateAsset.localBounds.extents.y * gateScale, 0f);
    var ground = GameObject.CreatePrimitive(PrimitiveType.Plane);
    ground.name = "HMS_SoftGround"; ground.hideFlags = HideFlags.DontSave; temps.Add(ground);
    Object.DestroyImmediate(ground.GetComponent<Collider>());
    ground.transform.position = new Vector3(O.x, groundY, O.z); ground.transform.localScale = Vector3.one * 8f;
    var cube = GameObject.CreatePrimitive(PrimitiveType.Cube);
    cube.name = "HMS_SoftCube"; cube.hideFlags = HideFlags.DontSave; temps.Add(cube);
    Object.DestroyImmediate(cube.GetComponent<Collider>());
    Vector3 cubeHome = new Vector3(O.x - 7f, groundY, O.z - 3f) + lightBack * 14f;
    cube.transform.position = cubeHome; cube.transform.localScale = Vector3.one * 2.5f; cube.transform.rotation = Quaternion.Euler(20f, 35f, 10f);
    Vector3 look = O + gateCenter + new Vector3(1.5f, -1.5f, 0f);
    camGo.transform.position = look + new Vector3(4f, 7f, -19f); camGo.transform.LookAt(look);
    Log($"나무 머티리얼: {(sceneTree ? "씬 나무 (VegetationSSS)" : "FBX 기본")}, 바닥 y {groundY:F2}");

    // ---- S1 정지 화면 ----
    {
        const float angle = 0.53f;
        MeshletRayTracing.sceneReceivers = true; // 바닥 (URP) 도 받는 이미지로 저장
        Settings(0f, 1, false, false);
        cam.Render(); cam.Render();
        var hard = ReadShadow("s1_shadow_hard.png"); SavePng("s1_color_hard.png");
        Log($"S1 방식 (하드): {MeshletRayTracing.modeStatus} | URP 수신자: {MeshletRayTracing.sceneReceiverStatus}");
        var reference = Reference(angle);
        SaveShadow(reference, "s1_shadow_reference_1024rays.png");
        Log($"S1 하드 섀도 vs 소프트 기준 ({angle}°): {Compare(reference, hard)}");

        ResetHistory(angle);
        cam.Render();
        Log($"S1 소프트 1 레이, 디노이즈 없음: {Compare(reference, ReadShadow("s1_shadow_soft_noisy.png"))}"); SavePng("s1_color_soft_noisy.png");
        Settings(angle, 4, false, false); cam.Render();
        Log($"S1 소프트 4 레이, 디노이즈 없음: {Compare(reference, ReadShadow())}");
        Settings(angle, 16, false, false); cam.Render();
        Log($"S1 소프트 16 레이, 디노이즈 없음: {Compare(reference, ReadShadow())}");

        ResetHistory(angle);
        Settings(angle, 1, true, false); cam.Render(); cam.Render();
        Log($"S1 소프트 1 레이, 공간 필터만 (시간 누적 끔): {Compare(reference, ReadShadow("s1_shadow_soft_spatial.png"))}   [{MeshletRayTracing.modeStatus}]"); SavePng("s1_color_soft_spatial.png");

        ResetHistory(angle);
        Settings(angle, 1, true, true);
        int rendered = 0;
        foreach (int n in new[] { 1, 2, 4, 8, 16, 32, 64 })
        {
            for (; rendered < n; rendered++) cam.Render();
            bool save = n == 1 || n == 16;
            Log($"S1 소프트 1 레이, 시간 누적 + 필터, {n} 프레임째: {Compare(reference, ReadShadow(save ? $"s1_shadow_soft_denoised_{n}.png" : null))}");
            if (save) SavePng($"s1_color_soft_denoised_{n}.png");
        }
        Log($"   방식: {MeshletRayTracing.modeStatus}");
        ResetHistory(angle);
        Settings(angle, 1, true, true, 16, 0);
        for (int n = 0; n < 16; n++) cam.Render();
        Log($"S1 소프트 1 레이, 시간 누적만 (필터 0), 16 프레임째: {Compare(reference, ReadShadow("s1_shadow_soft_temporal_only_16.png"))}");
        ResetHistory(angle);
        Settings(angle, 4, true, true);
        for (int n = 0; n < 16; n++) cam.Render();
        Log($"S1 소프트 4 레이, 시간 누적 + 필터, 16 프레임째: {Compare(reference, ReadShadow())}");

        // ---- S2 카메라 이동 ----
        Vector3 camHome = camGo.transform.position; Quaternion rotHome = camGo.transform.rotation;
        void MoveCamera(int step) { camGo.transform.position = camHome + new Vector3(0.05f * step, 0.01f * step, 0.03f * step); camGo.transform.rotation = Quaternion.Euler(0f, 0.35f * step, 0f) * rotHome; }
        const int kSteps = 12;
        MoveCamera(kSteps);
        var movedReference = Reference(angle);
        SaveShadow(movedReference, "s2_shadow_reference.png");
        // 한 번에 크게 움직인 직후 한 프레임 (누적 64 — 결과는 거의 다시 투영한 지난 값): 다시 투영이 맞는지
        MoveCamera(0);
        ResetHistory(angle);
        Settings(angle, 1, true, true, 64);
        for (int n = 0; n < 48; n++) cam.Render();
        MoveCamera(kSteps); cam.Render();
        Log($"S2 수렴 (48 프레임) 뒤 한 번에 이동 (4.2° + 72 cm) 한 직후 프레임, 누적 64: {Compare(movedReference, ReadShadow("s2_shadow_camera_jump.png"))}");
        MoveCamera(0);
        ResetHistory(angle);
        Settings(angle, 1, true, true);
        for (int n = 0; n < 32; n++) cam.Render();
        for (int n = 1; n <= kSteps; n++) { MoveCamera(n); cam.Render(); }
        Log($"S2 카메라 이동 {kSteps} 프레임 (프레임마다 0.35° + 6 cm) 의 마지막 프레임, 시간 누적 + 필터: {Compare(movedReference, ReadShadow("s2_shadow_camera_moving.png"))}"); SavePng("s2_color_camera_moving.png");
        ResetHistory(angle);
        Settings(angle, 1, true, false); cam.Render();
        Log($"S2 같은 위치, 공간 필터만: {Compare(movedReference, ReadShadow())}");
        ResetHistory(angle);
        Settings(angle, 1, true, true);
        for (int n = 0; n < 32; n++) cam.Render();
        Log($"S2 같은 위치에서 32 프레임 수렴: {Compare(movedReference, ReadShadow())}");
        MoveCamera(0);

        // ---- S3 가리개 이동 ----
        void MoveCube(int step) { cube.transform.position = cubeHome + new Vector3(0.12f * step, 0f, 0.05f * step); }
        MoveCube(kSteps);
        var cubeReference = Reference(angle);
        MoveCube(0);
        ResetHistory(angle);
        Settings(angle, 1, true, true);
        for (int n = 0; n < 32; n++) cam.Render();
        var before = ReadShadow();
        for (int n = 1; n <= kSteps; n++) { MoveCube(n); cam.Render(); }
        var afterMove = ReadShadow("s3_shadow_caster_moving.png"); SavePng("s3_color_caster_moving.png");
        Log($"S3 큐브 이동 {kSteps} 프레임 (프레임마다 13 cm) 의 마지막 프레임, 시간 누적 + 필터: {Compare(cubeReference, afterMove)}");
        Log($"   (이동 전 수렴 상태를 그대로 뒀다면: {Compare(cubeReference, before)})");
        for (int n = 0; n < 8; n++) cam.Render();
        Log($"S3 멈춘 뒤 8 프레임: {Compare(cubeReference, ReadShadow())}");
        MoveCube(0);

        // ---- S4 각지름 ----
        foreach (float a in new[] { 2f, 5f })
        {
            ResetHistory(a);
            Settings(a, 1, true, true);
            for (int n = 0; n < 32; n++) cam.Render();
            var x = ReadShadow($"s4_shadow_angle_{a:0}.png"); SavePng($"s4_color_angle_{a:0}.png");
            var r = Reference(a, 32);
            Log($"S4 각지름 {a}°, 1 레이 시간 누적 + 필터 32 프레임째: {Compare(r, x)}");
        }
    }
}
catch (System.Exception e) { Log("EXCEPTION: " + e); }
finally
{
    MeshletRayTracing.editModeSamples = editSamplesWas;
    MeshletRayTracing.lightAngularDiameter = angleWas; MeshletRayTracing.samplesPerPixel = samplesWas; MeshletRayTracing.denoise = denoiseWas;
    MeshletRayTracing.temporalAccumulation = temporalWas; MeshletRayTracing.maxHistoryFrames = historyWas; MeshletRayTracing.filterIterations = iterationsWas;
    MeshletRayTracing.sceneReceivers = receiversWas;
    for (int i = temps.Count - 1; i >= 0; --i) if (temps[i] != null) Object.DestroyImmediate(temps[i]);
}
Log($"fails={MeshShaderNative.failCount} lastError='{MeshShaderNative.LastError}'");
Log("DONE");
return sb.ToString();

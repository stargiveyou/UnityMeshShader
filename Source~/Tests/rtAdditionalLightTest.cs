// 레이트레이싱 추가 라이트 (점 / 스폿) 그림자 검증 (unity script eval, EDIT mode, 2026-11-30). MeshletRayTracing.additionalLights.
// 임시 오브젝트 (DontSave) 를 (4000, 300, 4000) 에 두고 임시 카메라 → RT 로 그린다. 씬은 건드리지 않는다.
// 장면: meshlet Gate (수신자, 자기 그림자) + 라이트와 Gate 사이의 URP 큐브 (가리개) + 스폿 / 점 라이트. 배경은 단색.
// "추가 라이트 그림자가 든 픽셀" = 그 라이트들의 그림자를 끈 이미지보다 10 % 넘게 어두운 Gate 픽셀. 섀도맵 경로와 레이트레이싱 경로에서
// 그 픽셀 집합이 얼마나 겹치는지 본다 (라이트 인덱스 → 슬롯 대응이 틀리면 다른 라이트의 그림자가 들어가 크게 어긋난다).
//   A1 스폿 1 개          A2 점 1 개          A3 스폿 + 점 (슬롯 2 개)
//   A4 라이트 5 개 (슬롯 4 개 + 섀도맵 1 개 — 다섯 번째 라이트의 그림자도 남아 있어야 한다)
//   A5 additionalLights 끔 = 섀도맵 경로와 픽셀 동일
// 결과: %TEMP%/hms-rt/additional_test.txt, 이미지 Captures/2026-11-30_rt-soft-receivers/additional/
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
string outFile = System.IO.Path.Combine(outDir, "additional_test.txt");
string capDir = "Captures/2026-11-30_rt-soft-receivers/additional";
System.IO.Directory.CreateDirectory(capDir);
void Log(string s) { sb.AppendLine(s); System.IO.File.WriteAllText(outFile, sb.ToString()); }
var temps = new List<Object>();
const int W = 1280, H = 720;
Vector3 O = new Vector3(4000f, 300f, 4000f);
float angleWas = MeshletRayTracing.lightAngularDiameter;
int editSamplesWas = MeshletRayTracing.editModeSamples, maxWas = MeshletRayTracing.maxAdditionalLights;
bool additionalWas = MeshletRayTracing.additionalLights, receiversWas = MeshletRayTracing.sceneReceivers, asyncWas = ShaderUtil.allowAsyncCompilation;

try
{
    ShaderUtil.allowAsyncCompilation = false;
    MeshletRayTracing.lightAngularDiameter = 0f;   // 메인 라이트는 하드 (결정적) — 추가 라이트만 본다
    MeshletRayTracing.sceneReceivers = false;
    MeshletRayTracing.maxAdditionalLights = 4;
    var urp = (UniversalRenderPipelineAsset)GraphicsSettings.currentRenderPipeline;
    Log($"dll={MeshShaderNative.dllName}, URP 추가 라이트: {urp.additionalLightsRenderingMode}, 그림자 지원 {urp.supportsAdditionalLightShadows}, 아틀라스 {urp.additionalLightsShadowmapResolution}, 라이트 상한 {urp.maxAdditionalLightsCount}");
    var rt = new RenderTexture(W, H, 24, RenderTextureFormat.ARGB32) { hideFlags = HideFlags.DontSave };
    rt.Create(); temps.Add(rt);
    var camGo = new GameObject("HMS_RtAddCam") { hideFlags = HideFlags.DontSave };
    temps.Add(camGo);
    var cam = camGo.AddComponent<Camera>();
    cam.enabled = false; cam.targetTexture = rt; cam.fieldOfView = 50f; cam.nearClipPlane = 0.1f; cam.farClipPlane = 500f;
    cam.clearFlags = CameraClearFlags.SolidColor; cam.backgroundColor = new Color(0.05f, 0.07f, 0.1f);
    var acd = camGo.AddComponent<UniversalAdditionalCameraData>();
    acd.renderPostProcessing = false; acd.antialiasing = AntialiasingMode.None; acd.renderShadows = true;
    var tex = new Texture2D(W, H, TextureFormat.RGBA32, false);
    var slotTex = new Texture2D(W, H, TextureFormat.RGBA32, false, true);
    temps.Add(tex); temps.Add(slotTex);

    var gateAsset = AssetDatabase.LoadAssetAtPath<MeshletAsset>("Assets/_HuskyWork/MeshShader/Meshlets/LOD/Gate_400_01_LOD0_Meshlets_LOD.asset");
    float gateScale = 6f / gateAsset.localBounds.extents.magnitude;
    Vector3 gateCenter = gateAsset.localBounds.center * gateScale;
    var go = new GameObject("HMS_AddGate") { hideFlags = HideFlags.DontSave };
    temps.Add(go);
    go.SetActive(false);
    go.transform.position = O - gateCenter; go.transform.localScale = Vector3.one * gateScale; // 바운드 중심이 O
    var gate = go.AddComponent<MeshletRenderer>();
    var model = AssetDatabase.LoadAssetAtPath<GameObject>(AssetDatabase.GetAssetPath(gateAsset.sourceMesh));
    gate.asset = gateAsset; gate.materials = model.GetComponentsInChildren<MeshRenderer>(true).First().sharedMaterials.ToList();
    gate.renderInSceneView = false; gate.collectStats = false; gate.motionVectors = MeshletMotionVectorMode.Off; gate.debugMode = MeshletDebugMode.Lit; gate.SyncSubmeshVisibility();
    go.SetActive(true);
    camGo.transform.position = O + new Vector3(2f, 1.5f, -15f); camGo.transform.LookAt(O);

    var lights = new List<Light>();
    Light MakeLight(string name, LightType type, Vector3 offset, Color color, float intensity)
    {
        var lg = new GameObject(name) { hideFlags = HideFlags.DontSave };
        temps.Add(lg);
        lg.transform.position = O + offset; lg.transform.LookAt(O);
        var l = lg.AddComponent<Light>();
        l.type = type; l.range = 40f; l.spotAngle = 55f; l.innerSpotAngle = 40f; l.color = color; l.intensity = intensity;
        l.shadows = LightShadows.Hard; l.shadowStrength = 1f; l.shadowNearPlane = 0.2f; l.shadowBias = 0.02f; l.shadowNormalBias = 0.1f;
        lg.SetActive(false);
        lights.Add(l);
        return l;
    }
    // 라이트와 Gate 사이의 가리개 큐브 (라이트에서 Gate 쪽으로 40 % 지점)
    GameObject MakeBlocker(Light l, float size)
    {
        var c = GameObject.CreatePrimitive(PrimitiveType.Cube);
        c.name = l.name + " Blocker"; c.hideFlags = HideFlags.DontSave; temps.Add(c);
        Object.DestroyImmediate(c.GetComponent<Collider>());
        c.transform.position = Vector3.Lerp(l.transform.position, O, 0.4f); c.transform.localScale = Vector3.one * size;
        c.transform.rotation = Quaternion.Euler(15f, 30f, 10f);
        c.SetActive(false);
        return c;
    }
    var spot = MakeLight("HMS_AddSpot", LightType.Spot, new Vector3(-9f, 5f, -11f), new Color(1f, 0.85f, 0.6f), 600f);
    var point = MakeLight("HMS_AddPoint", LightType.Point, new Vector3(7f, 3f, -7f), new Color(0.6f, 0.8f, 1f), 250f);
    var spot2 = MakeLight("HMS_AddSpot2", LightType.Spot, new Vector3(10f, 8f, -9f), new Color(1f, 0.5f, 0.5f), 500f);
    var spot3 = MakeLight("HMS_AddSpot3", LightType.Spot, new Vector3(0f, 9f, -12f), new Color(0.5f, 1f, 0.5f), 500f);
    var spot4 = MakeLight("HMS_AddSpot4", LightType.Spot, new Vector3(-12f, 2f, -4f), new Color(0.9f, 0.6f, 1f), 500f);
    var blockers = lights.ToDictionary(l => l, l => MakeBlocker(l, 1.6f));

    Color32[] Grab(string png)
    {
        cam.Render(); cam.Render();
        var prev = RenderTexture.active; RenderTexture.active = rt;
        tex.ReadPixels(new Rect(0, 0, W, H), 0, 0); tex.Apply(); RenderTexture.active = prev;
        if (png != null) System.IO.File.WriteAllBytes(capDir + "/" + png, tex.EncodeToPNG());
        return tex.GetPixels32();
    }
    float Lum(Color32 c) => (0.299f * c.r + 0.587f * c.g + 0.114f * c.b) / 255f;
    bool Bg(Color32 c) => Mathf.Abs(c.r - 13) <= 3 && Mathf.Abs(c.g - 18) <= 3 && Mathf.Abs(c.b - 26) <= 3;
    void SetShadows(IEnumerable<Light> ls, bool on) { foreach (var l in ls) l.shadows = on ? LightShadows.Hard : LightShadows.None; }
    // 추가 라이트 그림자가 든 픽셀 (그림자를 끈 이미지보다 10 % 넘게 어두움) — 섀도맵 경로 vs 레이트레이싱 경로
    string Agreement(Color32[] mapOn, Color32[] mapOff, Color32[] rtOn, Color32[] rtOff)
    {
        int n = 0, both = 0, mapOnly = 0, rtOnly = 0;
        for (int i = 0; i < mapOn.Length; i++)
        {
            if (Bg(mapOff[i]) || Bg(rtOff[i])) continue;
            n++;
            bool a = Lum(mapOn[i]) < Lum(mapOff[i]) * 0.9f - 0.004f, b = Lum(rtOn[i]) < Lum(rtOff[i]) * 0.9f - 0.004f;
            if (a && b) both++; else if (a) mapOnly++; else if (b) rtOnly++;
        }
        return $"물체 px {n}: 둘 다 그림자 {100.0 * both / n:F2}%, 섀도맵만 {100.0 * mapOnly / n:F2}%, 레이트레이싱만 {100.0 * rtOnly / n:F2}%";
    }
    string SlotStats()
    {
        RenderTexture s = MeshletRayTracing.GetAdditionalShadowTexture(cam);
        if (s == null || MeshletRayTracing.additionalLightCount == 0) return "슬롯 텍스처 없음";
        var prev = RenderTexture.active; RenderTexture.active = s;
        slotTex.ReadPixels(new Rect(0, 0, W, H), 0, 0); slotTex.Apply(); RenderTexture.active = prev;
        var px = slotTex.GetPixels32();
        int r = 0, g = 0, b = 0, a = 0;
        foreach (var p in px) { if (p.r < 128) r++; if (p.g < 128) g++; if (p.b < 128) b++; if (p.a < 128) a++; }
        return $"슬롯 {MeshletRayTracing.additionalLightCount}개, URP 추가 라이트 인덱스 {MeshletRayTracing.additionalLightSlots}, 채널별 그림자 px {r} / {g} / {b} / {a}";
    }
    // 한 구성: active 라이트들만 켜고 네 장 (섀도맵 그림자 끔 / 켬, 레이트레이싱 그림자 끔 / 켬)
    void Case(string title, Light[] active, string png)
    {
        foreach (var l in lights) { l.gameObject.SetActive(active.Contains(l)); blockers[l].SetActive(active.Contains(l)); }
        gate.rayTracing = false;
        SetShadows(active, false); var mapOff = Grab(null);
        SetShadows(active, true); var mapOn = Grab(png + "_shadowmap.png");
        gate.rayTracing = true; MeshletRayTracing.additionalLights = true;
        SetShadows(active, false); var rtOff = Grab(null);
        SetShadows(active, true); var rtOn = Grab(png + "_raytraced.png");
        Log($"{title}: {Agreement(mapOn, mapOff, rtOn, rtOff)}\n   {SlotStats()}\n   {MeshletRayTracing.modeStatus}");
        // A5: additionalLights 끔 → 추가 라이트는 섀도맵 (메인만 레이트레이싱). 추가 라이트 그림자 픽셀이 섀도맵 경로와 같아야 한다
        MeshletRayTracing.additionalLights = false;
        var rtMainOnly = Grab(null);
        Log($"   additionalLights 끔 (추가 라이트는 섀도맵): {Agreement(mapOn, mapOff, rtMainOnly, rtOff)} — 섀도맵만 / 레이트레이싱만 이 0 에 가까워야 함");
        MeshletRayTracing.additionalLights = true;
    }

    Case("A1 스폿 1 개", new[] { spot }, "a1_spot");
    Case("A2 점 1 개", new[] { point }, "a2_point");
    Case("A3 스폿 + 점", new[] { spot, point }, "a3_spot_point");
    Case("A4 라이트 5 개 (슬롯 4 + 섀도맵 1)", new[] { spot, point, spot2, spot3, spot4 }, "a4_five_lights");

    // A4 보충: 슬롯을 2 개로 줄여도 (나머지 3 개는 섀도맵) 같은 그림자 픽셀
    {
        var active = new[] { spot, point, spot2, spot3, spot4 };
        gate.rayTracing = false;
        SetShadows(active, false); var mapOff = Grab(null);
        SetShadows(active, true); var mapOn = Grab(null);
        gate.rayTracing = true;
        MeshletRayTracing.maxAdditionalLights = 2;
        SetShadows(active, false); var rtOff = Grab(null);
        SetShadows(active, true); var rtOn = Grab("a4_five_lights_two_slots_raytraced.png");
        Log($"A4 슬롯 2 개로 제한: {Agreement(mapOn, mapOff, rtOn, rtOff)}\n   {SlotStats()}");
        MeshletRayTracing.maxAdditionalLights = 4;
    }

    // A6 비용: 라이트 5 개 (슬롯 4), 화면을 Gate 가 채우게 당겨서 — additionalLights 켬 / 끔을 번갈아 (ms / render, 중앙값)
    {
        camGo.transform.position = O + new Vector3(1f, 0.5f, -7.5f); camGo.transform.LookAt(O);
        gate.rayTracing = true;
        double Measure()
        {
            cam.Render(); cam.Render();
            AsyncGPUReadback.Request(rt).WaitForCompletion();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            for (int i = 0; i < 8; ++i) cam.Render();
            AsyncGPUReadback.Request(rt).WaitForCompletion();
            return sw.Elapsed.TotalMilliseconds / 8;
        }
        var on = new List<double>(); var off = new List<double>();
        for (int round = 0; round < 7; round++)
        {
            MeshletRayTracing.additionalLights = round % 2 == 0; (round % 2 == 0 ? on : off).Add(Measure());
            MeshletRayTracing.additionalLights = round % 2 != 0; (round % 2 != 0 ? on : off).Add(Measure());
        }
        double Median(List<double> l) { var v = l.OrderBy(x => x).ToList(); return 0.5 * (v[(v.Count - 1) / 2] + v[v.Count / 2]); }
        MeshletRayTracing.additionalLights = true; cam.Render();
        Log($"A6 비용 ({W}×{H}, 라이트 5 개 · 슬롯 {MeshletRayTracing.additionalLightCount}): 추가 라이트 레이트레이싱 켬 {Median(on):0.00} ms / 끔 (섀도맵) {Median(off):0.00} ms → {Median(on) - Median(off):+0.00;-0.00} ms");
    }
}
catch (System.Exception e) { Log("EXCEPTION: " + e); }
finally
{
    MeshletRayTracing.lightAngularDiameter = angleWas; MeshletRayTracing.editModeSamples = editSamplesWas; MeshletRayTracing.maxAdditionalLights = maxWas;
    MeshletRayTracing.additionalLights = additionalWas; MeshletRayTracing.sceneReceivers = receiversWas; ShaderUtil.allowAsyncCompilation = asyncWas;
    for (int i = temps.Count - 1; i >= 0; --i) if (temps[i] != null) Object.DestroyImmediate(temps[i]);
}
Log($"fails={MeshShaderNative.failCount} lastError='{MeshShaderNative.LastError}'");
Log("DONE");
return sb.ToString();

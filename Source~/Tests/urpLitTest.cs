// URP Lit 셰이딩 검증 (2026-11-26, unity script eval, EDIT mode): 같은 자리에서 MeshRenderer (Unity URP Lit) 와 MeshletRenderer 를
// 번갈아 켜서 그린다. meshlet 은 URP 라이팅 코드 경로(MeshletUrpLighting.enabled = true)와 예전 근사 경로(false) 두 가지.
// Temp DontSave objects at (4000, 300, 4000): URP Lit 바닥 + Gate (반지름 ~6 m). 장면의 메인 라이트 / 앰비언트 그대로.
// 비교: 오브젝트 마스크(바닥 없이 MeshRenderer 만 그린 실루엣) 안의 PSNR / 평균 |차| / 2/255 넘는 픽셀 비율, 전체 화면 PSNR (그림자 포함).
// 렌더러: 2 = Cockpit_Renderer (Forward, 기능 없음 — SSAO 없이 라이팅만), 0 = PC_High_Renderer (Forward+, SSAO).
// 머티리얼: Gate 원본 (URP Lit metallic), Sandstone (_SPECULAR_SETUP), Concrete_02 (_DETAIL_MULX2). + 점광원 (추가 라이트 + 그림자).
// Output: report (returned + %TEMP%/hms-urplit/report.txt), PNGs alongside.
using UnityEngine;
using UnityEditor;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using HuskyLibs.Rendering.MeshShader;
using MeshShaderPaths = HuskyLibs.Rendering.MeshShader.Editor.MeshShaderPaths;
using System;
using System.IO;
using System.Text;
using System.Linq;
using System.Collections.Generic;
using Object = UnityEngine.Object;

string outDir = Path.Combine(Path.GetTempPath(), "hms-urplit") + "/";
Directory.CreateDirectory(outDir);
var log = new StringBuilder();
log.AppendLine($"dll={MeshShaderNative.dllName} failsBefore={MeshShaderNative.failCount} urpAvailable={(MeshletUrpLighting.enabled = true) && MeshletUrpLighting.available} reason='{MeshletUrpLighting.unavailableReason}'");
bool urpWas = MeshletUrpLighting.enabled;
// PC_High_Renderer 의 SSAO 기능을 잠시 끈다 (런타임 필드만, 에셋 저장 안 함 — finally 에서 되돌림). meshlet 은 아직 깊이-노멀 프리패스에 없어
// SSAO 입력에서 빠지므로, 추가 라이트 비교에서 SSAO 차이를 떼어 놓으려고
ScriptableRendererFeature ssaoFeature = null;
bool ssaoWas = false;
{
    var urp = GraphicsSettings.currentRenderPipeline;
    var list = urp?.GetType().GetField("m_RendererDataList", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)?.GetValue(urp) as ScriptableRendererData[];
    ssaoFeature = list?[0]?.rendererFeatures.FirstOrDefault(f => f != null && f.GetType().Name.Contains("ScreenSpaceAmbientOcclusion"));
    ssaoWas = ssaoFeature != null && ssaoFeature.isActive;
}
bool asyncWas = ShaderUtil.allowAsyncCompilation;
ShaderUtil.allowAsyncCompilation = false;
var temps = new List<Object>();

List<Material> FindMaterials(Mesh mesh)
{
    var list = new List<Material>();
    var model = mesh ? AssetDatabase.LoadAssetAtPath<GameObject>(AssetDatabase.GetAssetPath(mesh)) : null;
    if (model == null) return list;
    foreach (var mf in model.GetComponentsInChildren<MeshFilter>(true))
    {
        if (mf.sharedMesh != mesh) continue;
        var rend = mf.GetComponent<MeshRenderer>();
        if (rend != null) list.AddRange(rend.sharedMaterials);
        break;
    }
    return list;
}

try
{
    Vector3 origin = new Vector3(4000f, 300f, 4000f);
    var groundMat = new Material(Shader.Find("Universal Render Pipeline/Lit")) { hideFlags = HideFlags.DontSave };
    groundMat.SetColor("_BaseColor", new Color(0.55f, 0.55f, 0.55f, 1f));
    temps.Add(groundMat);
    var ground = GameObject.CreatePrimitive(PrimitiveType.Plane);
    ground.hideFlags = HideFlags.DontSave;
    temps.Add(ground);
    Object.DestroyImmediate(ground.GetComponent<Collider>());
    ground.transform.position = origin;
    ground.transform.localScale = Vector3.one * 8f;
    ground.GetComponent<MeshRenderer>().sharedMaterial = groundMat;

    const int W = 1280, H = 720;
    var rt = new RenderTexture(W, H, 24, RenderTextureFormat.ARGB32) { hideFlags = HideFlags.DontSave, antiAliasing = 1 };
    rt.Create();
    var camGo = new GameObject("HMS_UrpLitCam") { hideFlags = HideFlags.DontSave };
    var cam = camGo.AddComponent<Camera>();
    cam.enabled = false; cam.targetTexture = rt; cam.clearFlags = CameraClearFlags.SolidColor; cam.backgroundColor = Color.black;
    cam.fieldOfView = 50f; cam.nearClipPlane = 0.3f; cam.farClipPlane = 300f;
    var acd = camGo.AddComponent<UniversalAdditionalCameraData>();
    acd.renderPostProcessing = false; acd.antialiasing = AntialiasingMode.None; acd.renderShadows = true;
    temps.Insert(0, rt);
    temps.Add(camGo);
    camGo.transform.position = origin + new Vector3(9f, 6f, -13f);
    camGo.transform.LookAt(origin + new Vector3(0f, 3f, 0f));
    var tex = new Texture2D(W, H, TextureFormat.RGBA32, false);
    temps.Add(tex);

    var asset = AssetDatabase.LoadAssetAtPath<MeshletAsset>(MeshShaderPaths.Meshlets + "/Gate_400_01_LOD0_Meshlets.asset");
    var gateMats = FindMaterials(asset.sourceMesh);
    float s = 6f / asset.localBounds.extents.magnitude;
    Quaternion rot = Quaternion.Euler(0f, 205f, 0f);

    var goA = new GameObject("HMS_UrpLit_A") { hideFlags = HideFlags.DontSave };
    temps.Add(goA);
    goA.transform.SetPositionAndRotation(origin, rot);
    goA.transform.localScale = Vector3.one * s;
    goA.AddComponent<MeshFilter>().sharedMesh = asset.sourceMesh;
    var mrA = goA.AddComponent<MeshRenderer>();

    var goB = new GameObject("HMS_UrpLit_B") { hideFlags = HideFlags.DontSave };
    temps.Add(goB);
    goB.SetActive(false);
    goB.transform.SetPositionAndRotation(origin, rot);
    goB.transform.localScale = Vector3.one * s;
    var mrB = goB.AddComponent<MeshletRenderer>();
    mrB.asset = asset; mrB.renderInSceneView = false; mrB.collectStats = false; mrB.batching = false;
    mrB.motionVectors = MeshletMotionVectorMode.Off; mrB.debugMode = MeshletDebugMode.Lit;
    goB.SetActive(true);

    void SetMaterials(List<Material> mats)
    {
        var arr = new Material[asset.sourceMesh.subMeshCount];
        for (int i = 0; i < arr.Length; i++) arr[i] = mats[Math.Min(i, mats.Count - 1)];
        mrA.sharedMaterials = arr;
        mrB.materials = arr.ToList();
    }

    Color32[] Shot()
    {
        cam.Render();
        AsyncGPUReadback.Request(rt).WaitForCompletion();
        cam.Render();
        AsyncGPUReadback.Request(rt).WaitForCompletion();
        var prev = RenderTexture.active; RenderTexture.active = rt;
        tex.ReadPixels(new Rect(0, 0, W, H), 0, 0); tex.Apply(); RenderTexture.active = prev;
        return tex.GetPixels32();
    }
    void Save(Color32[] px, string name)
    {
        var t = new Texture2D(W, H, TextureFormat.RGBA32, false);
        t.SetPixels32(px); t.Apply();
        File.WriteAllBytes(outDir + name + ".png", t.EncodeToPNG());
        Object.DestroyImmediate(t);
    }
    string Metrics(Color32[] a, Color32[] b, bool[] mask)
    {
        double se = 0, sum = 0; long n = 0, over2 = 0; int max = 0;
        double seAll = 0;
        for (int i = 0; i < a.Length; i++)
        {
            int dr = a[i].r - b[i].r, dg = a[i].g - b[i].g, db = a[i].b - b[i].b;
            double e2 = (dr * dr + dg * dg + db * db) / 3.0;
            seAll += e2;
            if (!mask[i]) continue;
            n++;
            se += e2;
            int m = Math.Max(Math.Abs(dr), Math.Max(Math.Abs(dg), Math.Abs(db)));
            sum += (Math.Abs(dr) + Math.Abs(dg) + Math.Abs(db)) / 3.0;
            if (m > 2) over2++;
            if (m > max) max = m;
        }
        double psnr = n > 0 && se > 0 ? 10 * Math.Log10(255.0 * 255.0 / (se / n)) : 99;
        double psnrAll = seAll > 0 ? 10 * Math.Log10(255.0 * 255.0 / (seAll / a.Length)) : 99;
        return $"object PSNR {psnr:0.0} dB, mean|d| {sum / Math.Max(1, n):0.00}/255, >2/255 {100.0 * over2 / Math.Max(1, n):0.0}%, max {max} | frame PSNR {psnrAll:0.0} dB";
    }
    void SaveDiff(Color32[] a, Color32[] b, string name)
    {
        var px = new Color32[a.Length];
        for (int i = 0; i < a.Length; i++)
        {
            int d = Math.Max(Math.Abs(a[i].r - b[i].r), Math.Max(Math.Abs(a[i].g - b[i].g), Math.Abs(a[i].b - b[i].b)));
            byte v = (byte)Math.Min(255, d * 16);
            px[i] = new Color32(v, v, v, 255);
        }
        Save(px, name);
    }

    void Case(string label, int rendererIndex, List<Material> mats, Light extraLight)
    {
        acd.SetRenderer(rendererIndex);
        SetMaterials(mats);
        if (extraLight) extraLight.enabled = true;
        // 마스크: 바닥 없이 MeshRenderer 실루엣
        ground.SetActive(false); goB.SetActive(false); goA.SetActive(true);
        var maskShot = Shot();
        var mask = maskShot.Select(p => p.r + p.g + p.b > 0).ToArray();
        ground.SetActive(true);
        var a = Shot();
        goA.SetActive(false); goB.SetActive(true);
        MeshletUrpLighting.enabled = true;
        var bUrp = Shot();
        MeshletUrpLighting.enabled = false;
        var bOld = Shot();
        MeshletUrpLighting.enabled = true;
        goB.SetActive(false); goA.SetActive(true);
        if (extraLight) extraLight.enabled = false;
        string tag = label.Replace(' ', '_');
        Save(a, tag + "_A_MeshRenderer");
        Save(bUrp, tag + "_B_meshlet_urp");
        Save(bOld, tag + "_B_meshlet_old");
        SaveDiff(a, bUrp, tag + "_diff_urp_x16");
        SaveDiff(a, bOld, tag + "_diff_old_x16");
        log.AppendLine($"{label} (object {mask.Count(x => x)} px)");
        log.AppendLine($"    URP path : {Metrics(a, bUrp, mask)}");
        log.AppendLine($"    old path : {Metrics(a, bOld, mask)}");
        log.AppendLine($"    status  '{mrB.status}' receive '{mrB.shadowReceiveStatus}'");
    }

    var sandstone = AssetDatabase.LoadAssetAtPath<Material>("Assets/Scenes/Terminal/Art/Architechture/Materials/Sandstone_Mat.mat");
    var concrete = AssetDatabase.LoadAssetAtPath<Material>("Assets/Scenes/Terminal/Art/Architechture/Materials/Concrete_02_Mat.mat");

    Case("R2 gate", 2, gateMats, null);
    Case("R0 gate SSAO", 0, gateMats, null);
    if (sandstone) Case("R2 specular setup", 2, new List<Material> { sandstone }, null);
    if (concrete) Case("R2 detail", 2, new List<Material> { concrete }, null);

    // 점광원 (추가 라이트, 그림자): Forward+ 렌더러 0
    var lightGo = new GameObject("HMS_UrpLit_PointLight") { hideFlags = HideFlags.DontSave };
    temps.Add(lightGo);
    var point = lightGo.AddComponent<Light>();
    point.type = LightType.Point; point.color = new Color(1f, 0.55f, 0.3f); point.intensity = 6f; point.range = 18f;
    point.shadows = LightShadows.Soft;
    lightGo.transform.position = origin + new Vector3(5f, 4f, -5f);
    point.enabled = false;
    Case("R0 gate + point light (SSAO)", 0, gateMats, point);
    if (ssaoFeature != null) ssaoFeature.SetActive(false);
    point.shadows = LightShadows.None;
    Case("R0 noSSAO gate + point light no shadow", 0, gateMats, point);
    point.shadows = LightShadows.Soft;
    Case("R0 noSSAO gate + point light shadow", 0, gateMats, point);
    Case("R0 noSSAO gate", 0, gateMats, null);

    // 반사 프로브 (Forward+ 아틀라스): 실시간 프로브를 Gate 옆에 (빨간 큐브를 비춰 반사가 잘 보이게)
    var redMat = new Material(Shader.Find("Universal Render Pipeline/Unlit")) { hideFlags = HideFlags.DontSave };
    redMat.SetColor("_BaseColor", new Color(1f, 0.1f, 0.05f));
    temps.Add(redMat);
    var cube = GameObject.CreatePrimitive(PrimitiveType.Cube);
    cube.hideFlags = HideFlags.DontSave;
    temps.Add(cube);
    Object.DestroyImmediate(cube.GetComponent<Collider>());
    cube.transform.position = origin + new Vector3(-9f, 4f, 6f);
    cube.transform.localScale = new Vector3(6f, 8f, 6f);
    cube.GetComponent<MeshRenderer>().sharedMaterial = redMat;
    var probeGo = new GameObject("HMS_UrpLit_Probe") { hideFlags = HideFlags.DontSave };
    temps.Add(probeGo);
    probeGo.transform.position = origin + new Vector3(0f, 4f, 0f);
    var probe = probeGo.AddComponent<ReflectionProbe>();
    // Custom 프로브: 면마다 다른 색의 큐브맵 (URP 가 아틀라스에 넣는다 — 실시간 프로브는 스크립트 한 번 안에서 렌더가 끝나지 않음)
    var cubemap = new Cubemap(64, TextureFormat.RGBAHalf, true) { hideFlags = HideFlags.DontSave };
    temps.Add(cubemap);
    Color[] faceColors = { new Color(3f, 0.3f, 0.2f), new Color(0.2f, 2.5f, 0.3f), new Color(1.5f, 1.5f, 3f), new Color(0.3f, 0.2f, 0.1f), new Color(2.5f, 2f, 0.2f), new Color(0.2f, 0.8f, 2.5f) };
    for (int f = 0; f < 6; f++)
    {
        var px = new Color[64 * 64];
        for (int y = 0; y < 64; y++) for (int x = 0; x < 64; x++) px[y * 64 + x] = faceColors[f] * (0.5f + 0.5f * ((x / 8 + y / 8) % 2));
        cubemap.SetPixels(px, (CubemapFace)f);
    }
    cubemap.Apply(true);
    probe.mode = ReflectionProbeMode.Custom;
    probe.customBakedTexture = cubemap;
    probe.size = new Vector3(40f, 20f, 40f);
    probe.boxProjection = true;
    probe.intensity = 1f;
    Case("R0 noSSAO gate + reflection probe", 0, gateMats, null);
    log.AppendLine($"    probe texture {(probe.texture ? probe.texture.name + " " + probe.texture.width : "none")}");
    if (ssaoFeature != null) ssaoFeature.SetActive(ssaoWas);
}
catch (Exception e)
{
    log.AppendLine("EXCEPTION " + e);
}
finally
{
    MeshletUrpLighting.enabled = urpWas;
    ShaderUtil.allowAsyncCompilation = asyncWas;
    if (ssaoFeature != null) ssaoFeature.SetActive(ssaoWas);
    for (int i = temps.Count - 1; i >= 0; --i)
        if (temps[i] != null) Object.DestroyImmediate(temps[i]);
}
log.AppendLine($"fails={MeshShaderNative.failCount} lastError='{MeshShaderNative.LastError}'");
File.WriteAllText(outDir + "report.txt", log.ToString());
return log.ToString();

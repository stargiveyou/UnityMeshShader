// Cube / Capsule / Sphere: MeshRenderer (Unity URP Lit) vs MeshletRenderer, 같은 URP Lit 머티리얼 (2026-11-26, unity script eval, EDIT mode).
// Unity 기본 프리미티브 메시로 메모리 MeshletAsset (DontSave, 프로젝트에 저장 안 함) 을 만들고, 같은 자리 / 같은 Transform / 같은 머티리얼로
// A = MeshRenderer 세트, B = MeshletRenderer 세트를 번갈아 그린다. Temp DontSave objects at (4000, 300, 4000), 장면 메인 라이트 / 앰비언트 그대로.
// 비교: 오브젝트별 마스크(바닥 없이 그 MeshRenderer 만 그린 실루엣) 안 PSNR / 평균 |차| / 2/255 넘는 픽셀 비율 / 최대, 전체 화면 PSNR (바닥 그림자 포함).
// 렌더러: 0 = PC_High_Renderer (Forward+, SSAO — 장면 기본), 0 + SSAO 끔, 2 = Cockpit_Renderer (Forward, 기능 없음).
// 머티리얼: 새 URP Lit (기본값 + 색), 새 URP Lit 메탈릭 (metallic 1, smoothness 0.85), Gate 원본 머티리얼 (텍스처: 알베도 / 노멀 / 메탈릭).
// Output: report (returned + %TEMP%/hms-primitives/report.txt), PNGs alongside (A, B, diff x16, 3단 비교).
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

string outDir = Path.Combine(Path.GetTempPath(), "hms-primitives") + "/";
Directory.CreateDirectory(outDir);
var log = new StringBuilder();
bool urpWas = MeshletUrpLighting.enabled;
MeshletUrpLighting.enabled = true;
log.AppendLine($"dll={MeshShaderNative.dllName} failsBefore={MeshShaderNative.failCount} urpAvailable={MeshletUrpLighting.available} reason='{MeshletUrpLighting.unavailableReason}'");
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

try
{
    Vector3 origin = new Vector3(4000f, 300f, 4000f);
    var lit = Shader.Find("Universal Render Pipeline/Lit");
    var groundMat = new Material(lit) { hideFlags = HideFlags.DontSave };
    groundMat.SetColor("_BaseColor", new Color(0.55f, 0.55f, 0.55f, 1f));
    temps.Add(groundMat);
    var ground = GameObject.CreatePrimitive(PrimitiveType.Plane);
    ground.hideFlags = HideFlags.DontSave;
    temps.Add(ground);
    Object.DestroyImmediate(ground.GetComponent<Collider>());
    ground.transform.position = origin;
    ground.transform.localScale = Vector3.one * 4f;
    ground.GetComponent<MeshRenderer>().sharedMaterial = groundMat;

    const int W = 1280, H = 720;
    var rt = new RenderTexture(W, H, 24, RenderTextureFormat.ARGB32) { hideFlags = HideFlags.DontSave, antiAliasing = 1 };
    rt.Create();
    var camGo = new GameObject("HMS_PrimCam") { hideFlags = HideFlags.DontSave };
    var cam = camGo.AddComponent<Camera>();
    cam.enabled = false; cam.targetTexture = rt; cam.clearFlags = CameraClearFlags.SolidColor; cam.backgroundColor = Color.black;
    cam.fieldOfView = 40f; cam.nearClipPlane = 0.3f; cam.farClipPlane = 200f;
    var acd = camGo.AddComponent<UniversalAdditionalCameraData>();
    acd.renderPostProcessing = false; acd.antialiasing = AntialiasingMode.None; acd.renderShadows = true;
    temps.Insert(0, rt);
    temps.Add(camGo);
    camGo.transform.position = origin + new Vector3(1.5f, 4.2f, -10.5f);
    camGo.transform.LookAt(origin + new Vector3(0f, 1.1f, 0f));
    var tex = new Texture2D(W, H, TextureFormat.RGBA32, false);
    temps.Add(tex);

    // 프리미티브 3종: 같은 Transform 의 A (MeshRenderer) / B (MeshletRenderer)
    var kinds = new[] { PrimitiveType.Cube, PrimitiveType.Capsule, PrimitiveType.Sphere };
    var positions = new[] { new Vector3(-3.4f, 1.0f, 0f), new Vector3(0f, 2.0f, 0.4f), new Vector3(3.4f, 1.0f, 0f) };
    var rotations = new[] { Quaternion.Euler(0f, 35f, 0f), Quaternion.Euler(0f, -20f, 12f), Quaternion.Euler(20f, 40f, 0f) };
    const float scale = 2f;
    var objA = new GameObject[3];
    var mrA = new MeshRenderer[3];
    var objB = new GameObject[3];
    var mrB = new MeshletRenderer[3];
    var assets = new MeshletAsset[3];
    for (int k = 0; k < 3; k++)
    {
        var a = GameObject.CreatePrimitive(kinds[k]);
        a.name = "HMS_Prim_A_" + kinds[k];
        a.hideFlags = HideFlags.DontSave;
        temps.Add(a);
        Object.DestroyImmediate(a.GetComponent<Collider>());
        a.transform.SetPositionAndRotation(origin + positions[k], rotations[k]);
        a.transform.localScale = Vector3.one * scale;
        objA[k] = a;
        mrA[k] = a.GetComponent<MeshRenderer>();
        var mesh = a.GetComponent<MeshFilter>().sharedMesh;

        var asset = ScriptableObject.CreateInstance<MeshletAsset>();
        asset.hideFlags = HideFlags.DontSave;
        asset.name = mesh.name + "_Meshlets_Temp";
        asset.sourceMesh = mesh;
        asset.SetData(MeshletBuilder.Build(mesh, asset.settings));
        temps.Add(asset);
        assets[k] = asset;
        log.AppendLine($"{kinds[k]}: mesh '{mesh.name}' {mesh.vertexCount} verts, {mesh.triangles.Length / 3} tris → {asset.meshletCount} meshlets, uv={asset.hasUVs} tangents={asset.hasTangents} valid={asset.isValid} | {asset.buildInfo}");

        var b = new GameObject("HMS_Prim_B_" + kinds[k]) { hideFlags = HideFlags.DontSave };
        temps.Add(b);
        b.SetActive(false);
        b.transform.SetPositionAndRotation(origin + positions[k], rotations[k]);
        b.transform.localScale = Vector3.one * scale;
        var r = b.AddComponent<MeshletRenderer>();
        r.asset = asset; r.renderInSceneView = false; r.collectStats = false; r.batching = false;
        r.motionVectors = MeshletMotionVectorMode.Off; r.debugMode = MeshletDebugMode.Lit;
        objB[k] = b;
        mrB[k] = r;
    }

    void SetMaterial(Material m)
    {
        for (int k = 0; k < 3; k++)
        {
            mrA[k].sharedMaterial = m;
            mrB[k].materials = new List<Material> { m };
        }
    }
    void ShowA(bool on) { foreach (var o in objA) o.SetActive(on); }
    void ShowB(bool on) { foreach (var o in objB) o.SetActive(on); }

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
    void Save(Color32[] px, int w, int h, string name)
    {
        var t = new Texture2D(w, h, TextureFormat.RGBA32, false);
        t.SetPixels32(px); t.Apply();
        File.WriteAllBytes(outDir + name + ".png", t.EncodeToPNG());
        Object.DestroyImmediate(t);
    }
    Color32[] Diff(Color32[] a, Color32[] b)
    {
        var px = new Color32[a.Length];
        for (int i = 0; i < a.Length; i++)
        {
            int d = Math.Max(Math.Abs(a[i].r - b[i].r), Math.Max(Math.Abs(a[i].g - b[i].g), Math.Abs(a[i].b - b[i].b)));
            byte v = (byte)Math.Min(255, d * 16);
            px[i] = new Color32(v, v, v, 255);
        }
        return px;
    }
    // 3단 비교 (A | B | diff x16), 각 칸 절반 크기
    void SaveTriptych(Color32[] a, Color32[] b, Color32[] d, string name)
    {
        int w = W / 2, h = H / 2;
        var px = new Color32[w * 3 * h];
        Color32[][] src = { a, b, d };
        for (int p = 0; p < 3; p++)
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    int r = 0, g = 0, bl = 0;
                    for (int sy = 0; sy < 2; sy++) for (int sx = 0; sx < 2; sx++)
                    {
                        var c = src[p][(y * 2 + sy) * W + x * 2 + sx];
                        r += c.r; g += c.g; bl += c.b;
                    }
                    px[y * w * 3 + p * w + x] = new Color32((byte)(r / 4), (byte)(g / 4), (byte)(bl / 4), 255);
                }
        Save(px, w * 3, h, name);
    }
    string Metrics(Color32[] a, Color32[] b, bool[] mask)
    {
        double se = 0, sum = 0; long n = 0, over2 = 0; int max = 0;
        for (int i = 0; i < a.Length; i++)
        {
            if (mask != null && !mask[i]) continue;
            int dr = a[i].r - b[i].r, dg = a[i].g - b[i].g, db = a[i].b - b[i].b;
            n++;
            se += (dr * dr + dg * dg + db * db) / 3.0;
            int m = Math.Max(Math.Abs(dr), Math.Max(Math.Abs(dg), Math.Abs(db)));
            sum += (Math.Abs(dr) + Math.Abs(dg) + Math.Abs(db)) / 3.0;
            if (m > 2) over2++;
            if (m > max) max = m;
        }
        double psnr = n > 0 && se > 0 ? 10 * Math.Log10(255.0 * 255.0 / (se / n)) : 99;
        return $"{n,7} px  PSNR {psnr,5:0.0} dB  mean|d| {sum / Math.Max(1, n):0.00}/255  >2/255 {100.0 * over2 / Math.Max(1, n),5:0.00}%  max {max,3}";
    }

    // 오브젝트별 마스크 (바닥 없이 그 MeshRenderer 만). 실루엣 테두리 1 px 은 래스터 차이로 빼지 않고 그대로 포함.
    var masks = new bool[3][];
    void BuildMasks()
    {
        ground.SetActive(false); ShowB(false);
        for (int k = 0; k < 3; k++)
        {
            for (int j = 0; j < 3; j++) objA[j].SetActive(j == k);
            masks[k] = Shot().Select(p => p.r + p.g + p.b > 0).ToArray();
        }
        ShowA(true); ground.SetActive(true);
    }

    void Case(string label, int rendererIndex, bool ssao, Material mat)
    {
        acd.SetRenderer(rendererIndex);
        if (ssaoFeature != null) ssaoFeature.SetActive(rendererIndex == 0 ? ssao : ssaoWas);
        SetMaterial(mat);
        ShowB(false); ShowA(true);
        BuildMasks();
        var a = Shot();
        ShowA(false); ShowB(true);
        var b = Shot();
        MeshletUrpLighting.enabled = false;
        var bOld = Shot();
        MeshletUrpLighting.enabled = true;
        ShowB(false); ShowA(true);
        string tag = label.Replace(' ', '_').Replace("(", "").Replace(")", "").Replace(",", "");
        var d = Diff(a, b);
        Save(a, W, H, tag + "_A_MeshRenderer");
        Save(b, W, H, tag + "_B_MeshletRenderer");
        Save(d, W, H, tag + "_diff_x16");
        SaveTriptych(a, b, d, tag + "_compare");
        log.AppendLine($"[{label}]  renderer {rendererIndex}, SSAO {(rendererIndex == 0 && ssao ? "on" : "off")}, material '{mat.name}'");
        string[] names = { "Cube   ", "Capsule", "Sphere " };
        for (int k = 0; k < 3; k++)
            log.AppendLine($"    {names[k]} meshlet: {Metrics(a, b, masks[k])}   | old approx: {Metrics(a, bOld, masks[k])}");
        log.AppendLine($"    frame   meshlet: {Metrics(a, b, null)}   | old approx: {Metrics(a, bOld, null)}");
        log.AppendLine($"    status '{mrB[0].status}' / '{mrB[1].status}' / '{mrB[2].status}' receive '{mrB[0].shadowReceiveStatus}'");
    }

    var plainMat = new Material(lit) { hideFlags = HideFlags.DontSave, name = "Lit_Default_Orange" };
    plainMat.SetColor("_BaseColor", new Color(0.85f, 0.47f, 0.22f, 1f));
    temps.Add(plainMat);
    var metalMat = new Material(lit) { hideFlags = HideFlags.DontSave, name = "Lit_Metal_Smooth" };
    metalMat.SetColor("_BaseColor", new Color(0.75f, 0.78f, 0.82f, 1f));
    metalMat.SetFloat("_Metallic", 1f);
    metalMat.SetFloat("_Smoothness", 0.85f);
    temps.Add(metalMat);
    Material texMat = null;
    {
        var gate = AssetDatabase.LoadAssetAtPath<MeshletAsset>(MeshShaderPaths.Meshlets + "/Gate_400_01_LOD0_Meshlets.asset");
        var model = gate ? AssetDatabase.LoadAssetAtPath<GameObject>(AssetDatabase.GetAssetPath(gate.sourceMesh)) : null;
        if (model)
            foreach (var mf in model.GetComponentsInChildren<MeshFilter>(true))
                if (mf.sharedMesh == gate.sourceMesh) { texMat = mf.GetComponent<MeshRenderer>()?.sharedMaterial; break; }
    }

    Case("PC_High SSAO on default Lit", 0, true, plainMat);
    Case("PC_High SSAO off default Lit", 0, false, plainMat);
    Case("Cockpit Forward default Lit", 2, false, plainMat);
    Case("PC_High SSAO off metallic Lit", 0, false, metalMat);
    if (texMat) Case("PC_High SSAO off textured Lit", 0, false, texMat);
    else log.AppendLine("textured material not found");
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

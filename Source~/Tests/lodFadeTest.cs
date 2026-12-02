// LOD 크로스페이드 (2026-12-01) 정확성 (unity script eval, EDIT mode, 임시 DontSave 오브젝트 — 씬 변경 없음).
// 디더를 모든 픽셀에서 k 로 고정 (MeshletRenderer.lodCrossFadeDebugDither) 하면 그림은 τ_k = τ·2^(p·w)·2^(-w·(k+0.5)/N) 의 컷 하나 (크로스페이드 끔,
// lodPixelError = τ_k) 와 같아야 한다 → 픽셀마다 k 가 다른 실제 디더에서도 픽셀마다 크랙 없는 컷 하나가 보인다는 뜻.
// MeshletId 뷰 (meshlet 마다 다른 색, 검정 배경) 로 비교: LOD 에셋 4종 × 거리 6 × k 5, + Gate 8×8 Indirect (청크 컬링 켬 / 끔) × k 5.
// 결과: %TEMP%/hms-lodfade/fadetest.txt (+ 다른 경우 diff PNG)
using UnityEngine;
using UnityEditor;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using HuskyLibs.Rendering.MeshShader;
using MeshShaderPaths = HuskyLibs.Rendering.MeshShader.Editor.MeshShaderPaths;
using System.Text;
using System.Collections.Generic;
using System.IO;

string root = Path.Combine(Path.GetTempPath(), "hms-lodfade") + "/";
Directory.CreateDirectory(root + "fadetest/");
var sb = new StringBuilder();
sb.AppendLine($"dll={MeshShaderNative.dllName} failsBefore={MeshShaderNative.failCount} bandPosition={MeshletRenderer.lodCrossFadeBandPosition}");
const int W = 640, H = 360;
const float RW = 6f, Wd = 1f;   // 월드 반지름, 페이드 폭 (옥타브)
const int N = MeshletDrawData.k_LodFadeLevels;
int[] ks = { 0, 400, 1024, 1700, N - 1 };
Vector3 O = new Vector3(4000f, 300f, 4000f);
var temps = new List<Object>();
bool chunkWas = MeshletRenderer.lodChunkCulling;
int total = 0, exact = 0;
long diffPixels = 0;
try
{
    var rt = new RenderTexture(W, H, 24, RenderTextureFormat.ARGB32) { antiAliasing = 1, hideFlags = HideFlags.DontSave };
    rt.Create();
    temps.Add(rt);
    var camGo = new GameObject("lodfadetest_cam") { hideFlags = HideFlags.DontSave };
    temps.Add(camGo);
    var cam = camGo.AddComponent<Camera>();
    cam.enabled = false; cam.targetTexture = rt; cam.fieldOfView = 50f;
    cam.clearFlags = CameraClearFlags.SolidColor; cam.backgroundColor = Color.black;
    var acd = camGo.AddComponent<UniversalAdditionalCameraData>();
    acd.renderPostProcessing = false; acd.antialiasing = AntialiasingMode.None; acd.renderShadows = false;
    var tex = new Texture2D(W, H, TextureFormat.RGBA32, false);
    temps.Add(tex);
    Color32[] Grab()
    {
        cam.Render(); cam.Render();
        var prev = RenderTexture.active;
        RenderTexture.active = rt;
        tex.ReadPixels(new Rect(0, 0, W, H), 0, 0);
        tex.Apply();
        RenderTexture.active = prev;
        return tex.GetPixels32();
    }
    Color32[] firstA = null;
    void Compare(string label, MeshletRenderer r, int k)
    {
        // A: 크로스페이드 + 고정 디더 k
        MeshletRenderer.lodCrossFadeDebugDither = k;
        r.lodCrossFade = true; r.lodCrossFadeWidth = Wd; r.lodPixelError = 1f;
        var a = Grab();
        // B: 크로스페이드 끔, τ = τ_k
        MeshletRenderer.lodCrossFadeDebugDither = -1;
        r.lodCrossFade = false; r.lodPixelError = Mathf.Pow(2f, MeshletRenderer.lodCrossFadeBandPosition * Wd - Wd * (k + 0.5f) / N);
        var b = Grab();
        // 테스트가 실제로 컷 차이를 보는지: 같은 자세의 첫 k 그림과 다른 픽셀 수
        if (k == ks[0]) firstA = a;
        int vsFirst = 0;
        for (int i = 0; i < a.Length; i++)
            if (a[i].r != firstA[i].r || a[i].g != firstA[i].g || a[i].b != firstA[i].b) vsFirst++;
        int diff = 0, cover = 0;
        for (int i = 0; i < a.Length; i++)
        {
            bool fa = a[i].r != 0 || a[i].g != 0 || a[i].b != 0;
            if (fa) cover++;
            if (a[i].r != b[i].r || a[i].g != b[i].g || a[i].b != b[i].b) diff++;
        }
        total++;
        if (diff == 0) exact++;
        diffPixels += diff;
        sb.AppendLine($"  {label} k={k,4} (τ_k {r.lodPixelError:0.0000}): cover {cover,6} px, vs k0 {vsFirst,6} px, diff {diff} px");
        if (diff > 0)
        {
            var d = new Texture2D(W * 2, H, TextureFormat.RGBA32, false);
            d.SetPixels32(0, 0, W, H, a); d.SetPixels32(W, 0, W, H, b); d.Apply();
            File.WriteAllBytes(root + $"fadetest/{label.Replace(' ', '_')}_k{k}.png", d.EncodeToPNG());
            Object.DestroyImmediate(d);
        }
    }
    List<Material> none = new List<Material>();

    string[] names = { "Gate_400_01_LOD0_Meshlets_LOD", "CherryTree_01_LOD0_Meshlets_LOD", "Hull_Meshlets_LOD", "Cliff_02_LOD0_Meshlets_LOD" };
    float[] dists = { 1.5f, 3f, 6f, 12f, 24f, 48f };
    Vector3 dir = new Vector3(0.6f, 0.35f, -1f).normalized;
    foreach (var name in names)
    {
        var asset = AssetDatabase.LoadAssetAtPath<MeshletAsset>($"{MeshShaderPaths.Meshlets}/LOD/{name}.asset");
        float s = RW / asset.localBounds.extents.magnitude;
        var go = new GameObject("lodfadetest_" + name) { hideFlags = HideFlags.DontSave };
        temps.Add(go);
        go.SetActive(false);
        go.transform.localScale = Vector3.one * s;
        go.transform.position = O;
        var r = go.AddComponent<MeshletRenderer>();
        r.asset = asset; r.materials = none;
        r.renderInSceneView = false; r.collectStats = false; r.motionVectors = MeshletMotionVectorMode.Off;
        r.shadowCasting = ShadowCastingMode.Off; r.shadowProxyCaster = false; r.batching = false;
        r.debugMode = MeshletDebugMode.MeshletId; r.lodMode = MeshletLodMode.Auto;
        r.SyncSubmeshVisibility();
        go.SetActive(true);
        Vector3 center = go.transform.TransformPoint(asset.localBounds.center);
        sb.AppendLine($"== {name}");
        foreach (float dd in dists)
        {
            float d = RW * dd;
            camGo.transform.position = center + dir * d;
            camGo.transform.LookAt(center);
            cam.nearClipPlane = Mathf.Max(0.05f, d * 0.01f); cam.farClipPlane = d * 4f + 50f;
            foreach (int k in ks)
                Compare($"{name.Substring(0, 4)} d{dd}R", r, k);
        }
        go.SetActive(false);
    }

    // Gate 8×8 Indirect: 청크 컬링 켬 / 끔 (청크 판정의 parent 하한이 페이드 구간 아래 끝까지 남기는지)
    {
        var asset = AssetDatabase.LoadAssetAtPath<MeshletAsset>($"{MeshShaderPaths.Meshlets}/LOD/Gate_400_01_LOD0_Meshlets_LOD.asset");
        float R = asset.localBounds.extents.magnitude;
        var go = new GameObject("lodfadetest_grid") { hideFlags = HideFlags.DontSave };
        temps.Add(go);
        go.SetActive(false);
        go.transform.localScale = Vector3.one * (RW / R);
        go.transform.position = O;
        var r = go.AddComponent<MeshletRenderer>();
        r.asset = asset; r.materials = none;
        r.renderInSceneView = false; r.collectStats = false; r.motionVectors = MeshletMotionVectorMode.Off;
        r.shadowCasting = ShadowCastingMode.Off; r.shadowProxyCaster = false; r.batching = false;
        r.debugMode = MeshletDebugMode.MeshletId; r.lodMode = MeshletLodMode.Auto;
        r.instanceSource = MeshletInstanceSource.Grid; r.gridCount = new Vector3Int(8, 1, 8); r.gridSpacing = new Vector3(R * 2.4f, R, R * 2.4f);
        r.gridRandomYaw = 180f; r.gridScaleRange = new Vector2(0.8f, 1.2f); r.gridMirrorRatio = 0.3f; r.gridSeed = 11;
        r.instancing = MeshletInstancingMode.Indirect;
        r.SyncSubmeshVisibility();
        go.SetActive(true);
        Vector3 c = go.transform.TransformPoint(new Vector3(R * 2.4f * 3.5f, asset.localBounds.center.y, R * 2.4f * 3.5f));
        camGo.transform.position = c + new Vector3(-1f, 0.35f, -1f).normalized * RW * 2.4f * 7f;
        camGo.transform.LookAt(c);
        cam.nearClipPlane = 0.5f; cam.farClipPlane = 600f;
        sb.AppendLine("== Gate 8x8 Indirect");
        foreach (bool chunks in new[] { true, false })
        {
            MeshletRenderer.lodChunkCulling = chunks;
            foreach (int k in ks)
                Compare(chunks ? "grid chunks" : "grid flat", r, k);
        }
        go.SetActive(false);
    }
}
catch (System.Exception e) { sb.AppendLine("EXCEPTION " + e); }
finally
{
    MeshletRenderer.lodCrossFadeDebugDither = -1;
    MeshletRenderer.lodChunkCulling = chunkWas;
    for (int i = temps.Count - 1; i >= 0; --i)
        if (temps[i]) Object.DestroyImmediate(temps[i]);
}
sb.Insert(0, $"SUMMARY exact {exact}/{total}, diff pixels total {diffPixels}, failsAfter={MeshShaderNative.failCount}\n");
File.WriteAllText(root + "fadetest.txt", sb.ToString());
return sb.ToString().Substring(0, System.Math.Min(600, sb.Length));

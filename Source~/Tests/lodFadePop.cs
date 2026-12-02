// LOD 크로스페이드 (2026-12-01) 팝핑 측정 (unity script eval, EDIT mode, 임시 DontSave — 씬 변경 없음).
// 카메라는 고정하고 τ 를 스텝마다 ×1.0225 (0.5 → 약 17 px) 로 키운다 — 투영 오차 ∝ 1/거리 라 카메라가 같은 비율로 물러나는 것과
// 같은 LOD 변화이지만 카메라 이동에 따른 그림 변화가 없어, 스텝 사이 바뀐 픽셀 = LOD 전환 (팝핑) 만 남는다.
// Lit 뷰 (그림자 끔, 검정 배경), 크로스페이드 끔 / 폭 0.5 / 폭 1, 에셋 3종 × 카메라 거리 3 R.
// 결과 %TEMP%/hms-lodfade/pop/<asset>/<variant>_<step>.raw (RGBA32, W×H), pop.txt → lodFadePop.py
using UnityEngine;
using UnityEditor;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using HuskyLibs.Rendering.MeshShader;
using MeshShaderPaths = HuskyLibs.Rendering.MeshShader.Editor.MeshShaderPaths;
using System.Text;
using System.Collections.Generic;
using System.IO;

string root = Path.Combine(Path.GetTempPath(), "hms-lodfade") + "/pop/";
Directory.CreateDirectory(root);
var sb = new StringBuilder();
sb.AppendLine($"dll={MeshShaderNative.dllName} failsBefore={MeshShaderNative.failCount} bandPosition={MeshletRenderer.lodCrossFadeBandPosition}");
const int W = 480, H = 320, Steps = 160;
const float RW = 6f, Ratio = 1.0225f, Tau0 = 0.5f, Dist = 3f;
Vector3 O = new Vector3(4000f, 300f, 4000f);
var variants = new (string name, float w)[] { ("off", 0f), ("w05", 0.5f), ("w1", 1f) };
var temps = new List<Object>();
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
    var rt = new RenderTexture(W, H, 24, RenderTextureFormat.ARGB32) { antiAliasing = 1, hideFlags = HideFlags.DontSave };
    rt.Create();
    temps.Add(rt);
    var camGo = new GameObject("lodfadepop_cam") { hideFlags = HideFlags.DontSave };
    temps.Add(camGo);
    var cam = camGo.AddComponent<Camera>();
    cam.enabled = false; cam.targetTexture = rt; cam.fieldOfView = 40f;
    cam.clearFlags = CameraClearFlags.SolidColor; cam.backgroundColor = Color.black;
    var acd = camGo.AddComponent<UniversalAdditionalCameraData>();
    acd.renderPostProcessing = false; acd.antialiasing = AntialiasingMode.None; acd.renderShadows = false;
    var tex = new Texture2D(W, H, TextureFormat.RGBA32, false);
    temps.Add(tex);
    foreach (var name in new[] { "Gate_400_01_LOD0_Meshlets_LOD", "CherryTree_01_LOD0_Meshlets_LOD", "Hull_Meshlets_LOD" })
    {
        var asset = AssetDatabase.LoadAssetAtPath<MeshletAsset>($"{MeshShaderPaths.Meshlets}/LOD/{name}.asset");
        // 잎 면적 보존으로 LOD 바운드가 커진 에셋도 있어 레벨 0 meshlet 구로 중심 / 반지름을 잡는다
        Bounds b0 = new Bounds();
        bool first = true;
        for (int m = 0; m < asset.meshletCount; m++)
        {
            if (!asset.IsBaseMeshlet(m)) continue;
            var mb = asset.bounds[m];
            var bb = new Bounds(mb.center, Vector3.one * mb.radius * 2f);
            if (first) { b0 = bb; first = false; } else b0.Encapsulate(bb);
        }
        float s = RW / b0.extents.magnitude;
        string dir = root + name + "/";
        Directory.CreateDirectory(dir);
        var go = new GameObject("lodfadepop_" + name) { hideFlags = HideFlags.DontSave };
        temps.Add(go);
        go.SetActive(false);
        go.transform.localScale = Vector3.one * s;
        go.transform.position = O;
        var r = go.AddComponent<MeshletRenderer>();
        r.asset = asset; r.materials = FindMaterials(asset.sourceMesh);
        r.renderInSceneView = false; r.collectStats = false; r.motionVectors = MeshletMotionVectorMode.Off;
        r.shadowCasting = ShadowCastingMode.Off; r.shadowProxyCaster = false; r.batching = false;
        r.debugMode = MeshletDebugMode.Lit; r.lodMode = MeshletLodMode.Auto;
        r.SyncSubmeshVisibility();
        go.SetActive(true);
        Vector3 center = go.transform.TransformPoint(b0.center);
        Vector3 viewDir = new Vector3(0.6f, 0.3f, -1f).normalized;
        camGo.transform.position = center + viewDir * Dist * RW;
        camGo.transform.LookAt(center);
        cam.nearClipPlane = 0.1f; cam.farClipPlane = Dist * RW * 4f + 50f;
        float tau = Tau0;
        for (int i = 0; i < Steps; i++, tau *= Ratio)
        {
            r.lodPixelError = tau;
            foreach (var v in variants)
            {
                r.lodCrossFade = v.w > 0f;
                if (v.w > 0f) r.lodCrossFadeWidth = v.w;
                cam.Render(); cam.Render();
                var prev = RenderTexture.active;
                RenderTexture.active = rt;
                tex.ReadPixels(new Rect(0, 0, W, H), 0, 0);
                tex.Apply();
                RenderTexture.active = prev;
                File.WriteAllBytes(dir + $"{v.name}_{i:000}.raw", tex.GetRawTextureData());
            }
        }
        go.SetActive(false);
        sb.AppendLine($"{name}: {Steps} steps, τ {Tau0}..{Tau0 * Mathf.Pow(Ratio, Steps - 1):0.#} px at {Dist} R");
    }
    sb.AppendLine($"failsAfter={MeshShaderNative.failCount}");
}
catch (System.Exception e) { sb.AppendLine("EXCEPTION " + e); }
finally
{
    for (int i = temps.Count - 1; i >= 0; --i)
        if (temps[i]) Object.DestroyImmediate(temps[i]);
}
File.WriteAllText(root + "pop.txt", sb.ToString());
return sb.ToString();

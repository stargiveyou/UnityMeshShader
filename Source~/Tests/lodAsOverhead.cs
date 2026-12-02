// M8-3: LOD 판정의 AS 비용 — 모두 레벨 0 일 때 (가장 나쁜 경우) 얼마나 더 드는가 (unity script eval, EDIT mode).
// lodPerf.cs 와 같은 장면 (인스턴스 100×100 격자, 카메라가 가장자리에서 가로질러 봄, MeshletId, 1920×1080).
// 같은 세션에서 번갈아 (라운드마다 순서 돌림):
//   base     = LOD 없는 일반 에셋 (MeshletBuilder meshlet)
//   L0 only  = LOD 에셋 lodMode Off (레벨 0 만 디스패치 — clusterlod 레벨 0 meshlet)
//   force L0 = LOD 에셋 lodForceLevel 0 (모든 레벨 디스패치, AS 가 레벨만 보고 레벨 0 선택 → 그림은 L0 only 와 같아야 함)
//   tau 0.01 = LOD 에셋 Auto τ 0.01 px (모든 레벨 디스패치 + 투영 계산, 거의 모두 레벨 0)
//   tau 1    = LOD 에셋 Auto τ 1 px (참고)
// 확인: L0 only 와 force L0 이미지 바이트 동일.
using UnityEngine;
using UnityEditor;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using HuskyLibs.Rendering.MeshShader;
using MeshShaderPaths = HuskyLibs.Rendering.MeshShader.Editor.MeshShaderPaths;
using System.Text;
using System.Linq;
using System.Collections.Generic;
using System.Diagnostics;

var sb = new StringBuilder();
const int kRounds = 5, kN = 6;
var temps = new List<Object>();
try
{
    var rt = new RenderTexture(1920, 1080, 24, RenderTextureFormat.ARGB32) { hideFlags = HideFlags.DontSave };
    rt.Create();
    temps.Add(rt);
    var camGo = new GameObject("HMS_LodAsCam") { hideFlags = HideFlags.DontSave };
    temps.Add(camGo);
    var cam = camGo.AddComponent<Camera>();
    cam.enabled = false; cam.clearFlags = CameraClearFlags.SolidColor; cam.backgroundColor = Color.black; cam.fieldOfView = 60f; cam.targetTexture = rt;
    var acd = camGo.AddComponent<UniversalAdditionalCameraData>();
    acd.renderPostProcessing = false; acd.antialiasing = AntialiasingMode.None;
    var tex = new Texture2D(1920, 1080, TextureFormat.RGBA32, false);
    temps.Add(tex);

    foreach (string name in new[] { "Gate_400_01_LOD0_Meshlets", "CherryTree_01_LOD0_Meshlets" })
    {
        var baseAsset = AssetDatabase.LoadAssetAtPath<MeshletAsset>($"{MeshShaderPaths.Meshlets}/{name}.asset");
        var lodAsset = AssetDatabase.LoadAssetAtPath<MeshletAsset>($"{MeshShaderPaths.Meshlets}/LOD/{name}_LOD.asset");
        float R = lodAsset.localBounds.extents.magnitude;
        Vector3 basePos = new Vector3(8000f, 300f, 8000f);
        cam.nearClipPlane = R * 0.01f;
        cam.farClipPlane = R * 400f;
        camGo.transform.position = basePos + new Vector3(-R * 110f, R * 1.5f, 0f);
        camGo.transform.rotation = Quaternion.LookRotation(Vector3.right + Vector3.down * 0.02f);

        MeshletRenderer Make(MeshletAsset a)
        {
            var go = new GameObject("HMS_LodAs_" + a.name) { hideFlags = HideFlags.DontSave };
            temps.Add(go);
            go.SetActive(false);
            go.transform.position = basePos;
            var r = go.AddComponent<MeshletRenderer>();
            r.asset = a; r.renderInSceneView = false; r.collectStats = false; r.motionVectors = MeshletMotionVectorMode.Off;
            r.shadowCasting = ShadowCastingMode.Off; r.shadowProxyCaster = false; r.debugMode = MeshletDebugMode.MeshletId;
            r.instanceSource = MeshletInstanceSource.Grid; r.gridCount = new Vector3Int(100, 1, 100);
            r.gridSpacing = new Vector3(R * 2.2f, R, R * 2.2f); r.gridJitter = 0.2f; r.gridRandomYaw = 180f;
            r.gridScaleRange = new Vector2(0.8f, 1.2f); r.gridSeed = 3;
            r.SyncSubmeshVisibility();
            return r;
        }
        var rb = Make(baseAsset);
        var rl = Make(lodAsset);

        double Measure()
        {
            cam.Render();
            AsyncGPUReadback.Request(rt).WaitForCompletion();
            var sw = Stopwatch.StartNew();
            for (int i = 0; i < kN; ++i) cam.Render();
            AsyncGPUReadback.Request(rt).WaitForCompletion();
            return sw.Elapsed.TotalMilliseconds / kN;
        }
        Color32[] Grab()
        {
            cam.Render(); cam.Render();
            AsyncGPUReadback.Request(rt).WaitForCompletion();
            var prev = RenderTexture.active; RenderTexture.active = rt;
            tex.ReadPixels(new Rect(0, 0, 1920, 1080), 0, 0); tex.Apply(); RenderTexture.active = prev;
            return tex.GetPixels32();
        }
        var configs = new List<(string key, bool lodRenderer, MeshletLodMode lod, int force, float tau)>
        {
            ("base    ", false, MeshletLodMode.Off, -1, 1f),
            ("L0 only ", true, MeshletLodMode.Off, -1, 1f),
            ("force L0", true, MeshletLodMode.Auto, 0, 1f),
            ("tau 0.01", true, MeshletLodMode.Auto, -1, 0.01f),
            ("tau 1   ", true, MeshletLodMode.Auto, -1, 1f),
        };
        void Apply((string key, bool lodRenderer, MeshletLodMode lod, int force, float tau) c, MeshletInstancingMode mode)
        {
            rb.gameObject.SetActive(!c.lodRenderer);
            rl.gameObject.SetActive(c.lodRenderer);
            var r = c.lodRenderer ? rl : rb;
            r.instancing = mode; r.lodMode = c.lod; r.lodForceLevel = c.force; r.lodPixelError = c.tau;
            r.MarkInstancesDirty(false);
        }
        foreach (var mode in new[] { MeshletInstancingMode.Direct, MeshletInstancingMode.Indirect })
        {
            foreach (var c in configs) { Apply(c, mode); cam.Render(); cam.Render(); }
            Apply(configs[1], mode); var imgL0 = Grab();
            Apply(configs[2], mode); var imgForce = Grab();
            int diff = 0; for (int i = 0; i < imgL0.Length; i++) if (!imgL0[i].Equals(imgForce[i])) diff++;
            var results = new Dictionary<string, List<double>>();
            for (int round = 0; round < kRounds; ++round)
                for (int k = 0; k < configs.Count; ++k)
                {
                    var c = configs[(round * 2 + k) % configs.Count];
                    Apply(c, mode);
                    double ms = Measure();
                    if (!results.TryGetValue(c.key, out var list)) results[c.key] = list = new List<double>();
                    list.Add(ms);
                }
            sb.AppendLine($"{name} {mode} (base {baseAsset.meshletCount} meshlets, LOD L0 {lodAsset.baseMeshletCount} / all {lodAsset.meshletCount}): L0 only vs force L0 image diff {diff} px {(diff == 0 ? "IDENTICAL" : "DIFFERENT")}");
            foreach (var c in configs)
            {
                var v = results[c.key].OrderBy(x => x).ToList();
                sb.AppendLine($"   {c.key}: median {v[v.Count / 2]:0.00} ms (min {v[0]:0.00}, max {v[v.Count - 1]:0.00})");
            }
        }
        rb.gameObject.SetActive(false);
        rl.gameObject.SetActive(false);
    }
}
finally
{
    for (int i = temps.Count - 1; i >= 0; --i)
        if (temps[i] != null) Object.DestroyImmediate(temps[i]);
}
sb.AppendLine($"fails={MeshShaderNative.failCount} lastError='{MeshShaderNative.LastError}'");
System.IO.Directory.CreateDirectory(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "hms-lod"));
System.IO.File.WriteAllText(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "hms-lod", "as_overhead.txt"), sb.ToString());
return sb.ToString();

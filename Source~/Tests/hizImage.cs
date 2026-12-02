// HiZ 오클루전 (2026-11-27): 그림 동일성 — HiZ 끔 vs 켬 (Edit mode, 오프스크린 cam.Render, DontSave 장면).
// 장면 (O = (8000, 200, 8000)): 바닥 + 벽 (URP Lit 큐브 60 × 12 m, 카메라 앞 40 m) 뒤에 벚나무 Indirect 900 그루 (6 m 격자) +
//   바위 Indirect 120 + Gate 렌더러 12 개 (배칭 그룹). 모두 Lit + 그림자.
// 시점 P1 = 벽 정면 (가운데가 가려짐), P2 = 벽 옆으로 비켜 선 시점 (P1 에서 가려졌던 것이 보임).
// 순서 (MSAA 1 / 4 각각):
//   끔: P1 Render×2 → A1, P2 Render×2 → A2
//   켬: P1 Render×3 → B1 (정상 상태), P2 로 이동 직후 Render×1 → B2 (1차는 P1 의 HiZ 로 판정 → 2차가 되살림), Render×1 → B2s
//   비교: A1 vs B1, A2 vs B2, A2 vs B2s (다른 픽셀 수, 최대 차이). + HiZ 정보 (유효 / 크기 / mip / 빌드 번호).
// Result -> %TEMP%/hms-hiz/image.txt (+ PNG)
using UnityEngine;
using UnityEditor;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using HuskyLibs.Rendering.MeshShader;
using MeshShaderPaths = HuskyLibs.Rendering.MeshShader.Editor.MeshShaderPaths;
using System.Collections.Generic;
using System.IO;
using System.Text;

string outDir = Path.Combine(Path.GetTempPath(), "hms-hiz") + "/";
Directory.CreateDirectory(outDir);
var sb = new StringBuilder();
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
Vector3 O = new Vector3(8000f, 200f, 8000f);
const int W = 1280, H = 720;
bool hizWas = MeshletHiZ.enabled;
ulong fails0 = MeshShaderNative.failCount;
bool asyncWas = ShaderUtil.allowAsyncCompilation;
ShaderUtil.allowAsyncCompilation = false;
try
{
    var tree = AssetDatabase.LoadAssetAtPath<MeshletAsset>(MeshShaderPaths.Meshlets + "/LOD/CherryTree_01_LOD0_Meshlets_LOD.asset");
    var gate = AssetDatabase.LoadAssetAtPath<MeshletAsset>(MeshShaderPaths.Meshlets + "/LOD/Gate_400_01_LOD0_Meshlets_LOD.asset");
    var rock = AssetDatabase.LoadAssetAtPath<MeshletAsset>(MeshShaderPaths.Meshlets + "/LOD/Cliff_02_LOD0_Meshlets_LOD.asset");
    var all = new List<MeshletRenderer>();
    MeshletRenderer Make(string name, MeshletAsset a, Vector3 pos, Quaternion rot, Vector3 scale)
    {
        var go = new GameObject(name) { hideFlags = HideFlags.DontSave };
        temps.Add(go);
        go.SetActive(false);
        go.transform.SetPositionAndRotation(pos, rot);
        go.transform.localScale = scale;
        var r = go.AddComponent<MeshletRenderer>();
        r.asset = a; r.materials = FindMaterials(a.sourceMesh); r.renderInSceneView = false; r.collectStats = true;
        r.motionVectors = MeshletMotionVectorMode.Off; r.debugMode = MeshletDebugMode.Lit;
        r.shadowCasting = ShadowCastingMode.On; r.receiveShadows = true; r.shadowProxyCaster = true;
        r.lodMode = MeshletLodMode.Auto; r.lodPixelError = 1f;
        r.SyncSubmeshVisibility();
        all.Add(r);
        return r;
    }
    var mat = new Material(Shader.Find("Universal Render Pipeline/Lit")) { hideFlags = HideFlags.DontSave };
    mat.SetColor("_BaseColor", new Color(0.45f, 0.45f, 0.42f, 1f));
    temps.Add(mat);
    GameObject Prim(PrimitiveType t, Vector3 pos, Vector3 scale)
    {
        var go = GameObject.CreatePrimitive(t);
        go.hideFlags = HideFlags.DontSave;
        temps.Add(go);
        Object.DestroyImmediate(go.GetComponent<Collider>());
        go.transform.position = pos;
        go.transform.localScale = scale;
        go.GetComponent<MeshRenderer>().sharedMaterial = mat;
        return go;
    }
    Prim(PrimitiveType.Plane, O, Vector3.one * 40f);
    Prim(PrimitiveType.Cube, O + new Vector3(0f, 6f, 40f), new Vector3(60f, 12f, 1f));

    var rng = new System.Random(7);
    float Rand() => (float)rng.NextDouble();
    var trees = new List<Matrix4x4>();
    for (int i = 0; i < 30; i++)
        for (int j = 0; j < 30; j++)
            trees.Add(Matrix4x4.TRS(new Vector3(-90f + 6f * i + (Rand() - 0.5f) * 3f, 0f, 50f + 6f * j + (Rand() - 0.5f) * 3f),
                Quaternion.Euler(0f, Rand() * 360f, 0f), Vector3.one * (0.7f + 0.5f * Rand())));
    var forest = Make("HMS_HiZ_Forest", tree, O, Quaternion.identity, Vector3.one);
    forest.instancing = MeshletInstancingMode.Indirect;
    forest.SetInstances(trees, false);
    var rocks = new List<Matrix4x4>();
    for (int i = 0; i < 120; i++)
        rocks.Add(Matrix4x4.TRS(new Vector3((Rand() - 0.5f) * 200f, -1f, 45f + Rand() * 200f), Quaternion.Euler(0f, Rand() * 360f, 0f), Vector3.one * (0.3f + 0.4f * Rand())));
    var rockR = Make("HMS_HiZ_Rocks", rock, O, Quaternion.identity, Vector3.one);
    rockR.instancing = MeshletInstancingMode.Indirect;
    rockR.SetInstances(rocks, false);
    for (int i = 0; i < 12; i++)
    {
        float s = 0.01f * (0.9f + 0.2f * Rand());
        Make("HMS_HiZ_Gate_" + i, gate, O + new Vector3(-40f + 7f * i, 0f, 60f + 8f * (i % 4)), Quaternion.Euler(0f, 90f * (i % 4), 0f), new Vector3(s, s, s));
    }
    foreach (var r in all) r.gameObject.SetActive(true);

    var camGo = new GameObject("HMS_HiZCam") { hideFlags = HideFlags.DontSave };
    temps.Add(camGo);
    var cam = camGo.AddComponent<Camera>();
    cam.enabled = false; cam.fieldOfView = 60f; cam.nearClipPlane = 0.1f; cam.farClipPlane = 800f; cam.clearFlags = CameraClearFlags.Skybox;
    var acd = camGo.AddComponent<UniversalAdditionalCameraData>();
    acd.renderPostProcessing = false; acd.antialiasing = AntialiasingMode.None; acd.renderShadows = true;
    var tex = new Texture2D(W, H, TextureFormat.RGBA32, false);
    temps.Add(tex);
    (Vector3 pos, Vector3 look)[] views = { (new Vector3(0f, 1.7f, 0f), new Vector3(0f, 3f, 100f)), (new Vector3(45f, 4f, 20f), new Vector3(0f, 2f, 130f)) };
    void SetView(int v) { camGo.transform.position = O + views[v].pos; camGo.transform.LookAt(O + views[v].look); }

    foreach (int msaa in new[] { 1, 4 })
    {
        var rt = new RenderTexture(W, H, 24, RenderTextureFormat.ARGB32) { hideFlags = HideFlags.DontSave, antiAliasing = msaa };
        rt.Create();
        cam.targetTexture = rt;
        cam.allowMSAA = msaa > 1;
        Color32[] Grab(int renders, string tag)
        {
            for (int i = 0; i < renders; i++) cam.Render();
            var prev = RenderTexture.active; RenderTexture.active = rt;
            tex.ReadPixels(new Rect(0, 0, W, H), 0, 0); tex.Apply(); RenderTexture.active = prev;
            File.WriteAllBytes(outDir + $"msaa{msaa}_{tag}.png", tex.EncodeToPNG());
            return tex.GetPixels32();
        }
        string Diff(Color32[] a, Color32[] b)
        {
            int n = 0, max = 0;
            for (int i = 0; i < a.Length; i++)
            {
                int d = Mathf.Max(Mathf.Abs(a[i].r - b[i].r), Mathf.Max(Mathf.Abs(a[i].g - b[i].g), Mathf.Abs(a[i].b - b[i].b)));
                if (d > 0) { n++; max = Mathf.Max(max, d); }
            }
            return n == 0 ? "IDENTICAL" : $"{n} px differ (max {max})";
        }
        MeshletHiZ.enabled = false;
        SetView(0); var a1 = Grab(2, "off_p1");
        SetView(1); var a2 = Grab(2, "off_p2");
        MeshletHiZ.enabled = true;
        SetView(0); var b1 = Grab(3, "on_p1");
        string info1 = MeshShaderNative.TryGetHiZInfo(MeshletHiZ.GetHandle(cam), out var hi1) ? string.Join(",", hi1) : "none";
        SetView(1); var b2 = Grab(1, "on_p2_first");
        var b2s = Grab(1, "on_p2_steady");
        string info2 = MeshShaderNative.TryGetHiZInfo(MeshletHiZ.GetHandle(cam), out var hi2) ? string.Join(",", hi2) : "none";
        sb.AppendLine($"MSAA {msaa}: P1 off vs on (steady) {Diff(a1, b1)} | P2 off vs on (first frame after move) {Diff(a2, b2)} | P2 off vs on (steady) {Diff(a2, b2s)}");
        sb.AppendLine($"  HiZ info (valid, w, h, mips, seq, builds): after P1 {info1}, after P2 {info2}; participants last camera {MeshletHiZ.lastParticipantCount}");
        cam.targetTexture = null;
        rt.Release();
        Object.DestroyImmediate(rt);
    }
}
catch (System.Exception e) { sb.AppendLine("EXCEPTION " + e); }
finally
{
    MeshletHiZ.enabled = hizWas;
    ShaderUtil.allowAsyncCompilation = asyncWas;
    for (int i = temps.Count - 1; i >= 0; --i) if (temps[i] != null) Object.DestroyImmediate(temps[i]);
}
sb.AppendLine($"fails +{MeshShaderNative.failCount - fails0} lastError='{MeshShaderNative.LastError}'");
File.WriteAllText(outDir + "image.txt", sb.ToString());
return sb.ToString();

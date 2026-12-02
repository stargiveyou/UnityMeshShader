// 7번 동적 인스턴스 M7-1 비용 (unity script eval, EDIT mode). Gate 인스턴스 1만 개 (100 x 100, 14 m 간격, Indirect) 를
// 렌더마다 모두 움직일 때의 비용. 같은 세션에서 교차 측정 (rounds):
//   static         : 갱신 없음
//   full SetInstances : 렌더마다 SetInstances(1만 행렬, keepMotion) — 7번 전 = GraphicsBuffer 재생성, 7번 후 = 플러그인 전체 갱신
//   partial all    : 렌더마다 SetInstanceTransforms(0, 1만)   (7번 후에만, args "partial")
//   partial 1%     : 렌더마다 100개만 SetInstanceTransforms     (7번 후에만)
//   move only      : 테스트가 행렬 1만 개를 C# 로 계산만 (API 호출 없음) — wall 에 들어가는 테스트 자체 비용의 기준선
//   cpu  = (갱신 호출 + cam.Render()) 메인 스레드 시간 평균, wall = N 렌더 + GPU 대기 / N
// 결과 -> %TEMP%/hms-dynamic/perf_<tag>.txt (tag = 첫 줄 주석 대신 args 파일 %TEMP%/hms-dynamic/tag.txt)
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

string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "hms-dynamic");
System.IO.Directory.CreateDirectory(dir);
string tag = System.IO.File.Exists(System.IO.Path.Combine(dir, "tag.txt")) ? System.IO.File.ReadAllText(System.IO.Path.Combine(dir, "tag.txt")).Trim() : "current";
bool partialApi = typeof(MeshletRenderer).GetMethods().Any(m => m.Name == "SetInstanceTransforms");
var sb = new StringBuilder();
sb.AppendLine($"tag={tag} dll={MeshShaderNative.dllName} partialApi={partialApi}");
var temps = new List<Object>();
var results = new Dictionary<string, List<(double cpu, double wall, double kb)>>();
const int kRounds = 5, kN = 6, kSide = 100;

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
    Vector3 origin = new Vector3(8000f, 300f, 8000f);
    var rt = new RenderTexture(1280, 720, 24, RenderTextureFormat.ARGB32) { hideFlags = HideFlags.DontSave };
    rt.Create();
    temps.Add(rt);
    var camGo = new GameObject("HMS_DynPerfCam") { hideFlags = HideFlags.DontSave };
    temps.Add(camGo);
    var cam = camGo.AddComponent<Camera>();
    cam.enabled = false; cam.targetTexture = rt; cam.clearFlags = CameraClearFlags.SolidColor; cam.backgroundColor = Color.black;
    cam.fieldOfView = 30f; cam.nearClipPlane = 0.3f; cam.farClipPlane = 250f;
    var acd = camGo.AddComponent<UniversalAdditionalCameraData>();
    acd.renderPostProcessing = false; acd.antialiasing = AntialiasingMode.None; acd.renderShadows = false;
    camGo.transform.SetPositionAndRotation(origin + new Vector3(-640f, 120f, -640f), Quaternion.Euler(90f, 0f, 0f)); // 위에서 수직으로: 구석 ~30개만 보임

    var asset = AssetDatabase.LoadAssetAtPath<MeshletAsset>(MeshShaderPaths.Meshlets + "/Gate_400_01_LOD0_Meshlets.asset");
    float s = 6f / asset.localBounds.extents.magnitude;
    var go = new GameObject("HMS_DynPerf") { hideFlags = HideFlags.DontSave };
    temps.Add(go);
    go.SetActive(false);
    go.transform.position = origin;
    var r = go.AddComponent<MeshletRenderer>();
    r.asset = asset; r.materials = FindMaterials(asset.sourceMesh); r.renderInSceneView = false; r.collectStats = false;
    r.motionVectors = MeshletMotionVectorMode.Off; r.debugMode = MeshletDebugMode.Lit;
    r.shadowCasting = ShadowCastingMode.Off; r.batching = false;
    r.instancing = MeshletInstancingMode.Indirect;
    var rng = new System.Random(7);
    var basePos = new Vector3[kSide * kSide];
    var rot = new Quaternion[kSide * kSide];
    var mats = new Matrix4x4[kSide * kSide];
    for (int z = 0; z < kSide; z++)
    for (int x = 0; x < kSide; x++)
    {
        int i = z * kSide + x;
        basePos[i] = new Vector3((x - (kSide - 1) * 0.5f) * 14f, 0f, (z - (kSide - 1) * 0.5f) * 14f);
        rot[i] = Quaternion.Euler(0f, (float)rng.NextDouble() * 360f, 0f);
        mats[i] = Matrix4x4.TRS(basePos[i], rot[i], Vector3.one * s);
    }
    r.SetInstances(mats, false);
    go.SetActive(true);

    float t = 0f;
    void Move(int count)
    {
        t += 0.05f;
        for (int i = 0; i < count; i++)
            mats[i] = Matrix4x4.TRS(basePos[i] + new Vector3(Mathf.Sin(t + i * 0.01f) * 0.5f, 0f, 0f), rot[i], Vector3.one * s);
    }

    // mode: 0 static, 1 full SetInstances, 2 partial all, 3 partial 1%
    (double cpu, double wall, double kb) Measure(int mode)
    {
        cam.Render();
        AsyncGPUReadback.Request(rt).WaitForCompletion();
        ulong b0 = MeshShaderNative.instanceUploadStats.bytes;
        double cpu = 0;
        var wall = Stopwatch.StartNew();
        var sw = new Stopwatch();
        for (int i = 0; i < kN; i++)
        {
            if (mode == 1 || mode == 2 || mode == 4) Move(mats.Length); // 4 = 행렬 계산만 (wall 기준선)
            else if (mode == 3) Move(mats.Length / 100);
            sw.Restart();
            if (mode == 1) r.SetInstances(mats, true);
            else if (mode == 2) PartialAll();
            else if (mode == 3) PartialFew();
            cam.Render();
            cpu += sw.Elapsed.TotalMilliseconds;
        }
        AsyncGPUReadback.Request(rt).WaitForCompletion();
        wall.Stop();
        double kb = (MeshShaderNative.instanceUploadStats.bytes - b0) / 1024.0 / kN;
        return (cpu / kN, wall.Elapsed.TotalMilliseconds / kN, kb);
    }
    void PartialAll() { if (!r.SetInstanceTransforms(0, mats)) throw new System.Exception("partial failed"); }
    void PartialFew() { if (!r.SetInstanceTransforms(0, new System.ReadOnlySpan<Matrix4x4>(mats, 0, mats.Length / 100))) throw new System.Exception("partial failed"); }

    var configs = new List<(string key, int mode)> { ("static          ", 0), ("move only (no API)", 4), ("full SetInstances", 1) };
    if (partialApi) { configs.Add(("partial all      ", 2)); configs.Add(("partial 1%       ", 3)); }
    foreach (var c in configs) Measure(c.mode); // warm
    for (int round = 0; round < kRounds; round++)
        for (int k = 0; k < configs.Count; k++)
        {
            var c = configs[(round + k) % configs.Count];
            var m = Measure(c.mode);
            if (!results.TryGetValue(c.key, out var list)) results[c.key] = list = new List<(double, double, double)>();
            list.Add(m);
        }
    sb.AppendLine($"instances {r.instanceCount} (mirrored {r.mirroredInstanceCount}), mode {r.effectiveInstancing}, batches {r.batchCount}, upload {MeshShaderNative.instanceUploadStats}");
}
finally
{
    for (int i = temps.Count - 1; i >= 0; --i)
        if (temps[i] != null) Object.DestroyImmediate(temps[i]);
}
double Median(IEnumerable<double> l) { var v = l.OrderBy(x => x).ToList(); return v.Count % 2 == 1 ? v[v.Count / 2] : 0.5 * (v[v.Count / 2 - 1] + v[v.Count / 2]); }
foreach (var kv in results)
    sb.AppendLine($"{kv.Key}: cpu {Median(kv.Value.Select(x => x.cpu)):0.00} ms, wall {Median(kv.Value.Select(x => x.wall)):0.00} ms, upload {Median(kv.Value.Select(x => x.kb)):0.0} KB/render  " +
                  $"[cpu {string.Join(" ", kv.Value.Select(x => x.cpu.ToString("0.0")))}] [wall {string.Join(" ", kv.Value.Select(x => x.wall.ToString("0.0")))}]");
sb.AppendLine($"fails={MeshShaderNative.failCount} lastError='{MeshShaderNative.LastError}'");
System.IO.File.WriteAllText(System.IO.Path.Combine(dir, $"perf_{tag}.txt"), sb.ToString());
return sb.ToString();

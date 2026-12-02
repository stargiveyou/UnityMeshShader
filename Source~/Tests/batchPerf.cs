// 5번 배칭 M5-3: 렌더러 1,000개 비용 (unity script eval, EDIT mode). Gate (반지름 ~6 m) 40 x 25 격자 (14 m 간격) on a URP Lit ground,
// Lit + 그림자 드리우기/받기, 카메라는 필드 가장자리 위에서 필드를 내려다봄 (가까운 줄은 섀도 거리 안).
// 같은 세션에서 교차 측정 (rounds): batching OFF / ON (정지) / ON + 모든 멤버가 렌더마다 움직임 (그룹 버퍼 재생성 최악)
//   cpu  = cam.Render() 호출 시간 (메인 스레드: RenderGraph 기록 + 패스/이벤트 제출) 평균
//   wall = N 렌더 + GPU 대기 / N
//   events = 렌더당 플러그인 meshlet 이벤트 (렌더 스레드 동기화 후 카운트)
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
var temps = new List<Object>();
bool batcherWas = MeshletBatcher.enabled;
var results = new Dictionary<string, List<(double cpu, double wall, ulong events)>>();
const int kRounds = 5, kN = 6;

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
    Vector3 origin = new Vector3(6000f, 300f, 6000f);
    var groundMat = new Material(Shader.Find("Universal Render Pipeline/Lit")) { hideFlags = HideFlags.DontSave };
    temps.Add(groundMat);
    var ground = GameObject.CreatePrimitive(PrimitiveType.Plane);
    ground.hideFlags = HideFlags.DontSave;
    temps.Add(ground);
    Object.DestroyImmediate(ground.GetComponent<Collider>());
    ground.transform.position = origin;
    ground.transform.localScale = Vector3.one * 70f;
    ground.GetComponent<MeshRenderer>().sharedMaterial = groundMat;

    var rt = new RenderTexture(1280, 720, 24, RenderTextureFormat.ARGB32) { hideFlags = HideFlags.DontSave };
    rt.Create();
    var camGo = new GameObject("HMS_BatchPerfCam") { hideFlags = HideFlags.DontSave };
    var cam = camGo.AddComponent<Camera>();
    cam.enabled = false; cam.targetTexture = rt; cam.clearFlags = CameraClearFlags.SolidColor; cam.backgroundColor = Color.black;
    cam.fieldOfView = 60f; cam.nearClipPlane = 0.3f; cam.farClipPlane = 1000f;
    var acd = camGo.AddComponent<UniversalAdditionalCameraData>();
    acd.renderPostProcessing = false; acd.antialiasing = AntialiasingMode.None; acd.renderShadows = true;
    temps.Insert(0, rt);
    temps.Add(camGo);
    camGo.transform.position = origin + new Vector3(0f, 40f, -200f);
    camGo.transform.LookAt(origin + new Vector3(0f, 0f, -60f));

    var asset = AssetDatabase.LoadAssetAtPath<MeshletAsset>(MeshShaderPaths.Meshlets + "/Gate_400_01_LOD0_Meshlets.asset");
    var mats = FindMaterials(asset.sourceMesh);
    float s = 6f / asset.localBounds.extents.magnitude;
    var rng = new System.Random(5);
    var rends = new List<MeshletRenderer>();
    for (int z = 0; z < 25; z++)
    for (int x = 0; x < 40; x++)
    {
        var go = new GameObject($"HMS_BP_{x}_{z}") { hideFlags = HideFlags.DontSave };
        temps.Add(go);
        go.SetActive(false);
        go.transform.SetPositionAndRotation(origin + new Vector3((x - 19.5f) * 14f, 0f, (z - 12f) * 14f), Quaternion.Euler(0f, (float)rng.NextDouble() * 360f, 0f));
        go.transform.localScale = Vector3.one * s;
        var r = go.AddComponent<MeshletRenderer>();
        r.asset = asset; r.materials = new List<Material>(mats); r.renderInSceneView = false; r.collectStats = false;
        r.motionVectors = MeshletMotionVectorMode.Off; r.debugMode = MeshletDebugMode.Lit;
        go.SetActive(true);
        rends.Add(r);
    }
    sb.AppendLine($"renderers {rends.Count}, shared GPU assets {MeshletGpuAssetCount()}");
    int MeshletGpuAssetCount() => (int)typeof(MeshletRenderer).Assembly.GetType("HuskyLibs.Rendering.MeshShader.MeshletGpuAsset")
        .GetProperty("cachedCount", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public).GetValue(null);

    float wobble = 0f;
    (double cpu, double wall, ulong events) Measure(bool moving)
    {
        cam.Render();
        AsyncGPUReadback.Request(rt).WaitForCompletion();
        ulong e0 = MeshShaderNative.meshletDrawCount;
        double cpu = 0;
        var wall = Stopwatch.StartNew();
        var sw = new Stopwatch();
        for (int i = 0; i < kN; i++)
        {
            if (moving)
            {
                wobble += 0.01f;
                foreach (var r in rends) r.transform.position += new Vector3(Mathf.Sin(wobble) * 0.001f, 0f, 0f);
            }
            sw.Restart();
            cam.Render();
            cpu += sw.Elapsed.TotalMilliseconds;
        }
        AsyncGPUReadback.Request(rt).WaitForCompletion();
        wall.Stop();
        ulong events = (MeshShaderNative.meshletDrawCount - e0) / kN;
        return (cpu / kN, wall.Elapsed.TotalMilliseconds / kN, events);
    }

    var configs = new (string key, bool batch, bool moving)[]
    {
        ("batching OFF        ", false, false),
        ("batching ON  static ", true, false),
        ("batching ON  moving ", true, true),
    };
    foreach (var c in configs) { MeshletBatcher.enabled = c.batch; Measure(c.moving); } // warm
    for (int round = 0; round < kRounds; round++)
        for (int k = 0; k < configs.Length; k++)
        {
            var c = configs[(round + k) % configs.Length];
            MeshletBatcher.enabled = c.batch;
            var m = Measure(c.moving);
            if (!results.TryGetValue(c.key, out var list)) results[c.key] = list = new List<(double, double, ulong)>();
            list.Add(m);
        }
    var lead = rends.FirstOrDefault(r => r.batchStatus.StartsWith("그룹 리더"));
    sb.AppendLine($"leader: {lead?.batchStatus} | shadow '{lead?.shadowStatus}'");
}
finally
{
    MeshletBatcher.enabled = batcherWas;
    for (int i = temps.Count - 1; i >= 0; --i)
        if (temps[i] != null) Object.DestroyImmediate(temps[i]);
}
double Median(IEnumerable<double> l) { var v = l.OrderBy(x => x).ToList(); return v.Count % 2 == 1 ? v[v.Count / 2] : 0.5 * (v[v.Count / 2 - 1] + v[v.Count / 2]); }
foreach (var kv in results)
    sb.AppendLine($"{kv.Key}: cpu {Median(kv.Value.Select(x => x.cpu)):0.00} ms, wall {Median(kv.Value.Select(x => x.wall)):0.00} ms, events {kv.Value[0].events}/render  " +
                  $"[cpu {string.Join(" ", kv.Value.Select(x => x.cpu.ToString("0.0")))}] [wall {string.Join(" ", kv.Value.Select(x => x.wall.ToString("0.0")))}]");
sb.AppendLine($"fails={MeshShaderNative.failCount} lastError='{MeshShaderNative.LastError}'");
System.IO.Directory.CreateDirectory(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "hms-batch"));
System.IO.File.WriteAllText(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "hms-batch", "perf.txt"), sb.ToString());
return sb.ToString();

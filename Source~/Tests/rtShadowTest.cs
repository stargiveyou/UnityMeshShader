// 레이트레이싱 메인 라이트 그림자 (MeshletRenderer.rayTracing) 검증 (unity script eval, EDIT mode, 2026-11-28).
// 임시 오브젝트 (DontSave) 를 (4000, 300, 4000) 에 두고 임시 카메라 → RT 로 그린다. 씬은 건드리지 않는다.
//   V1 Gate (URP Lit)            : rayTracing 끔 (섀도맵) / 켬 — 그림자 영역 일치율, 이미지
//   V2 CherryTree (알파 테스트)   : 끔 / 켬
//   V3 Gate 8x8 Indirect 인스턴싱 : 끔 / 켬 (HiZ 2차 패스 경로 포함)
//   V4 Gate 9개 배칭              : 끔 / 켬
//   V5 이동                       : 렌더러를 옮긴 뒤 다시 그려 가속 구조가 따라오는지
//   V6 씬 MeshRenderer 가리개     : 큐브가 meshlet 에 그림자를 드리우는지 (includeSceneRenderers 켬 / 끔)
// 결과: %TEMP%/hms-rt/shadow_test.txt, 이미지 Captures/2026-11-30_rt-soft-receivers/hard-regression/ (처음 결과: Captures/2026-11-28_rt-shadows/)
// 2026-11-30: 소프트 섀도가 기본이 되어 이 테스트는 하드 섀도 (lightAngularDiameter 0) 로 고정한다 — 11-28 이미지와 같아야 한다.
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
string outFile = System.IO.Path.Combine(outDir, "shadow_test.txt");
string capDir = "Captures/2026-11-30_rt-soft-receivers/hard-regression";
System.IO.Directory.CreateDirectory(capDir);
void Log(string s) { sb.AppendLine(s); System.IO.File.WriteAllText(outFile, sb.ToString()); }
var temps = new List<Object>();
const int W = 1280, H = 720;
Vector3 O = new Vector3(4000f, 300f, 4000f);
bool includeWas = MeshletRayTracing.includeSceneRenderers;
float angleWas = MeshletRayTracing.lightAngularDiameter;
bool receiversWas = MeshletRayTracing.sceneReceivers;
MeshletRayTracing.lightAngularDiameter = 0f;
MeshletRayTracing.sceneReceivers = false;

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
    Log($"supportsRayTracing={SystemInfo.supportsRayTracing} MeshletRayTracing.supported={MeshletRayTracing.supported} reason='{MeshletRayTracing.unavailableReason}' dll={MeshShaderNative.dllName}");
    var rt = new RenderTexture(W, H, 24, RenderTextureFormat.ARGB32) { hideFlags = HideFlags.DontSave };
    rt.Create(); temps.Add(rt);
    var camGo = new GameObject("HMS_RtShadowCam") { hideFlags = HideFlags.DontSave };
    temps.Add(camGo);
    var cam = camGo.AddComponent<Camera>();
    cam.enabled = false; cam.targetTexture = rt; cam.fieldOfView = 50f; cam.nearClipPlane = 0.1f; cam.farClipPlane = 500f;
    cam.clearFlags = CameraClearFlags.SolidColor; cam.backgroundColor = new Color(0.05f, 0.07f, 0.1f);
    var acd = camGo.AddComponent<UniversalAdditionalCameraData>();
    acd.renderPostProcessing = false; acd.antialiasing = AntialiasingMode.None; acd.renderShadows = true;
    var tex = new Texture2D(W, H, TextureFormat.RGBA32, false);
    temps.Add(tex);

    var sun = Object.FindObjectsByType<Light>().FirstOrDefault(l => l.type == LightType.Directional && l.isActiveAndEnabled);
    Log($"main light: {(sun ? sun.name + " dir " + sun.transform.forward + " shadows " + sun.shadows + " strength " + sun.shadowStrength : "none")}");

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
    string Compare(Color32[] a, Color32[] b)
    {
        int fg = 0, differ = 0, darker = 0, brighter = 0; double sum = 0;
        for (int i = 0; i < a.Length; i++)
        {
            if (Bg(a[i]) && Bg(b[i])) continue;
            fg++;
            float d = Lum(b[i]) - Lum(a[i]);
            sum += Mathf.Abs(d);
            if (Mathf.Abs(d) > 0.08f) { differ++; if (d < 0) darker++; else brighter++; }
        }
        return fg == 0 ? "물체 픽셀 없음" : $"물체 px {fg}, 평균 |밝기 차| {sum / fg * 255:F2}/255, 차이 > 20/255 인 px {100.0 * differ / fg:F2}% (RT 쪽이 어두움 {100.0 * darker / fg:F2}% / 밝음 {100.0 * brighter / fg:F2}%)";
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
        r.motionVectors = MeshletMotionVectorMode.Off; r.debugMode = MeshletDebugMode.Lit; r.SyncSubmeshVisibility();
        return r;
    }
    void SetRt(IEnumerable<MeshletRenderer> rs, bool on) { foreach (var r in rs) r.rayTracing = on; }
    string Pair(string title, IList<MeshletRenderer> rs, string png)
    {
        SetRt(rs, false);
        var off = Grab(png + "_shadowmap.png");
        SetRt(rs, true);
        var on = Grab(png + "_raytraced.png");
        string line = $"{title}: {Compare(off, on)}\n   {MeshletRayTracing.status}\n   동기화 {MeshletRayTracing.lastSyncMilliseconds:F2} ms (다시 넣음 {MeshletRayTracing.lastRebuiltCasters}, 변환 갱신 {MeshletRayTracing.lastUpdatedCasters})";
        Log(line);
        return line;
    }
    Vector3 lightBack = sun ? -sun.transform.forward : Vector3.up;

    // 지면: 큰 Cliff 를 눕히는 대신 Gate 자체 그림자 + 바닥용 Cliff (meshlet 수신자)
    var gateAsset = AssetDatabase.LoadAssetAtPath<MeshletAsset>("Assets/_HuskyWork/MeshShader/Meshlets/LOD/Gate_400_01_LOD0_Meshlets_LOD.asset");
    float gateScale = 6f / gateAsset.localBounds.extents.magnitude;
    Vector3 gateCenter = gateAsset.localBounds.center * gateScale;

    // ---- V1 Gate ----
    {
        var gate = Make("HMS_RtGate", "Gate_400_01_LOD0_Meshlets", O, gateScale);
        gate.gameObject.SetActive(true);
        camGo.transform.position = O + gateCenter + new Vector3(7f, 4f, -11f); camGo.transform.LookAt(O + gateCenter);
        Pair("V1 Gate", new[] { gate }, "v1_gate");
        Log($"   렌더러 상태: {gate.rayTracingStatus} | SSAO: {gate.ssaoStatus} | 받기: {gate.shadowReceiveStatus}");

        // ---- V5 이동 ----
        var before = Grab(null);
        gate.transform.position = O + new Vector3(1.5f, 0f, 0f);
        camGo.transform.position += new Vector3(1.5f, 0f, 0f);
        var after = Grab("v5_gate_moved_raytraced.png");
        Log($"V5 이동 (렌더러와 카메라를 같이 +1.5 m): 이동 전 대비 {Compare(before, after)} — 같아야 함 (가속 구조가 따라옴). 변환 갱신 {MeshletRayTracing.lastUpdatedCasters}");
        gate.transform.position = O;
        camGo.transform.position -= new Vector3(1.5f, 0f, 0f);

        // ---- V6 씬 MeshRenderer 가리개 ----
        var cube = GameObject.CreatePrimitive(PrimitiveType.Cube);
        cube.hideFlags = HideFlags.DontSave; temps.Add(cube);
        Object.DestroyImmediate(cube.GetComponent<Collider>());
        cube.transform.position = O + gateCenter + lightBack * 9f; cube.transform.localScale = Vector3.one * 3f;
        MeshletRayTracing.includeSceneRenderers = true;
        var withCube = Grab("v6_cube_caster_included.png");
        MeshletRayTracing.includeSceneRenderers = false;
        var withoutCube = Grab("v6_cube_caster_excluded.png");
        MeshletRayTracing.includeSceneRenderers = true;
        cube.SetActive(false);
        var noCube = Grab(null);
        Log($"V6 큐브 가리개: 포함 vs 큐브 없음 {Compare(noCube, withCube)}\n   제외 (includeSceneRenderers 끔) vs 큐브 없음 {Compare(noCube, withoutCube)}");

        // ---- V7 빌드 생략 (씬 렌더러 제외 = 바뀐 것이 없으면 가속 구조를 다시 빌드하지 않는다): 60 번 그린 뒤에도 같은가 ----
        MeshletRayTracing.includeSceneRenderers = false;
        var manualFirst = Grab(null);
        for (int i = 0; i < 60; i++) cam.Render();
        var manualLast = Grab("v7_gate_manual_after_60_renders.png");
        Log($"V7 빌드 생략 (includeSceneRenderers 끔), 60 회 렌더 뒤: {Compare(manualFirst, manualLast)} — 같아야 함");
        MeshletRayTracing.includeSceneRenderers = true;
        gate.gameObject.SetActive(false);
    }

    // ---- V2 CherryTree (씬 meshlet 나무의 머티리얼 = VegetationSSS) ----
    {
        // 나무 머티리얼 (VegetationSSS, 알파 테스트) 은 에셋에서 직접 읽는다 — 2026-11-30: 작업용 씬에 meshlet 나무가 없어도 같은 결과가 나오게
        // (예전에는 씬의 meshlet 나무에서 가져왔다. 같은 머티리얼 에셋이다)
        var vegetation = new[] { "CherryTreeBarkRough_Mat", "CherryTreeKnot_Mat", "CherryTreeBark_Mat", "CherryTree_Mat" }
            .Select(n => AssetDatabase.LoadAssetAtPath<Material>($"Assets/Scenes/Garden/Art/Vegetation/Materials/{n}.mat")).ToList();
        bool sceneTree = vegetation.All(m => m != null);
        var tree = Make("HMS_RtTree", "CherryTree_01_LOD0_Meshlets", O, 1f, sceneTree ? vegetation : null);
        tree.gameObject.SetActive(true);
        Vector3 c = O + tree.asset.localBounds.center;
        camGo.transform.position = c + new Vector3(6f, 2f, -9f); camGo.transform.LookAt(c);
        Pair($"V2 CherryTree (머티리얼 {(sceneTree ? "VegetationSSS 에셋" : "FBX 기본")})", new[] { tree }, "v2_cherry");
        tree.gameObject.SetActive(false);
    }

    // ---- V3 인스턴싱 Indirect 8x8 ----
    {
        var grid = Make("HMS_RtGrid", "Gate_400_01_LOD0_Meshlets", O, gateScale);
        float R = gateAsset.localBounds.extents.magnitude;
        grid.instancing = MeshletInstancingMode.Indirect; grid.instanceSource = MeshletInstanceSource.Grid;
        grid.gridCount = new Vector3Int(8, 1, 8); grid.gridSpacing = new Vector3(R * 2.4f, R, R * 2.4f); grid.gridRandomYaw = 40f; grid.gridSeed = 5;
        grid.gameObject.SetActive(true);
        camGo.transform.position = O + new Vector3(-30f, 22f, -55f); camGo.transform.LookAt(O + new Vector3(0f, 2f, 0f));
        Pair("V3 Gate 8x8 Indirect", new[] { grid }, "v3_grid");
        Log($"   인스턴스 {grid.instanceCount}, HiZ {MeshletHiZ.enabled}, 실제 인스턴싱 {grid.effectiveInstancing}");

        // ---- V8 동적 인스턴스: 일부 숨김 / 이동 → 가속 구조가 따라오는지 ----
        var gridBase = Grab(null);
        int instancesBefore = MeshletRayTracing.meshletInstanceCount;
        grid.SetInstancesVisible(0, 32, false);
        cam.Render();
        int updatedHide = MeshletRayTracing.lastUpdatedCasters, instancesHidden = MeshletRayTracing.meshletInstanceCount;
        var gridHidden = Grab("v8_grid_32_hidden_raytraced.png");
        grid.SetInstancesVisible(0, 32, true);
        cam.Render();
        var gridRestored = Grab(null);
        Log($"V8 인스턴스 32 개 숨김: meshlet 인스턴스 {instancesBefore} → {instancesHidden} (변환 갱신 {updatedHide}), 다시 보임 {MeshletRayTracing.meshletInstanceCount}\n   숨김 vs 처음 {Compare(gridBase, gridHidden)}\n   복구 vs 처음 {Compare(gridBase, gridRestored)} — 같아야 함");
        var slots = new MeshletInstance[1];
        grid.ReadInstanceSlots(10, slots);
        Matrix4x4 moved = slots[0].matrix; moved.m13 += R * 1.5f;
        // 슬롯 10 의 인스턴스가 어느 사용자 인덱스인지 모르므로 전체를 Matrices 로 다시 준다 (하나만 위로 올림)
        var all = grid.BuildInstanceMatrices();
        all[10] = Matrix4x4.Translate(new Vector3(0f, R * 1.5f, 0f)) * all[10];
        grid.SetInstanceTransform(10, all[10], true);
        cam.Render();
        int updatedMove = MeshletRayTracing.lastUpdatedCasters;
        var gridMoved = Grab("v8_grid_one_raised_raytraced.png");
        Log($"V8 인스턴스 하나를 위로: 변환 갱신 {updatedMove}, 처음 대비 {Compare(gridBase, gridMoved)} — 달라야 함 (올린 게이트 + 그림자)");
        grid.gameObject.SetActive(false);
    }

    // ---- V4 배칭 9개 ----
    {
        var list = new List<MeshletRenderer>();
        for (int z = 0; z < 3; z++)
            for (int x = 0; x < 3; x++)
            {
                var g = Make($"HMS_RtBatch_{x}_{z}", "Gate_400_01_LOD0_Meshlets", O + new Vector3((x - 1) * 14f, 0f, (z - 1) * 14f), gateScale);
                g.transform.rotation = Quaternion.Euler(0f, x * 30f + z * 15f, 0f);
                g.gameObject.SetActive(true);
                list.Add(g);
            }
        camGo.transform.position = O + new Vector3(-18f, 16f, -34f); camGo.transform.LookAt(O + new Vector3(0f, 2f, 0f));
        Pair("V4 Gate 9개 배칭", list, "v4_batch");
        Log($"   배칭: {list[0].batchStatus}");
        foreach (var g in list) g.gameObject.SetActive(false);
    }
}
catch (System.Exception e) { Log("EXCEPTION: " + e); }
finally
{
    MeshletRayTracing.includeSceneRenderers = includeWas;
    MeshletRayTracing.lightAngularDiameter = angleWas;
    MeshletRayTracing.sceneReceivers = receiversWas;
    for (int i = temps.Count - 1; i >= 0; --i) if (temps[i] != null) Object.DestroyImmediate(temps[i]);
}
Log($"fails={MeshShaderNative.failCount} lastError='{MeshShaderNative.LastError}'");
Log("DONE");
return sb.ToString();

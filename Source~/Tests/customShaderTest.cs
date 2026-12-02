// 커스텀 셰이더 검증 (2026-11-27): Shader Graphs/VegetationSSS_Graph (CherryTree) — MeshRenderer vs MeshletRenderer, 편집 모드 오프스크린.
// 임시 DontSave 오브젝트 (4000, 300, 4000), 씬 태양광. 에셋은 건드리지 않는다 — 정점 색은 에셋의 임시 복사본에 붙인다.
//   MR        : MeshRenderer (Unity 가 그래프를 실행 — 기준)
//   ML_off    : 등록 끔 (MeshletShaderRegistry.enabled = false) = 2026-11-27 이전 (표준 Lit 표면으로 근사)
//   ML_nocol  : 등록 켬, 정점 색 없는 에셋 복사본
//   ML        : 등록 켬, 정점 색 붙인 에셋 복사본 (AttachVertexColors 를 다시 실행)
//   novao_*   : 잎 머티리얼 복사본 _Vertex_Color_AO 0 (정점 색 없이도 맞아야 한다)
//   sss_*     : 추가 라이트 (수관 안의 점 라이트 + 스폿, 그림자 켬) — 그래프의 AdditionalLightSSS (Emission)
//   msaa4_*   : MSAA 4 (알파 투 커버리지)
//   lod_*     : LOD 에셋 복사본 (정점 색 붙임, LOD 끔 = 레벨 0) / direct_* indirect_* : GPU 인스턴싱 1개
// 출력: %TEMP%/hms-customshader/*.png + report.txt
using UnityEngine;
using UnityEditor;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using HuskyLibs.Rendering.MeshShader;
using MeshShaderPaths = HuskyLibs.Rendering.MeshShader.Editor.MeshShaderPaths;
using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Collections.Generic;
using Object = UnityEngine.Object;

string outDir = Path.Combine(Path.GetTempPath(), "hms-customshader") + "/";
Directory.CreateDirectory(outDir);
File.Delete(outDir + "report.txt");
var sb = new StringBuilder();
var temps = new List<Object>();
bool asyncWas = ShaderUtil.allowAsyncCompilation;
ShaderUtil.allowAsyncCompilation = false;

string Compare(Color32[] a, Color32[] b)
{
    double se = 0, sum = 0; int over = 0, max = 0;
    for (int i = 0; i < a.Length; i++)
    {
        int dr = a[i].r - b[i].r, dg = a[i].g - b[i].g, db = a[i].b - b[i].b;
        se += dr * dr + dg * dg + db * db;
        int m = Math.Max(Math.Abs(dr), Math.Max(Math.Abs(dg), Math.Abs(db)));
        sum += m;
        if (m > 8) over++;
        if (m > max) max = m;
    }
    double mse = se / (3.0 * a.Length);
    return $"PSNR {(mse <= 0 ? 99.0 : 10.0 * Math.Log10(255.0 * 255.0 / mse)),5:0.0} dB  mean|d| {sum / a.Length:0.000}/255  >8/255 {100.0 * over / a.Length:0.00}%  max {max}";
}

try
{
    sb.AppendLine($"dll={MeshShaderNative.dllName} failsBefore={MeshShaderNative.failCount} registry={MeshletShaderRegistry.definitions.Count} defs");
    var asset = AssetDatabase.LoadAssetAtPath<MeshletAsset>(MeshShaderPaths.Meshlets + "/CherryTree_01_LOD0_Meshlets.asset");
    var lodAsset = AssetDatabase.LoadAssetAtPath<MeshletAsset>(MeshShaderPaths.Meshlets + "/LOD/CherryTree_01_LOD0_Meshlets_LOD.asset");
    Mesh mesh = asset.sourceMesh;
    // 씬의 meshlet 벚나무와 같은 머티리얼 (VegetationSSS 그래프)
    var sceneTree = Object.FindObjectsByType<MeshletRenderer>(FindObjectsInactive.Include)
        .FirstOrDefault(r => r.asset != null && r.asset.sourceMesh == mesh && r.materials != null && r.materials.Count == mesh.subMeshCount);
    // 2026-12-02: 작업용 씬에 meshlet 나무가 없으면 같은 머티리얼 에셋을 직접 읽는다 (rtShadowTest V2 와 같은 목록 / 서브메시 순서)
    var mats = sceneTree != null ? sceneTree.materials.ToList()
        : new[] { "CherryTreeBarkRough_Mat", "CherryTreeKnot_Mat", "CherryTreeBark_Mat", "CherryTree_Mat" }
            .Select(n => AssetDatabase.LoadAssetAtPath<Material>($"Assets/Scenes/Garden/Art/Vegetation/Materials/{n}.mat")).ToList();
    if (mats.Count != mesh.subMeshCount || mats.Any(m => m == null)) throw new Exception("CherryTree VegetationSSS 머티리얼을 찾지 못했습니다");
    sb.AppendLine(sceneTree != null ? "materials: scene tree" : "materials: assets (scene has no meshlet tree)");
    for (int s = 0; s < mats.Count; s++)
        sb.AppendLine($"sub{s}: {mats[s].name} [{mats[s].shader.name}] → {MeshletMaterialReader.Read(mats[s]).Summary()}");
    int leafSub = mats.FindIndex(m => m.name.StartsWith("CherryTree_Mat"));
    if (leafSub < 0) throw new Exception("잎 머티리얼 (CherryTree_Mat) 이 없습니다");

    // 정점 색: 에셋 복사본에 붙인다 (원본 에셋은 그대로)
    MeshletAsset WithColors(MeshletAsset src)
    {
        var copy = Object.Instantiate(src);
        copy.hideFlags = HideFlags.DontSave; copy.name = src.name + "_Colors";
        temps.Add(copy);
        bool ok = MeshletBuilder.AttachVertexColors(copy, out string reason);
        sb.AppendLine($"AttachVertexColors({src.name}): {ok} {reason} verts {copy.vertices.Length} source {mesh.vertexCount} colors {copy.colors.Length} hasVertexColors {copy.hasVertexColors}");
        return copy;
    }
    var assetC = WithColors(asset);
    // 정점 색 없는 복사본 (2026-11-27 부터 원본 에셋에도 정점 색이 붙어 있다)
    var assetN = Object.Instantiate(asset); assetN.hideFlags = HideFlags.DontSave; assetN.name = asset.name + "_NoColors"; assetN.colors = new Color32[0]; temps.Add(assetN);
    var lodAssetC = lodAsset != null ? WithColors(lodAsset) : null;
    if (lodAssetC != null && lodAssetC.hasVertexColors)
    {
        // LOD 에셋의 뒤쪽 정점 (면적 보존으로 위치가 밀린 복사본) 에 붙인 색 = 정점 색을 지원하는 빌더로 다시 빌드했을 때의 색인가
        var rebuilt = HuskyLibs.Rendering.MeshShader.Editor.MeshletLodBuilder.Build(lodAsset.sourceMesh, lodAsset.settings, null);
        int sameVerts = 0, diff = -1, n = Math.Min(rebuilt.vertices.Length, lodAsset.vertices.Length);
        for (int i = 0; i < n; i++)
            if (rebuilt.vertices[i].position == lodAsset.vertices[i].position && rebuilt.vertices[i].uv == lodAsset.vertices[i].uv) sameVerts++;
        if (rebuilt.colors != null && rebuilt.colors.Length == lodAssetC.colors.Length)
        {
            diff = 0;
            for (int i = 0; i < rebuilt.colors.Length; i++)
            {
                Color32 a = rebuilt.colors[i], c = lodAssetC.colors[i];
                if (a.r != c.r || a.g != c.g || a.b != c.b || a.a != c.a) diff++;
            }
        }
        sb.AppendLine($"LOD 에셋 다시 빌드 (저장 안 함): 정점 {rebuilt.vertices.Length:N0} (에셋 {lodAsset.vertices.Length:N0}, 같은 정점 {sameVerts:N0}), 붙인 색과 다른 정점 {diff}");
    }

    Material leafNoVao = new Material(mats[leafSub]) { hideFlags = HideFlags.DontSave, name = mats[leafSub].name + "_noVAO" };
    leafNoVao.SetFloat("_Vertex_Color_AO", 0f); temps.Add(leafNoVao);
    var matsNoVao = mats.ToList(); matsNoVao[leafSub] = leafNoVao;

    Vector3 origin = new Vector3(4000f, 300f, 4000f);
    const float scale = 1.3f;
    GameObject NewGo(string name) { var g = new GameObject(name) { hideFlags = HideFlags.DontSave }; g.transform.position = origin; g.transform.localScale = Vector3.one * scale; temps.Add(g); g.SetActive(false); return g; }
    var groundMat = new Material(Shader.Find("Universal Render Pipeline/Lit")) { hideFlags = HideFlags.DontSave }; temps.Add(groundMat);
    groundMat.SetColor("_BaseColor", new Color(0.6f, 0.6f, 0.6f, 1f));
    var ground = GameObject.CreatePrimitive(PrimitiveType.Plane); ground.hideFlags = HideFlags.DontSave; temps.Add(ground);
    Object.DestroyImmediate(ground.GetComponent<Collider>());
    ground.transform.position = origin; ground.transform.localScale = Vector3.one * 5f;
    ground.GetComponent<MeshRenderer>().sharedMaterial = groundMat;

    var mrGo = NewGo("HMS_CS_MR");
    mrGo.AddComponent<MeshFilter>().sharedMesh = mesh;
    var mr = mrGo.AddComponent<MeshRenderer>(); mr.sharedMaterials = mats.ToArray();
    var mlGo = NewGo("HMS_CS_ML");
    var ml = mlGo.AddComponent<MeshletRenderer>();
    ml.asset = assetN; ml.materials = mats.ToList(); ml.renderInSceneView = false; ml.collectStats = false; ml.batching = false;
    ml.motionVectors = MeshletMotionVectorMode.Off; ml.debugMode = MeshletDebugMode.Lit; ml.lodMode = MeshletLodMode.Off; ml.SyncSubmeshVisibility();

    mrGo.SetActive(true);
    Bounds b = mr.bounds;
    mrGo.SetActive(false);
    Vector3 canopy = b.center + Vector3.up * (b.extents.y * 0.4f);
    float R = b.extents.magnitude;

    Light sun = RenderSettings.sun != null ? RenderSettings.sun
        : Object.FindObjectsByType<Light>(FindObjectsInactive.Exclude).Where(l => l.type == LightType.Directional).OrderByDescending(l => l.intensity).First();
    Vector3 h = new Vector3(sun.transform.forward.x, 0f, sun.transform.forward.z).normalized;

    // 추가 라이트 (SSS): 수관 안의 점 라이트 + 옆에서 비추는 스폿, 둘 다 그림자
    Light NewLight(string name, LightType type, Vector3 pos, Color color, float intensity, float range)
    {
        var g = new GameObject(name) { hideFlags = HideFlags.DontSave }; temps.Add(g);
        g.transform.position = pos;
        var l = g.AddComponent<Light>();
        l.type = type; l.color = color; l.intensity = intensity; l.range = range; l.shadows = LightShadows.Soft;
        g.AddComponent<UniversalAdditionalLightData>();
        g.SetActive(false);
        return l;
    }
    var point = NewLight("HMS_CS_Point", LightType.Point, canopy + Vector3.up * (R * 0.05f), new Color(1f, 0.85f, 0.6f), 40f, R * 1.5f);
    var spot = NewLight("HMS_CS_Spot", LightType.Spot, canopy + Vector3.Cross(Vector3.up, h).normalized * (R * 1.1f) + Vector3.up * (R * 0.3f), new Color(0.6f, 0.8f, 1f), 400f, R * 3f);
    spot.spotAngle = 70f; spot.innerSpotAngle = 50f; spot.transform.LookAt(canopy);

    const int W = 960, H = 540;
    var camGo = new GameObject("HMS_CS_Cam") { hideFlags = HideFlags.DontSave }; temps.Add(camGo);
    var cam = camGo.AddComponent<Camera>();
    cam.enabled = false; cam.clearFlags = CameraClearFlags.SolidColor; cam.backgroundColor = new Color(0.35f, 0.45f, 0.6f);
    cam.fieldOfView = 50f; cam.nearClipPlane = 0.1f; cam.farClipPlane = 200f;
    var acd = camGo.AddComponent<UniversalAdditionalCameraData>();
    acd.renderPostProcessing = false; acd.antialiasing = AntialiasingMode.None; acd.renderShadows = true;
    var tex = new Texture2D(W, H, TextureFormat.RGBA32, false); temps.Add(tex);
    RenderTexture MakeRT(int msaa)
    {
        var r = new RenderTexture(W, H, 24, RenderTextureFormat.ARGB32) { hideFlags = HideFlags.DontSave, antiAliasing = msaa };
        r.Create(); temps.Insert(0, r);
        return r;
    }
    RenderTexture rt1 = MakeRT(1), rt4 = MakeRT(4);
    cam.targetTexture = rt1;

    Color32[] Shot(string name)
    {
        cam.Render(); cam.Render();
        var prev = RenderTexture.active; RenderTexture.active = cam.targetTexture;
        tex.ReadPixels(new Rect(0, 0, W, H), 0, 0); tex.Apply(); RenderTexture.active = prev;
        File.WriteAllBytes(outDir + name + ".png", tex.EncodeToPNG());
        return tex.GetPixels32();
    }
    Color32[] ShotMR(string name, List<Material> m)
    {
        mr.sharedMaterials = m.ToArray();
        mrGo.SetActive(true); mlGo.SetActive(false);
        var px = Shot(name);
        mrGo.SetActive(false);
        return px;
    }
    Color32[] ShotML(string name, MeshletAsset a, List<Material> m, bool registry, MeshletInstancingMode inst = MeshletInstancingMode.Off)
    {
        MeshletShaderRegistry.enabled = registry;
        try
        {
            ml.asset = a; ml.materials = m.ToList(); ml.SyncSubmeshVisibility();
            ml.instancing = inst; ml.gridCount = Vector3Int.one; ml.MarkInstancesDirty(false);
            mrGo.SetActive(false); mlGo.SetActive(true);
            var px = Shot(name);
            mlGo.SetActive(false);
            return px;
        }
        finally { MeshletShaderRegistry.enabled = true; }
    }

    var views = new (string name, Vector3 dir, float dist)[]
    {
        ("front", -h, 1.25f),                                   // 빛을 등진 카메라 (밝은 면)
        ("side", Vector3.Cross(Vector3.up, h).normalized, 1.25f),
        ("back", h, 1.25f),                                     // 빛을 마주 본 카메라 (그늘진 면, 잎 뒷면)
        ("close", (-h + Vector3.Cross(Vector3.up, h).normalized).normalized, 0.45f), // 수관 가까이
    };
    sb.AppendLine();
    sb.AppendLine("== 태양광만 (MeshRenderer 대비) ==");
    foreach (var v in views)
    {
        camGo.transform.position = canopy + (v.dir + Vector3.up * 0.1f).normalized * (R * v.dist);
        camGo.transform.LookAt(canopy);
        var mrPx = ShotMR(v.name + "_MR", mats);
        sb.AppendLine($"{v.name,-6} ML_off   (등록 끔 = 이전)        {Compare(mrPx, ShotML(v.name + "_ML_off", assetN, mats, false))}");
        sb.AppendLine($"{v.name,-6} ML_nocol (등록 켬, 정점 색 없음)  {Compare(mrPx, ShotML(v.name + "_ML_nocol", assetN, mats, true))}");
        var mlPx = ShotML(v.name + "_ML", assetC, mats, true);
        sb.AppendLine($"{v.name,-6} ML       (등록 켬 + 정점 색)      {Compare(mrPx, mlPx)}");
        sb.AppendLine($"{v.name,-6} 원본 에셋 (지금 디스크의 에셋) vs 복사본 {Compare(mlPx, ShotML(v.name + "_ML_asset", asset, mats, true))}");
        var mrNoVao = ShotMR(v.name + "_novao_MR", matsNoVao);
        sb.AppendLine($"{v.name,-6} novao    (_Vertex_Color_AO 0, 정점 색 없는 에셋) {Compare(mrNoVao, ShotML(v.name + "_novao_ML", assetN, matsNoVao, true))}");
        if (v.name == "front" || v.name == "close")
        {
            if (lodAssetC != null)
                sb.AppendLine($"{v.name,-6} lod      (LOD 에셋 복사본, LOD 끔)    {Compare(mrPx, ShotML(v.name + "_lod_ML", lodAssetC, mats, true))}");
            var d = ShotML(v.name + "_direct_ML", assetC, mats, true, MeshletInstancingMode.Direct);
            var ind = ShotML(v.name + "_indirect_ML", assetC, mats, true, MeshletInstancingMode.Indirect);
            sb.AppendLine($"{v.name,-6} 인스턴싱 Direct vs Off  {Compare(mlPx, d)}");
            sb.AppendLine($"{v.name,-6} 인스턴싱 Indirect vs Off {Compare(mlPx, ind)}");
        }
    }

    sb.AppendLine();
    sb.AppendLine("== 추가 라이트 (점 + 스폿, 그림자) — 그래프의 SSS (Emission) ==");
    point.gameObject.SetActive(true); spot.gameObject.SetActive(true);
    foreach (var v in views)
    {
        camGo.transform.position = canopy + (v.dir + Vector3.up * 0.1f).normalized * (R * v.dist);
        camGo.transform.LookAt(canopy);
        var mrPx = ShotMR(v.name + "_sss_MR", mats);
        sb.AppendLine($"{v.name,-6} ML_off   (등록 끔 = 이전)        {Compare(mrPx, ShotML(v.name + "_sss_ML_off", assetN, mats, false))}");
        sb.AppendLine($"{v.name,-6} ML       (등록 켬 + 정점 색)      {Compare(mrPx, ShotML(v.name + "_sss_ML", assetC, mats, true))}");
    }
    point.gameObject.SetActive(false); spot.gameObject.SetActive(false);

    sb.AppendLine();
    sb.AppendLine("== MSAA 4 (알파 투 커버리지) ==");
    cam.targetTexture = rt4;
    foreach (var v in views.Where(x => x.name == "front" || x.name == "close"))
    {
        camGo.transform.position = canopy + (v.dir + Vector3.up * 0.1f).normalized * (R * v.dist);
        camGo.transform.LookAt(canopy);
        var mrPx = ShotMR(v.name + "_msaa4_MR", mats);
        sb.AppendLine($"{v.name,-6} ML_off   (등록 끔 = 이전)        {Compare(mrPx, ShotML(v.name + "_msaa4_ML_off", assetN, mats, false))}");
        sb.AppendLine($"{v.name,-6} ML       (등록 켬 + 정점 색)      {Compare(mrPx, ShotML(v.name + "_msaa4_ML", assetC, mats, true))}");
    }
    cam.targetTexture = rt1;
    sb.AppendLine();
    sb.AppendLine($"failsAfter={MeshShaderNative.failCount} lastError='{MeshShaderNative.LastError}'");
}
catch (Exception e) { sb.AppendLine("EXCEPTION " + e); }
finally
{
    MeshletShaderRegistry.enabled = true;
    ShaderUtil.allowAsyncCompilation = asyncWas;
    for (int i = temps.Count - 1; i >= 0; --i)
        if (temps[i] != null) Object.DestroyImmediate(temps[i]);
}
var scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
sb.AppendLine($"scene dirty {scene.isDirty}");
File.WriteAllText(outDir + "report.txt", sb.ToString());
return sb.ToString();

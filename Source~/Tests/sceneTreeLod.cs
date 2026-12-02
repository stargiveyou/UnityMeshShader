// 열린 씬의 나무 (LODGroup) 로 meshlet LOD 를 메모리에서 만들고 그림을 찍는다 (2026-12-01, unity script eval, EDIT mode).
// 씬 / 에셋은 바꾸지 않는다: 나무는 읽기만, 그리는 것은 멀리 떨어진 임시 DontSave 오브젝트, 만든 LOD 에셋은 저장하지 않음.
//  1) 레벨 고정 컷 (L0 ~ 마지막) — Lit / 와이어
//  2) 거리별: Unity LODGroup 이 고르는 LOD 메시 vs meshlet 자동 컷 (1080p, FOV 60, τ 1 px) — 가까이서 본 형상 + 그 거리의 실제 크기
// 출력: Captures/2026-12-01_scene-tree-lod/tiles/*.png + meta.txt (sceneTreeLod.py 가 합성)
using UnityEngine;
using UnityEditor;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using HuskyLibs.Rendering.MeshShader;
using HuskyLibs.Rendering.MeshShader.Editor;
using System.Text;
using System.Linq;
using System.IO;
using System.Collections.Generic;
using System.Diagnostics;

string outDir = "D:/HuskyProject/Unity/URPGraphicsRenderingFeatures/Captures/2026-12-01_scene-tree-lod/";
Directory.CreateDirectory(outDir + "tiles/");
var meta = new StringBuilder();
var group = Object.FindObjectsByType<LODGroup>(FindObjectsInactive.Exclude).FirstOrDefault(g => g.name.Contains("tree"));
if (group == null) return "씬에 나무 LODGroup 없음";
var lodsU = group.GetLODs();
var r0 = lodsU[0].renderers[0] as MeshRenderer;
var mesh0 = r0.GetComponent<MeshFilter>().sharedMesh;
Vector3 scale0 = r0.transform.lossyScale;
meta.AppendLine($"tree\t{group.transform.root.name}/{group.name}\tLOD0 mesh {mesh0.name} ({AssetDatabase.GetAssetPath(mesh0)}) scale {scale0}");

// ---- meshlet LOD 빌드 (메모리, 저장 안 함). 설정 = 기존 LOD 에셋과 같게 ----
var existing = AssetDatabase.FindAssets("t:MeshletAsset").Select(g => AssetDatabase.LoadAssetAtPath<MeshletAsset>(AssetDatabase.GUIDToAssetPath(g)))
    .FirstOrDefault(a => a != null && a.hasLod && a.sourceMesh == mesh0);
var settings = existing != null ? existing.settings.Clone() : new MeshletBuildSettings();
settings.lod = (existing != null ? existing.settings.lod : new MeshletLodSettings()).Clone();
settings.lod.enabled = true;
var sw = Stopwatch.StartNew();
var asset = ScriptableObject.CreateInstance<MeshletAsset>();
asset.hideFlags = HideFlags.DontSave;
asset.name = mesh0.name + "_SceneLOD";
asset.sourceMesh = mesh0;
asset.settings = settings;
asset.SetData(MeshletLodBuilder.Build(mesh0, settings));
long buildMs = sw.ElapsedMilliseconds;
bool same = existing != null && existing.meshletCount == asset.meshletCount && existing.vertices.Length == asset.vertices.Length &&
            existing.lods.Select(l => l.selfError).SequenceEqual(asset.lods.Select(l => l.selfError));
meta.AppendLine($"build\t{buildMs} ms\tlevels {asset.lodLevelCount}\tmeshlets {asset.meshletCount}\texisting {(existing ? existing.name : "-")} same={same}");
meta.AppendLine("lodinfo\t" + asset.lodInfo.Replace("\n", "|"));

int M = asset.meshletCount;
long LevelTris(int level, out int n)
{
    long t = 0; n = 0;
    for (int m = 0; m < M; m++)
    {
        int lv = asset.LodLevelOf(m);
        if (lv == level || (lv < level && asset.lods[m].parentError >= 3e38f)) { t += asset.meshlets[m].triangleCount; n++; }
    }
    return t;
}

const int S = 1080;           // RT 높이 = LOD 기준 화면 높이 (1080p)
const float FovLod = 60f, Tau = 1f;
Vector3 O = new Vector3(6000f, 300f, 6000f);
var temps = new List<Object>();
string result = "ok";
try
{
    var rt = new RenderTexture(S, S, 24, RenderTextureFormat.ARGB32) { antiAliasing = 1, hideFlags = HideFlags.DontSave };
    rt.Create();
    temps.Add(rt);
    var camGo = new GameObject("scenetreelod_cam") { hideFlags = HideFlags.DontSave };
    temps.Add(camGo);
    var cam = camGo.AddComponent<Camera>();
    cam.enabled = false; cam.targetTexture = rt;
    cam.clearFlags = CameraClearFlags.SolidColor; cam.backgroundColor = new Color(0.33f, 0.42f, 0.52f);
    var acd = camGo.AddComponent<UniversalAdditionalCameraData>();
    acd.renderPostProcessing = false; acd.antialiasing = AntialiasingMode.None; acd.renderShadows = true;
    var tex = new Texture2D(S, S, TextureFormat.RGBA32, false);
    temps.Add(tex);
    var groundMat = new Material(Shader.Find("Universal Render Pipeline/Lit")) { hideFlags = HideFlags.DontSave };
    groundMat.SetColor("_BaseColor", new Color(0.42f, 0.45f, 0.36f));
    temps.Add(groundMat);
    var ground = GameObject.CreatePrimitive(PrimitiveType.Plane);
    ground.hideFlags = HideFlags.DontSave; temps.Add(ground);
    Object.DestroyImmediate(ground.GetComponent<Collider>());
    ground.transform.position = O; ground.transform.localScale = Vector3.one * 200f;
    ground.GetComponent<MeshRenderer>().sharedMaterial = groundMat;

    // meshlet 나무 (씬 나무와 같은 스케일 / 머티리얼)
    var go = new GameObject("scenetreelod_meshlet") { hideFlags = HideFlags.DontSave };
    temps.Add(go);
    go.SetActive(false);
    go.transform.position = O;
    go.transform.localScale = scale0;
    var mr = go.AddComponent<MeshletRenderer>();
    mr.asset = asset; mr.materials = r0.sharedMaterials.ToList();
    mr.renderInSceneView = false; mr.collectStats = false; mr.motionVectors = MeshletMotionVectorMode.Off; mr.batching = false;
    mr.shadowCasting = ShadowCastingMode.On; mr.receiveShadows = true; mr.lodMode = MeshletLodMode.Auto; mr.lodPixelError = Tau;
mr.frustumCulling = false; mr.coneCulling = false; // 고정한 먼 카메라의 평면 / 콘으로 가까운 그림이 잘리지 않게 (컷만 고정)
    mr.SyncSubmeshVisibility();
    // Unity LOD 메시 (일반 MeshRenderer) — 레벨마다 하나
    var uGos = new List<GameObject>();
    for (int i = 0; i < lodsU.Length; i++)
    {
        var src = lodsU[i].renderers[0] as MeshRenderer;
        var u = new GameObject("scenetreelod_unity" + i) { hideFlags = HideFlags.DontSave };
        temps.Add(u);
        u.SetActive(false);
        u.transform.position = O; u.transform.localScale = src.transform.lossyScale;
        u.AddComponent<MeshFilter>().sharedMesh = src.GetComponent<MeshFilter>().sharedMesh;
        var ur = u.AddComponent<MeshRenderer>();
        ur.sharedMaterials = src.sharedMaterials;
        uGos.Add(u);
        meta.AppendLine($"unitylod\t{i}\t{src.GetComponent<MeshFilter>().sharedMesh.name}\ttris {src.GetComponent<MeshFilter>().sharedMesh.triangles.Length / 3}\theight {lodsU[i].screenRelativeTransitionHeight:G4}");
    }
    Vector3 center = O + Vector3.Scale(mesh0.bounds.center, scale0); // 원본 메시 바운드 (회전 없이 O 에 둠)
    float radius = Vector3.Scale(mesh0.bounds.extents, scale0).magnitude;
    Vector3 viewDir = new Vector3(0.55f, 0.28f, -1f).normalized;

    void Save(string file)
    {
        cam.Render(); cam.Render();
        var prev = RenderTexture.active;
        RenderTexture.active = rt;
        tex.ReadPixels(new Rect(0, 0, S, S), 0, 0);
        tex.Apply();
        RenderTexture.active = prev;
        File.WriteAllBytes(outDir + "tiles/" + file + ".png", tex.EncodeToPNG());
    }
    void CloseUp()
    {
        cam.fieldOfView = 34f;
        float d = radius / Mathf.Sin(17f * Mathf.Deg2Rad) * 1.02f;
        camGo.transform.position = center + viewDir * d;
        camGo.transform.LookAt(center);
        cam.nearClipPlane = 0.1f; cam.farClipPlane = d * 3f;
    }

    // 1) 레벨 고정
    go.SetActive(true);
    CloseUp();
    for (int lv = 0; lv < asset.lodLevelCount; lv++)
    {
        mr.lodForceLevel = lv;
        long t = LevelTris(lv, out int n);
        meta.AppendLine($"level\t{lv}\t{n}\t{t}");
        mr.debugMode = MeshletDebugMode.Lit; mr.wireframe = false;
        Save($"level{lv}_lit");
        mr.debugMode = MeshletDebugMode.LodLevel; mr.wireframe = true;
        Save($"level{lv}_wire");
    }
    mr.lodForceLevel = -1; mr.wireframe = false;
    go.SetActive(false);

    // 2) 거리별
    float projScale = S * 0.5f / Mathf.Tan(FovLod * 0.5f * Mathf.Deg2Rad) / Tau;
    float lodBias = QualitySettings.lodBias;
    float size = group.size * Mathf.Max(group.transform.lossyScale.x, Mathf.Max(group.transform.lossyScale.y, group.transform.lossyScale.z));
    meta.AppendLine($"unity\tlodBias {lodBias}\tsize {size:G4}\tfadeMode {group.fadeMode}");
    foreach (float dist in new[] { 10f, 20f, 40f, 80f, 160f, 320f, 640f })
    {
        Vector3 camPos = center + viewDir * dist;
        // Unity LODGroup 선택: 화면 상대 높이 = size / (2·거리·tan(fov/2)) × lodBias
        float rel = size / (2f * dist * Mathf.Tan(FovLod * 0.5f * Mathf.Deg2Rad)) * lodBias;
        int ui = -1;
        for (int i = 0; i < lodsU.Length; i++) if (rel >= lodsU[i].screenRelativeTransitionHeight) { ui = i; break; }
        // meshlet 컷 (CPU, GPU 와 같은 식) — 삼각형 수
        Vector3 camObj = go.transform.InverseTransformPoint(camPos);
        float sc = scale0.x;
        int cn = 0; long ct = 0;
        var levelHist = new int[asset.lodLevelCount];
        for (int m = 0; m < M; m++)
        {
            var l = asset.lods[m];
            if (MeshletLodValidator.ProjectedError(l.selfCenter, l.selfRadius, l.selfError, camObj, 0.1f / sc, projScale) > 1f) continue;
            if (MeshletLodValidator.ProjectedError(l.parentCenter, l.parentRadius, l.parentError, camObj, 0.1f / sc, projScale) <= 1f) continue;
            cn++; ct += asset.meshlets[m].triangleCount; levelHist[asset.LodLevelOf(m)] += (int)asset.meshlets[m].triangleCount;
        }
        meta.AppendLine($"dist\t{dist}\t{rel:0.0000}\t{ui}\t{(ui >= 0 ? (lodsU[ui].renderers[0] as MeshRenderer).GetComponent<MeshFilter>().sharedMesh.triangles.Length / 3 : 0)}\t{cn}\t{ct}\t{string.Join(",", levelHist)}");

        // (a) 그 거리의 실제 크기 — FOV 60, 1080 높이
        cam.fieldOfView = FovLod;
        camGo.transform.position = camPos; camGo.transform.LookAt(center);
        cam.nearClipPlane = 0.1f; cam.farClipPlane = dist * 3f + 50f;
        for (int i = 0; i < uGos.Count; i++) uGos[i].SetActive(i == ui);
        Save($"d{dist}_unity_far");
        foreach (var u in uGos) u.SetActive(false);
        go.SetActive(true);
        mr.debugMode = MeshletDebugMode.Lit;
        mr.freezeCulling = false; mr.ClearFrozenCulling();
        mr.freezeCulling = true;
        Save($"d{dist}_meshlet_far");   // 이 카메라로 컷 고정
        // (b) 가까이서 본 형상 (컷은 고정된 거리의 것)
        CloseUp();
        Save($"d{dist}_meshlet_close");
        mr.debugMode = MeshletDebugMode.LodLevel;
        Save($"d{dist}_meshlet_closelevel");
        mr.freezeCulling = false; mr.ClearFrozenCulling();
        go.SetActive(false);
        for (int i = 0; i < uGos.Count; i++) uGos[i].SetActive(i == ui);
        Save($"d{dist}_unity_close");
        foreach (var u in uGos) u.SetActive(false);
    }
    meta.AppendLine($"fails\t{MeshShaderNative.failCount}");
}
catch (System.Exception e) { result = "EXCEPTION " + e; meta.AppendLine(result); }
finally
{
    for (int i = temps.Count - 1; i >= 0; --i)
        if (temps[i]) Object.DestroyImmediate(temps[i]);
    Object.DestroyImmediate(asset);
}
File.WriteAllText(outDir + "meta.txt", meta.ToString());
return result + "\n" + meta.ToString().Substring(0, System.Math.Min(1500, meta.Length));

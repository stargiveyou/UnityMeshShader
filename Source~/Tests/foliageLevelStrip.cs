// 잎 면적 보존 (2026-11-27): CherryTree LOD 고정 레벨별 모습 — 면적 보존 끔 (메모리 빌드, 저장 안 함) vs 저장된 에셋 (Auto).
// 편집 모드 오프스크린: 카메라 2.6 R, Lit, 레벨 0 / 2 / 3 / 4 / 5 / 6 / 8 → 두 줄 PNG (%TEMP%/hms-lod/foliage_levels.png)
using UnityEngine;
using UnityEditor;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using HuskyLibs.Rendering.MeshShader;
using HuskyLibs.Rendering.MeshShader.Editor;
using System.Collections.Generic;
using System.Linq;

var temps = new List<Object>();
string outPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "hms-lod", "foliage_levels.png");
string result = "";
bool asyncWas = ShaderUtil.allowAsyncCompilation;
ShaderUtil.allowAsyncCompilation = false;
try
{
    var saved = AssetDatabase.LoadAssetAtPath<MeshletAsset>(MeshShaderPaths.Meshlets + "/LOD/CherryTree_01_LOD0_Meshlets_LOD.asset");
    var settings = saved.settings.Clone();
    settings.lod.areaPreservation = MeshletLodAreaPreservation.Off;
    var off = ScriptableObject.CreateInstance<MeshletAsset>();
    off.hideFlags = HideFlags.DontSave; off.name = "CherryTree_LOD_areaOff"; off.sourceMesh = saved.sourceMesh; off.settings = settings;
    off.SetData(MeshletLodBuilder.Build(saved.sourceMesh, settings));
    temps.Add(off);
    var mats = new List<Material>();
    var model = AssetDatabase.LoadAssetAtPath<GameObject>(AssetDatabase.GetAssetPath(saved.sourceMesh));
    foreach (var mf in model.GetComponentsInChildren<MeshFilter>(true)) if (mf.sharedMesh == saved.sourceMesh) { mats.AddRange(mf.GetComponent<MeshRenderer>().sharedMaterials); break; }

    const int T = 360;
    int[] levels = { 0, 2, 3, 4, 5, 6, 8 };
    var rt = new RenderTexture(T, T, 24, RenderTextureFormat.ARGB32) { hideFlags = HideFlags.DontSave, antiAliasing = 4 };
    rt.Create();
    temps.Insert(0, rt);
    var camGo = new GameObject("HMS_FoliageStripCam") { hideFlags = HideFlags.DontSave };
    temps.Add(camGo);
    var cam = camGo.AddComponent<Camera>();
    cam.enabled = false; cam.targetTexture = rt; cam.fieldOfView = 40f; cam.clearFlags = CameraClearFlags.SolidColor; cam.backgroundColor = new Color(0.42f, 0.45f, 0.36f);
    var acd = camGo.AddComponent<UniversalAdditionalCameraData>();
    acd.renderPostProcessing = false; acd.renderShadows = false;
    Vector3 origin = new Vector3(9000f, 300f, 9000f);
    Vector3 center = origin + off.localBounds.center; // 원래 바운드 중심 (면적 보존 바운드는 위로 커짐)
    float R = off.localBounds.extents.magnitude;
    cam.nearClipPlane = R * 0.05f; cam.farClipPlane = R * 20f;
    camGo.transform.position = center + new Vector3(0.3f, 0.25f, -1f).normalized * (R * 2.6f);
    camGo.transform.LookAt(center);
    var go = new GameObject("HMS_FoliageStrip") { hideFlags = HideFlags.DontSave };
    temps.Add(go);
    go.SetActive(false);
    go.transform.position = origin;
    var r = go.AddComponent<MeshletRenderer>();
    r.materials = mats; r.renderInSceneView = false; r.collectStats = false; r.motionVectors = MeshletMotionVectorMode.Off;
    r.shadowCasting = ShadowCastingMode.Off; r.shadowProxyCaster = false; r.debugMode = MeshletDebugMode.Lit; r.lodMode = MeshletLodMode.Auto;
    var strip = new Texture2D(T * levels.Length, T * 2, TextureFormat.RGBA32, false);
    var tile = new Texture2D(T, T, TextureFormat.RGBA32, false);
    temps.Add(strip); temps.Add(tile);
    MeshletAsset[] rows = { off, saved };
    for (int row = 0; row < 2; row++)
    {
        go.SetActive(false);
        r.asset = rows[row];
        r.SyncSubmeshVisibility();
        go.SetActive(true);
        for (int i = 0; i < levels.Length; i++)
        {
            r.lodForceLevel = levels[i];
            cam.Render(); cam.Render();
            var prev = RenderTexture.active; RenderTexture.active = rt;
            tile.ReadPixels(new Rect(0, 0, T, T), 0, 0); tile.Apply(); RenderTexture.active = prev;
            strip.SetPixels(i * T, (1 - row) * T, T, T, tile.GetPixels());
        }
    }
    strip.Apply();
    System.IO.File.WriteAllBytes(outPath, strip.EncodeToPNG());
    result = $"saved {outPath} (top = area preservation off, bottom = Auto; levels {string.Join(",", levels)}) fails={MeshShaderNative.failCount}";
}
finally
{
    ShaderUtil.allowAsyncCompilation = asyncWas;
    for (int i = temps.Count - 1; i >= 0; --i) if (temps[i] != null) Object.DestroyImmediate(temps[i]);
}
return result;

// 인스턴싱 벤치마크 검증 (2026-11-30): BenchBrgRenderer 의 Mesh LOD 레벨 선택식 (GRD InstanceCuller.ComputeMeshLODLevel 을 옮긴 것) 이
// Unity 엔진 (MeshRenderer, C++ CalculateMeshLod) 이 실제로 고르는 레벨과 같은지 본다.
// 방법: MeshLodUtility.GenerateMeshLods 로 만든 메시 복사본을 MeshRenderer 하나로 거리별로 그려 (cam.Render, 1920x1080, FOV 60)
//       자동 선택 화면 == forceMeshLod = k 화면인 k 를 찾고, 같은 입력으로 계산한 식의 레벨과 비교한다. 임시 DontSave 오브젝트만 쓴다.
using UnityEngine;
using UnityEditor;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using HuskyLibs.Rendering.MeshShader;
using MeshShaderPaths = HuskyLibs.Rendering.MeshShader.Editor.MeshShaderPaths;
using MeshletEditorUtility = HuskyLibs.Rendering.MeshShader.Editor.MeshletEditorUtility;
using System;
using System.Linq;
using System.Text;
using System.Collections.Generic;
using Object = UnityEngine.Object;

var sb = new StringBuilder();
var temps = new List<Object>();
const int W = 1920, H = 1080;
try
{
    var gateAsset = AssetDatabase.LoadAssetAtPath<MeshletAsset>(MeshShaderPaths.Meshlets + "/Gate_400_01_LOD0_Meshlets.asset");
    var gateMats = MeshletEditorUtility.FindSourceMaterials(gateAsset, null, out _);
    var sphere = Resources.GetBuiltinResource<Mesh>("New-Sphere.fbx");
    var rt = new RenderTexture(W, H, 24, RenderTextureFormat.ARGB32) { hideFlags = HideFlags.DontSave }; rt.Create(); temps.Add(rt);
    var camGo = new GameObject("HMS_LodSel_Cam") { hideFlags = HideFlags.DontSave }; temps.Add(camGo);
    var cam = camGo.AddComponent<Camera>();
    cam.enabled = false; cam.targetTexture = rt; cam.fieldOfView = 60f; cam.nearClipPlane = 0.1f; cam.farClipPlane = 10000f;
    cam.clearFlags = CameraClearFlags.SolidColor; cam.backgroundColor = Color.black;
    var acd = camGo.AddComponent<UniversalAdditionalCameraData>(); acd.renderPostProcessing = false; acd.antialiasing = AntialiasingMode.None; acd.renderShadows = false;
    var tex = new Texture2D(W, H, TextureFormat.RGB24, false) { hideFlags = HideFlags.DontSave }; temps.Add(tex);
    byte[] Shot()
    {
        cam.Render();
        var prev = RenderTexture.active; RenderTexture.active = rt;
        tex.ReadPixels(new Rect(0, 0, W, H), 0, 0); tex.Apply();
        RenderTexture.active = prev;
        return tex.GetRawTextureData();
    }
    sb.AppendLine($"meshLodThreshold {QualitySettings.meshLodThreshold}");
    foreach (var (src, mats, scale) in new[] { (gateAsset.sourceMesh, gateMats, 0.01f), (sphere, new[] { gateMats[1] }, 1f) })
    {
        var m = Object.Instantiate(src); m.hideFlags = HideFlags.DontSave; temps.Add(m);
        MeshLodUtility.GenerateMeshLods(m, 16);
        var go = new GameObject("HMS_LodSel_Obj") { hideFlags = HideFlags.DontSave }; temps.Add(go);
        go.transform.position = new Vector3(20000f, 0f, 20000f);
        go.transform.localScale = Vector3.one * scale;
        go.AddComponent<MeshFilter>().sharedMesh = m;
        var mr = go.AddComponent<MeshRenderer>(); mr.sharedMaterials = mats.Take(m.subMeshCount).ToArray();
        var curve = m.lodSelectionCurve;
        Bounds wb = mr.bounds;
        float diameterSqr = Mathf.Max(wb.extents.sqrMagnitude, 1e-5f) * 4f;
        sb.AppendLine($"{src.name}: levels {m.lodCount}, slope {curve.lodSlope:0.###} bias {curve.lodBias:0.###}, world diameter {Mathf.Sqrt(diameterSqr):0.00}");
        int agree = 0, total = 0;
        foreach (float px in new[] { 400f, 200f, 100f, 60f, 40f, 25f, 15f, 10f, 7f, 5f, 3f, 2f })
        {
            // 화면 지름 px 가 되는 거리 (diameter / (거리 × 2tan30 / H) = px)
            float metric = 2f * Mathf.Tan(30f * Mathf.Deg2Rad);
            float dist = Mathf.Sqrt(diameterSqr) * H / (px * metric);
            cam.transform.position = wb.center + new Vector3(0.3f, 0.2f, -1f).normalized * dist;
            cam.transform.LookAt(wb.center);
            // BenchBrgRenderer 와 같은 식
            float lodConstant = QualitySettings.meshLodThreshold * metric / H;
            float camSqr = (wb.center - cam.transform.position).sqrMagnitude * lodConstant * lodConstant;
            float level = Mathf.Log(Mathf.Sqrt(camSqr / diameterSqr), 2f) * curve.lodSlope + curve.lodBias;
            int formula = (int)Mathf.Floor(Mathf.Clamp(Mathf.Max(level, 0f), 0f, m.lodCount - 1));
            mr.forceMeshLod = -1;
            Shot(); var auto = Shot();
            var matches = new List<int>();
            for (int k = 0; k < m.lodCount; k++)
            {
                mr.forceMeshLod = (short)k;
                Shot(); var img = Shot();
                if (img.SequenceEqual(auto)) matches.Add(k);
            }
            mr.forceMeshLod = -1;
            bool ok = matches.Contains(formula);
            total++; if (ok) agree++;
            sb.AppendLine($"   {px,5:0} px (dist {dist,8:0.0} m): formula L{formula} ({level:0.00}) | engine auto == forced {(matches.Count > 0 ? string.Join("/", matches.Select(x => "L" + x)) : "none")} {(ok ? "OK" : "DIFF")}");
        }
        sb.AppendLine($"   agree {agree}/{total}");
        Object.DestroyImmediate(go); temps.Remove(go);
    }
}
catch (Exception e) { sb.AppendLine("EXCEPTION " + e); }
finally { for (int i = temps.Count - 1; i >= 0; --i) if (temps[i]) Object.DestroyImmediate(temps[i]); }
return sb.ToString();

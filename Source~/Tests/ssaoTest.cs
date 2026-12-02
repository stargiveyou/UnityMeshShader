// SSAO 프리패스 검증 (2026-11-27, 편집 모드 오프스크린): URP Lit 땅 (MeshRenderer) 위에 Gate + CherryTree (FBX 기본 URP Lit 머티리얼).
//   MR      = 둘 다 MeshRenderer (URP 기준)
//   ML      = 둘 다 meshlet, SSAO 프리패스 켬 / prepassOff = 끔 (이전 동작)
//   *_noAO  = 렌더러의 SSAO 기능을 잠시 끔 → AO 비율 = (AO 켬) / (AO 끔)
//   id      = 서브메시 ID 대신 오브젝트 ID (땅 빨강 / Gate 초록 / 나무 파랑)
// MSAA 1 (깊이 프라이밍 → 첨부에 쓰고 다시 복사) / MSAA 4 (프라이밍 없음 → 깊이 포맷 _CameraDepthTexture 에 직접) 두 경로.
// 출력: %TEMP%/hms-ssao/*.png + stats.txt (분석 ssaoTest.py)
using UnityEngine;
using UnityEditor;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using HuskyLibs.Rendering.MeshShader;
using MeshShaderPaths = HuskyLibs.Rendering.MeshShader.Editor.MeshShaderPaths;
using System.IO;
using System.Linq;
using System.Text;
using System.Collections.Generic;

string outDir = Path.Combine(Path.GetTempPath(), "hms-ssao") + "/";
Directory.CreateDirectory(outDir);
var sb = new StringBuilder();
var temps = new List<Object>();
bool asyncWas = ShaderUtil.allowAsyncCompilation;
ShaderUtil.allowAsyncCompilation = false;
ScriptableRendererFeature ssao = null;
bool ssaoWas = false;

const string k_IdShader = @"
Shader ""Hidden/HMS/SsaoTestId""
{
    Properties { _BaseMap (""Base"", 2D) = ""white"" {} _Cutoff (""Cutoff"", Float) = 0.5 _IdColor (""Id"", Color) = (1,1,1,1) }
    SubShader
    {
        Tags { ""RenderPipeline""=""UniversalPipeline"" ""Queue""=""AlphaTest"" }
        HLSLINCLUDE
        #include ""Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl""
        TEXTURE2D(_BaseMap); SAMPLER(sampler_BaseMap);
        CBUFFER_START(UnityPerMaterial)
        float4 _BaseMap_ST; float _Cutoff; float4 _IdColor;
        CBUFFER_END
        struct A { float4 positionOS : POSITION; float2 uv : TEXCOORD0; };
        struct V { float4 positionCS : SV_POSITION; float2 uv : TEXCOORD0; };
        V vert(A i) { V o; o.positionCS = TransformObjectToHClip(i.positionOS.xyz); o.uv = TRANSFORM_TEX(i.uv, _BaseMap); return o; }
        half4 frag(V i) : SV_Target { clip(SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, i.uv).a - _Cutoff); return _IdColor; }
        ENDHLSL
        Pass { Name ""ForwardLit"" Tags { ""LightMode""=""UniversalForward"" } Cull Off HLSLPROGRAM
               #pragma vertex vert
               #pragma fragment frag
               ENDHLSL }
        Pass { Name ""DepthOnly"" Tags { ""LightMode""=""DepthOnly"" } Cull Off ColorMask R HLSLPROGRAM
               #pragma vertex vert
               #pragma fragment frag
               ENDHLSL }
        Pass { Name ""DepthNormals"" Tags { ""LightMode""=""DepthNormals"" } Cull Off HLSLPROGRAM
               #pragma vertex vert
               #pragma fragment frag
               ENDHLSL }
    }
}";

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
    var urp = GraphicsSettings.currentRenderPipeline as UniversalRenderPipelineAsset;
    var rendererData = urp.rendererDataList[0] as UniversalRendererData;
    ssao = rendererData.rendererFeatures.FirstOrDefault(f => f != null && f.GetType().Name.Contains("ScreenSpaceAmbientOcclusion"));
    ssaoWas = ssao != null && ssao.isActive;
    sb.AppendLine($"renderer {rendererData.name} depthPriming {rendererData.depthPrimingMode} SSAO {ssaoWas} DLL {MeshShaderNative.dllName} supportsDepthNormals {MeshShaderNative.supportsDepthNormals}");

    var idShader = ShaderUtil.CreateShaderAsset(k_IdShader, true); idShader.hideFlags = HideFlags.DontSave; temps.Add(idShader);
    Material IdMat(Material src, Color c)
    {
        var m = new Material(idShader) { hideFlags = HideFlags.DontSave };
        if (src != null && src.HasProperty("_BaseMap")) { m.SetTexture("_BaseMap", src.GetTexture("_BaseMap")); m.SetTextureScale("_BaseMap", src.GetTextureScale("_BaseMap")); m.SetTextureOffset("_BaseMap", src.GetTextureOffset("_BaseMap")); }
        bool clip = src != null && (src.IsKeywordEnabled("_ALPHATEST_ON") || (src.HasProperty("_AlphaClip") && src.GetFloat("_AlphaClip") > 0.5f));
        m.SetFloat("_Cutoff", clip ? (src.HasProperty("_Cutoff") ? src.GetFloat("_Cutoff") : 0.5f) : -1f);
        m.SetColor("_IdColor", c);
        temps.Add(m);
        return m;
    }

    Vector3 origin = new Vector3(4000f, 300f, 4000f);
    var groundMat = new Material(Shader.Find("Universal Render Pipeline/Lit")) { hideFlags = HideFlags.DontSave };
    groundMat.SetColor("_BaseColor", new Color(0.7f, 0.7f, 0.7f, 1f));
    temps.Add(groundMat);
    var ground = GameObject.CreatePrimitive(PrimitiveType.Plane);
    ground.hideFlags = HideFlags.DontSave; temps.Add(ground);
    Object.DestroyImmediate(ground.GetComponent<Collider>());
    ground.transform.position = origin;
    ground.transform.localScale = Vector3.one * 6f;
    var groundRenderer = ground.GetComponent<MeshRenderer>();
    groundRenderer.sharedMaterial = groundMat;

    (GameObject mr, GameObject ml, MeshRenderer mrr, Material[] mats, Material[] ids) Make(string assetName, Vector3 pos, float yaw, Color id)
    {
        var asset = AssetDatabase.LoadAssetAtPath<MeshletAsset>($"{MeshShaderPaths.Meshlets}/{assetName}.asset");
        var mats = FindMaterials(asset.sourceMesh);
        float R0 = asset.localBounds.extents.magnitude;
        float scale = R0 > 20f ? 6f / R0 : 1f;
        var rot = Quaternion.Euler(0f, yaw, 0f);
        var a = new GameObject("HMS_SSAO_MR_" + assetName) { hideFlags = HideFlags.DontSave };
        temps.Add(a);
        a.transform.SetPositionAndRotation(pos, rot);
        a.transform.localScale = Vector3.one * scale;
        a.AddComponent<MeshFilter>().sharedMesh = asset.sourceMesh;
        var mrr = a.AddComponent<MeshRenderer>();
        mrr.sharedMaterials = mats.ToArray();
        var b = new GameObject("HMS_SSAO_ML_" + assetName) { hideFlags = HideFlags.DontSave };
        temps.Add(b);
        b.SetActive(false);
        b.transform.SetPositionAndRotation(pos, rot);
        b.transform.localScale = Vector3.one * scale;
        var r = b.AddComponent<MeshletRenderer>();
        r.asset = asset; r.materials = mats; r.debugMode = MeshletDebugMode.Lit; r.batching = false; r.lodMode = MeshletLodMode.Off;
        r.renderInSceneView = false; r.collectStats = false; r.motionVectors = MeshletMotionVectorMode.Off;
        r.SyncSubmeshVisibility();
        return (a, b, mrr, mats.ToArray(), mats.Select(m => IdMat(m, id)).ToArray());
    }
    var gate = Make("Gate_400_01_LOD0_Meshlets", origin, 20f, Color.green);
    var tree = Make("CherryTree_01_LOD0_Meshlets", origin + new Vector3(6.5f, 0f, 2.5f), 0f, Color.blue);
    var groundId = IdMat(null, Color.red);

    const int W = 1280, H = 720;
    var camGo = new GameObject("HMS_SSAO_Cam") { hideFlags = HideFlags.DontSave };
    temps.Add(camGo);
    var cam = camGo.AddComponent<Camera>();
    cam.enabled = false; cam.clearFlags = CameraClearFlags.SolidColor; cam.backgroundColor = new Color(0.35f, 0.45f, 0.6f);
    cam.fieldOfView = 50f; cam.nearClipPlane = 0.1f; cam.farClipPlane = 300f;
    var acd = camGo.AddComponent<UniversalAdditionalCameraData>();
    acd.renderPostProcessing = false; acd.antialiasing = AntialiasingMode.None; acd.renderShadows = true;
    Vector3 focus = origin + new Vector3(3f, 1.5f, 1f);
    camGo.transform.position = focus + new Vector3(-6f, 4.5f, -11f);
    camGo.transform.LookAt(focus);
    var tex = new Texture2D(W, H, TextureFormat.RGBA32, false);
    temps.Add(tex);

    void Use(bool meshlet, bool idView)
    {
        foreach (var o in new[] { gate, tree })
        {
            o.mr.SetActive(!meshlet || idView);
            o.ml.SetActive(meshlet && !idView);
            o.mrr.sharedMaterials = idView ? o.ids : o.mats;
        }
        groundRenderer.sharedMaterial = idView ? groundId : groundMat;
    }
    foreach (int msaa in new[] { 1, 4 })
    {
        var rt = new RenderTexture(W, H, 24, RenderTextureFormat.ARGB32) { hideFlags = HideFlags.DontSave, antiAliasing = msaa };
        rt.Create();
        cam.targetTexture = rt;
        void Shot(string name, bool ao = true)
        {
            if (ssao != null) ssao.SetActive(ao && ssaoWas);
            cam.Render(); cam.Render();
            if (ssao != null) ssao.SetActive(ssaoWas);
            var prev = RenderTexture.active; RenderTexture.active = rt;
            tex.ReadPixels(new Rect(0, 0, W, H), 0, 0); tex.Apply(); RenderTexture.active = prev;
            File.WriteAllBytes(outDir + $"msaa{msaa}_{name}.png", tex.EncodeToPNG());
        }
        Use(false, true); Shot("id");
        Use(false, false); Shot("MR"); Shot("MR_noAO", false);
        Use(true, false); Shot("ML"); Shot("ML_noAO", false);
        var ml = tree.ml.GetComponent<MeshletRenderer>();
        sb.AppendLine($"msaa {msaa}: ssaoStatus tree '{ml.ssaoStatus}' gate '{gate.ml.GetComponent<MeshletRenderer>().ssaoStatus}'");
        MeshletSsao.enabled = false;
        try { Shot("ML_prepassOff"); }
        finally { MeshletSsao.enabled = true; }
        cam.targetTexture = null;
        Object.DestroyImmediate(rt);
    }
    sb.AppendLine($"fails={MeshShaderNative.failCount} lastError='{MeshShaderNative.LastError}'");
}
catch (System.Exception e) { sb.AppendLine("EXCEPTION " + e); }
finally
{
    ShaderUtil.allowAsyncCompilation = asyncWas;
    if (ssao != null) ssao.SetActive(ssaoWas);
    MeshletSsao.enabled = true;
    for (int i = temps.Count - 1; i >= 0; --i)
        if (temps[i] != null) Object.DestroyImmediate(temps[i]);
}
var scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
sb.AppendLine($"scene dirty {scene.isDirty}, SSAO restored {(ssao ? ssao.isActive.ToString() : "-")}");
File.WriteAllText(outDir + "stats.txt", sb.ToString());
return sb.ToString();

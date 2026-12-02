// 잎 그림자 진단 (2026-11-27): CherryTree MeshRenderer (VegetationSSS 그래프) vs MeshletRenderer, 편집 모드 오프스크린.
// 임시 DontSave 오브젝트 (4000, 300, 4000), 씬 태양광, 같은 스케일 1.3. 뷰 3 개 (빛 등지고 / 옆 / 빛 마주 봄), 수관 중심을 본다.
//   id_MR      : 서브메시 ID (잎 마스크)
//   att_*      : 메인 라이트 그림자 감쇠만 — MR = URP GetMainLight().shadowAttenuation 디버그 셰이더 (캐스터 = 원래 머티리얼 ShadowsOnly),
//                ML = MainLightShadow 디버그 뷰, cross = ML 캐스터 (ShadowsOnly) + URP 수신 디버그 셰이더
//   lit_*      : Lit 화면. MR 변형 = 잎 머티리얼 복사본 _Vertex_Color_AO 0 / _MaskMap R = 1 (그래프 스무스니스 = _Smoothness × MaskMap.R),
//                noSSAO = 렌더러의 SSAO 기능을 잠시 끔, noShadow = 카메라 renderShadows 끔
// 디버그 셰이더는 DepthOnly / DepthNormals 패스가 있어야 한다 (PC_High = Depth Priming Forced → 프리패스에 없으면 ZTest Equal 로 안 보임).
// 출력: %TEMP%/hms-leafshadow/*.png + stats.txt (분석 leafShadowDiag.py)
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

string outDir = Path.Combine(Path.GetTempPath(), "hms-leafshadow") + "/";
Directory.CreateDirectory(outDir);
var sb = new StringBuilder();
var temps = new List<Object>();
bool asyncWas = ShaderUtil.allowAsyncCompilation;
ShaderUtil.allowAsyncCompilation = false;
ScriptableRendererFeature ssao = null;
bool ssaoWas = false;

const string k_Common = @"
            #include ""Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl""
            TEXTURE2D(_BaseMap); SAMPLER(sampler_BaseMap);
            CBUFFER_START(UnityPerMaterial)
            float4 _BaseMap_ST; float _Cutoff; float _Mode; float4 _IdColor;
            CBUFFER_END
            struct Attributes { float4 positionOS : POSITION; float3 normalOS : NORMAL; float2 uv : TEXCOORD0; };
            struct Varyings { float4 positionCS : SV_POSITION; float2 uv : TEXCOORD0; float3 positionWS : TEXCOORD1; float3 normalWS : TEXCOORD2; };
            Varyings vert(Attributes i)
            {
                Varyings o;
                o.positionWS = TransformObjectToWorld(i.positionOS.xyz);
                o.positionCS = TransformWorldToHClip(o.positionWS);
                o.normalWS = TransformObjectToWorldNormal(i.normalOS);
                o.uv = i.uv;
                return o;
            }
            void Clip(Varyings i) { clip(SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, i.uv).a - _Cutoff); }   // 그래프: UV0 그대로, 임계 0.5
";
string k_DebugShader = @"
Shader ""Hidden/HMS/LeafShadowDebug""
{
    Properties { _BaseMap (""Base"", 2D) = ""white"" {} _Cutoff (""Cutoff"", Float) = 0.5 _Mode (""Mode"", Float) = 0 _IdColor (""Id"", Color) = (1,1,1,1) }
    SubShader
    {
        Tags { ""RenderPipeline""=""UniversalPipeline"" ""Queue""=""AlphaTest"" ""RenderType""=""TransparentCutout"" }
        Pass
        {
            Name ""ForwardLit"" Tags { ""LightMode""=""UniversalForward"" }
            Cull Off
            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile _ _MAIN_LIGHT_SHADOWS _MAIN_LIGHT_SHADOWS_CASCADE _MAIN_LIGHT_SHADOWS_SCREEN
            #pragma multi_compile_fragment _ _SHADOWS_SOFT _SHADOWS_SOFT_LOW _SHADOWS_SOFT_MEDIUM _SHADOWS_SOFT_HIGH
" + k_Common + @"
            half4 frag(Varyings i) : SV_Target
            {
                Clip(i);
                if (_Mode > 0.5) return _IdColor;
                Light l = GetMainLight(TransformWorldToShadowCoord(i.positionWS), i.positionWS, half4(1, 1, 1, 1));
                return half4(l.shadowAttenuation.xxx, 1);
            }
            ENDHLSL
        }
        Pass
        {
            Name ""DepthOnly"" Tags { ""LightMode""=""DepthOnly"" }
            Cull Off ZWrite On ColorMask R
            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex vert
            #pragma fragment frag
" + k_Common + @"
            half4 frag(Varyings i) : SV_Target { Clip(i); return 0; }
            ENDHLSL
        }
        Pass
        {
            Name ""DepthNormals"" Tags { ""LightMode""=""DepthNormals"" }
            Cull Off ZWrite On
            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex vert
            #pragma fragment frag
" + k_Common + @"
            half4 frag(Varyings i) : SV_Target { Clip(i); return half4(NormalizeNormalPerPixel(i.normalWS), 0); }
            ENDHLSL
        }
    }
}";
const string k_MaskShader = @"
Shader ""Hidden/HMS/MaskR1""
{
    Properties { _MainTex (""Tex"", 2D) = ""white"" {} }
    SubShader
    {
        Pass
        {
            ZTest Always Cull Off ZWrite Off
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment frag
            #include ""UnityCG.cginc""
            sampler2D _MainTex;
            float4 frag(v2f_img i) : SV_Target { float4 c = tex2D(_MainTex, i.uv); return float4(1.0, c.g, c.b, c.a); }
            ENDCG
        }
    }
}";

try
{
    var asset = AssetDatabase.LoadAssetAtPath<MeshletAsset>(MeshShaderPaths.Meshlets + "/CherryTree_01_LOD0_Meshlets.asset");
    var sceneTree = Object.FindAnyObjectByType<MeshletRenderer>();
    var mats = sceneTree.materials.ToList();   // 씬 meshlet 나무와 같은 머티리얼 (= Cherry_tree_01 _LOD0)
    Mesh mesh = asset.sourceMesh;
    int leafSub = 3;
    Material leaf = mats[leafSub];
    sb.AppendLine($"asset {asset.name} hasLod {asset.hasLod} mesh {mesh.name} leaf {leaf.name} _Smoothness {leaf.GetFloat("_Smoothness")} _Vertex_Color_AO {leaf.GetFloat("_Vertex_Color_AO")}");
    var leafInfo = MeshletMaterialReader.Read(leaf);
    sb.AppendLine($"meshlet reader (leaf): {leafInfo.Summary()} smoothness {leafInfo.smoothness} occlusionStrength {leafInfo.occlusionStrength}");

    // SSAO 기능 (기본 렌더러)
    var urp = GraphicsSettings.currentRenderPipeline as UniversalRenderPipelineAsset;
    var rendererData = urp.rendererDataList[0] as UniversalRendererData;
    ssao = rendererData.rendererFeatures.FirstOrDefault(f => f != null && f.GetType().Name.Contains("ScreenSpaceAmbientOcclusion"));
    ssaoWas = ssao != null && ssao.isActive;
    sb.AppendLine($"renderer {rendererData.name} depthPriming {rendererData.depthPrimingMode} renderingMode {rendererData.renderingMode} SSAO {(ssao ? ssao.isActive.ToString() : "none")}");

    // ---- 텍스처 통계: 잎 텍셀 (BaseMap.a ≥ 0.5) 의 MaskMap R (그래프 스무스니스 배율) / G (AO) ----
    Texture baseTex = leaf.GetTexture("_BaseMap"), maskTex = leaf.GetTexture("_MaskMap");
    const int TS = 1024;
    var trt = new RenderTexture(TS, TS, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear) { hideFlags = HideFlags.DontSave };
    trt.Create(); temps.Add(trt);
    var ttex = new Texture2D(TS, TS, TextureFormat.RGBA32, false, true); temps.Add(ttex);
    Color32[] ReadTex(Texture t)
    {
        Graphics.Blit(t, trt);
        var prev = RenderTexture.active; RenderTexture.active = trt;
        ttex.ReadPixels(new Rect(0, 0, TS, TS), 0, 0); ttex.Apply(); RenderTexture.active = prev;
        return ttex.GetPixels32();
    }
    var basePx = ReadTex(baseTex);
    var maskPx = ReadTex(maskTex);
    string Pct(IEnumerable<float> v)
    {
        var a = v.OrderBy(x => x).ToArray();
        if (a.Length == 0) return "n/a";
        return $"mean {a.Average():0.000} p10 {a[a.Length / 10]:0.000} p50 {a[a.Length / 2]:0.000} p90 {a[a.Length * 9 / 10]:0.000} (n {a.Length})";
    }
    var leafTexels = Enumerable.Range(0, basePx.Length).Where(i => basePx[i].a >= 128).ToArray();
    sb.AppendLine($"BaseMap {baseTex.name} {baseTex.width}x{baseTex.height}, MaskMap {maskTex.name} {maskTex.width}x{maskTex.height}");
    sb.AppendLine($"  leaf texels (alpha≥0.5) {leafTexels.Length / (float)basePx.Length:P1} of atlas");
    sb.AppendLine($"  MaskMap.R (graph smoothness = _Smoothness × R): {Pct(leafTexels.Select(i => maskPx[i].r / 255f))}");
    sb.AppendLine($"  MaskMap.G (AO):                                 {Pct(leafTexels.Select(i => maskPx[i].g / 255f))}");
    try
    {
        var cols = mesh.colors;
        for (int s = 0; s < mesh.subMeshCount; s++)
        {
            var idx = mesh.GetIndices(s).Distinct().ToArray();
            sb.AppendLine(cols.Length == 0 ? $"  sub{s} no vertex colors" : $"  sub{s} ({mats[s].name}) vertexColor.G {Pct(idx.Select(i => cols[i].g))}");
        }
    }
    catch (System.Exception e) { sb.AppendLine("  vertex colors: " + e.Message); }

    // ---- 셰이더 / 머티리얼 ----
    var dbgShader = ShaderUtil.CreateShaderAsset(k_DebugShader, true); dbgShader.hideFlags = HideFlags.DontSave; temps.Add(dbgShader);
    var maskShader = ShaderUtil.CreateShaderAsset(k_MaskShader, true); maskShader.hideFlags = HideFlags.DontSave; temps.Add(maskShader);
    sb.AppendLine($"debug shader supported {dbgShader.isSupported} passes {dbgShader.passCount}, mask shader supported {maskShader.isSupported}");
    Color[] ids = { Color.red, Color.blue, Color.yellow, Color.green };
    Material[] MakeDebug(float mode)
    {
        var arr = new Material[mats.Count];
        for (int s = 0; s < mats.Count; s++)
        {
            var m = new Material(dbgShader) { hideFlags = HideFlags.DontSave };
            m.SetTexture("_BaseMap", mats[s].GetTexture("_BaseMap"));
            m.SetFloat("_Cutoff", 0.5f); m.SetFloat("_Mode", mode); m.SetColor("_IdColor", ids[s]);
            temps.Add(m); arr[s] = m;
        }
        return arr;
    }
    var dbgAtt = MakeDebug(0f);
    var dbgId = MakeDebug(1f);
    var maskR1 = new RenderTexture(maskTex.width, maskTex.height, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear)
    { hideFlags = HideFlags.DontSave, useMipMap = true, autoGenerateMips = true, wrapMode = maskTex.wrapMode, filterMode = maskTex.filterMode, anisoLevel = maskTex.anisoLevel };
    maskR1.Create(); temps.Add(maskR1);
    var maskMat = new Material(maskShader) { hideFlags = HideFlags.DontSave }; temps.Add(maskMat);
    Graphics.Blit(maskTex, maskR1, maskMat);
    Material Variant(bool noVao, bool r1)
    {
        var m = new Material(leaf) { hideFlags = HideFlags.DontSave, name = leaf.name + (noVao ? "_noVAO" : "") + (r1 ? "_R1" : "") };
        if (noVao) m.SetFloat("_Vertex_Color_AO", 0f);
        if (r1) m.SetTexture("_MaskMap", maskR1);
        temps.Add(m);
        return m;
    }
    Material[] With(Material leafMat) { var a = mats.ToArray(); a[leafSub] = leafMat; return a; }
    var matsNoVao = With(Variant(true, false));
    var matsR1 = With(Variant(false, true));
    var matsNoVaoR1 = With(Variant(true, true));

    // ---- 오브젝트 ----
    Vector3 origin = new Vector3(4000f, 300f, 4000f);
    const float scale = 1.3f;
    GameObject NewGo(string name) { var g = new GameObject(name) { hideFlags = HideFlags.DontSave }; g.transform.position = origin; g.transform.localScale = Vector3.one * scale; temps.Add(g); g.SetActive(false); return g; }
    var mrGo = NewGo("HMS_LS_MR");
    mrGo.AddComponent<MeshFilter>().sharedMesh = mesh;
    var mr = mrGo.AddComponent<MeshRenderer>(); mr.sharedMaterials = mats.ToArray();
    var casterGo = NewGo("HMS_LS_MRCaster");
    casterGo.AddComponent<MeshFilter>().sharedMesh = mesh;
    var caster = casterGo.AddComponent<MeshRenderer>(); caster.sharedMaterials = mats.ToArray(); caster.shadowCastingMode = ShadowCastingMode.ShadowsOnly;
    var dbgGo = NewGo("HMS_LS_MRDebug");
    dbgGo.AddComponent<MeshFilter>().sharedMesh = mesh;
    var dbg = dbgGo.AddComponent<MeshRenderer>(); dbg.shadowCastingMode = ShadowCastingMode.Off; dbg.receiveShadows = true;
    var mlGo = NewGo("HMS_LS_ML");
    var ml = mlGo.AddComponent<MeshletRenderer>();
    ml.asset = asset; ml.materials = mats; ml.renderInSceneView = false; ml.collectStats = false; ml.batching = false;
    ml.motionVectors = MeshletMotionVectorMode.Off; ml.debugMode = MeshletDebugMode.Lit; ml.lodMode = MeshletLodMode.Off; ml.SyncSubmeshVisibility();

    mrGo.SetActive(true);
    Bounds b = mr.bounds;
    mrGo.SetActive(false);
    Vector3 canopy = b.center + Vector3.up * (b.extents.y * 0.4f);
    float R = b.extents.magnitude;
    sb.AppendLine($"tree world bounds center {b.center - origin} extents {b.extents} R {R:0.00}");

    Light sun = RenderSettings.sun != null ? RenderSettings.sun
        : Object.FindObjectsByType<Light>(FindObjectsInactive.Exclude).Where(l => l.type == LightType.Directional).OrderByDescending(l => l.intensity).First();
    Vector3 h = new Vector3(sun.transform.forward.x, 0f, sun.transform.forward.z).normalized;   // 빛이 수평으로 나아가는 방향
    sb.AppendLine($"sun {sun.name} fwd {sun.transform.forward} shadows {sun.shadows} strength {sun.shadowStrength}");

    const int W = 960, H = 540;
    var rt = new RenderTexture(W, H, 24, RenderTextureFormat.ARGB32) { hideFlags = HideFlags.DontSave, antiAliasing = 1 };
    rt.Create(); temps.Insert(0, rt);
    var camGo = new GameObject("HMS_LS_Cam") { hideFlags = HideFlags.DontSave }; temps.Add(camGo);
    var cam = camGo.AddComponent<Camera>();
    cam.enabled = false; cam.targetTexture = rt; cam.clearFlags = CameraClearFlags.SolidColor; cam.backgroundColor = Color.black;
    cam.fieldOfView = 50f; cam.nearClipPlane = 0.1f; cam.farClipPlane = 200f;
    var acd = camGo.AddComponent<UniversalAdditionalCameraData>();
    acd.renderPostProcessing = false; acd.antialiasing = AntialiasingMode.None; acd.renderShadows = true;
    var tex = new Texture2D(W, H, TextureFormat.RGBA32, false); temps.Add(tex);

    void Set(bool mrOn, bool casterOn, bool dbgOn, bool mlOn)
    {
        mrGo.SetActive(mrOn); casterGo.SetActive(casterOn); dbgGo.SetActive(dbgOn); mlGo.SetActive(mlOn);
    }
    void Shot(string view, string name, bool shadows = true, bool ao = true)
    {
        acd.renderShadows = shadows;
        if (ssao != null) ssao.SetActive(ao && ssaoWas);
        cam.Render(); cam.Render();
        var prev = RenderTexture.active; RenderTexture.active = rt;
        tex.ReadPixels(new Rect(0, 0, W, H), 0, 0); tex.Apply(); RenderTexture.active = prev;
        File.WriteAllBytes(outDir + $"{view}_{name}.png", tex.EncodeToPNG());
        acd.renderShadows = true;
        if (ssao != null) ssao.SetActive(ssaoWas);
    }

    var views = new (string name, Vector3 dir)[]
    {
        ("front", -h),                                  // 빛을 등진 카메라 (밝은 면)
        ("side", Vector3.Cross(Vector3.up, h).normalized),
        ("back", h),                                    // 빛을 마주 본 카메라 (그늘진 면)
    };
    foreach (var v in views)
    {
        camGo.transform.position = canopy + (v.dir + Vector3.up * 0.1f).normalized * (R * 1.25f);
        camGo.transform.LookAt(canopy);
        // 잎 마스크 / 그림자 감쇠
        dbg.sharedMaterials = dbgId; Set(false, false, true, false); Shot(v.name, "id_MR");
        dbg.sharedMaterials = dbgAtt; Set(false, true, true, false); Shot(v.name, "att_MR");
        ml.shadowCasting = ShadowCastingMode.On; ml.receiveShadows = true; ml.debugMode = MeshletDebugMode.MainLightShadow;
        Set(false, false, false, true); Shot(v.name, "att_ML");
        ml.shadowCasting = ShadowCastingMode.ShadowsOnly; Set(false, false, true, true); Shot(v.name, "att_cross");
        ml.shadowCasting = ShadowCastingMode.On;
        // Lit — MeshRenderer
        Set(true, false, false, false);
        mr.sharedMaterials = mats.ToArray();
        Shot(v.name, "lit_MR");
        Shot(v.name, "lit_MR_noShadow", shadows: false);
        Shot(v.name, "lit_MR_noSSAO", ao: false);
        mr.sharedMaterials = matsNoVao; Shot(v.name, "lit_MR_noVAO");
        mr.sharedMaterials = matsR1; Shot(v.name, "lit_MR_R1");
        mr.sharedMaterials = matsNoVaoR1; Shot(v.name, "lit_MR_noVAO_R1");
        Shot(v.name, "lit_MR_noVAO_R1_noSSAO", ao: false);
        Shot(v.name, "lit_MR_noVAO_R1_noSSAO_noShadow", shadows: false, ao: false);
        mr.sharedMaterials = mats.ToArray();
        // Lit — meshlet
        ml.debugMode = MeshletDebugMode.Lit; Set(false, false, false, true);
        Shot(v.name, "lit_ML");
        Shot(v.name, "lit_ML_noShadow", shadows: false);
        Shot(v.name, "lit_ML_noSSAO", ao: false);
        // SSAO 프리패스 끔 (2026-11-27 이전과 같음: meshlet 이 SSAO 깊이 / 노멀에 없음)
        MeshletSsao.enabled = false;
        try { Shot(v.name, "lit_ML_prepassOff"); }
        finally { MeshletSsao.enabled = true; }
        Set(false, false, false, false);
    }
    sb.AppendLine($"fails={MeshShaderNative.failCount} lastError='{MeshShaderNative.LastError}'");
}
catch (System.Exception e) { sb.AppendLine("EXCEPTION " + e); }
finally
{
    ShaderUtil.allowAsyncCompilation = asyncWas;
    if (ssao != null) ssao.SetActive(ssaoWas);
    for (int i = temps.Count - 1; i >= 0; --i)
        if (temps[i] != null) Object.DestroyImmediate(temps[i]);
}
var scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
sb.AppendLine($"scene dirty {scene.isDirty}, SSAO restored {(ssao ? ssao.isActive.ToString() : "-")}");
File.WriteAllText(outDir + "stats.txt", sb.ToString());
return sb.ToString();

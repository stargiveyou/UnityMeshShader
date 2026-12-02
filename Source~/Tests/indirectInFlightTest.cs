// Indirect + frames-in-flight 화면 오류 원인 나누기 (2026-12-01, PLAY mode, script eval).
// 인스턴싱 벤치마크에서 그림자를 켜면 MS Indirect 만 자기 그림자가 빠졌다 (maxQueuedFrames 1 이면 정상). 같은 장면
// (Gate 2,500, ground 시점, 그림자 거리 1000 m) 을 설정마다 연속 렌더링하고 마지막 프레임을 캡처해 Direct (정답) 와 PSNR 비교.
// 설정: 방식 (Direct / Indirect), 플러그인 진단 플래그 (MeshShaderNative.SetDebugFlags: 1 Indirect→Direct 경로, 2 Direct 에서도 컴퓨트 바인딩,
// 4 전역 배리어, 8 모든 드로우에서 컬링), 그림자 캐스터 / 받는 쪽 분리 (receive-only 렌더러 + ShadowsOnly 렌더러).
// 옵션 %TEMP%/hms-inflight/options.txt: frames=60, mqf=(maxQueuedFrames, 기본 그대로), configs=0,1,2 (번호), shadowDistance=1000, hiz=0|1,
//   lights=0|1 (카메라 앞에 점광원 31 개, 그림자 없음 — 추가 라이트 셰이딩 확인), camShadows=1|0 (카메라 그림자)
// 출력: %TEMP%/hms-inflight/result.txt + img_<번호>.png
using UnityEngine;
using UnityEditor;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using HuskyLibs.Rendering.MeshShader;
using MeshShaderPaths = HuskyLibs.Rendering.MeshShader.Editor.MeshShaderPaths;
using MeshletEditorUtility = HuskyLibs.Rendering.MeshShader.Editor.MeshletEditorUtility;
using System;
using System.IO;
using System.Text;
using System.Linq;
using System.Reflection;
using System.Collections.Generic;
using System.Globalization;
using Object = UnityEngine.Object;

string outDir = Path.Combine(Path.GetTempPath(), "hms-inflight") + "/";
Directory.CreateDirectory(outDir);
var opt = new Dictionary<string, string> { ["frames"] = "60", ["shadowDistance"] = "1000", ["hiz"] = "0" };
if (File.Exists(outDir + "options.txt"))
    foreach (var line in File.ReadAllLines(outDir + "options.txt"))
    {
        int eq = line.IndexOf('=');
        if (eq > 0) opt[line.Substring(0, eq).Trim()] = line.Substring(eq + 1).Trim();
    }
string outFile = outDir + "result.txt";
File.Delete(outFile);
if (!EditorApplication.isPlaying)
    return "needs Play mode";

// (이름, Indirect?, 진단 플래그, 캐스터 분리, 바인딩 레이아웃)
//   분리: 0 = 같은 렌더러, 1 = 받는 쪽 Indirect + 캐스터 Direct, 2 = 받는 쪽 Direct + 캐스터 Indirect,
//         3 / 4 = Direct 렌더러 + 화면에 거의 안 보이는 Indirect 렌더러 (그림자 안 드리움 / 드리움)
//   레이아웃: 0 = 기본 (수정: Unity 입력 DATA_VOLATILE), 1 / 2 = 비교용 배치, 3 = 수정 전 (그래픽스 데이터 전부 STATIC)
// 진단 기록 (2026-12-01, DLL _7.._12, 수정 전 = 지금의 레이아웃 3):
//   indirect 29.2 dB, asDirect(1) 99, direct + dummyCompute(2) 30.2 (컴퓨트 바인딩만으로 깨짐), globalBarrier(4) / cullEveryDraw(8) 29.2,
//   recv Indirect + cast Direct 29.2, recv Direct + cast Indirect 99, tiny indirect 59.4 (작은 물체 픽셀만 — 전역 오염 아님),
//   URP 스냅샷 버퍼 내용은 정답과 같음 (시간 값만 다름), maxQueuedFrames 1 이면 전부 99,
//   패스 뒤 커맨드 리스트 제출 (FlushCommandBuffers 이벤트) / 컴퓨트 바인딩을 null 슬롯으로 되돌림 / 컴퓨트 RS 만 volatile → 효과 없음,
//   그래픽스 RS 를 조금이라도 바꾸면 (어느 한 묶음 volatile, 다른 배치 1 / 2) 99, 같은 내용의 새 RS 객체는 29.2.
//   → 그래픽스 RS 의 Unity 입력 (t12 섀도맵, URP CBV / SRV) 을 DATA_VOLATILE 로 (레이아웃 0, GPU +0.4 %).
var all = new (string name, bool indirect, uint dbg, int split, int layout)[]
{
    ("direct", false, 0, 0, 0),
    ("indirect", true, 0, 0, 0),
    ("indirect asDirect(1)", true, 1, 0, 0),
    ("direct dummyCompute(2)", false, 2, 0, 0),
    ("indirect globalBarrier(4)", true, 4, 0, 0),
    ("indirect cullEveryDraw(8)", true, 8, 0, 0),
    ("recv Indirect + cast Direct", true, 0, 1, 0),
    ("recv Direct + cast Indirect", false, 0, 2, 0),
    ("direct (repeat)", false, 0, 0, 0),
    ("indirect hiz on", true, 0, 0, 0),
    ("direct + tiny indirect (no cast)", false, 0, 3, 0),
    ("direct + tiny indirect (cast)", false, 0, 4, 0),
    ("indirect, old static RS (3)", true, 0, 0, 3),
    ("direct dummyCompute, old static RS (3)", false, 2, 0, 3),
    ("indirect hiz on, old static RS (3)", true, 0, 0, 3),
    ("indirect layout 1", true, 0, 0, 1),
    ("indirect layout 2", true, 0, 0, 2),
};
int[] configs = opt.TryGetValue("configs", out var cfgOpt) ? cfgOpt.Split(',').Select(int.Parse).ToArray() : Enumerable.Range(0, all.Length).ToArray();
int frameCount = int.Parse(opt["frames"]);
var inv = CultureInfo.InvariantCulture;

var log = new StringBuilder();
var temps = new List<Object>();
var disabledCams = new List<Camera>();
const int W = 1920, H = 1080;
Vector3 O = new Vector3(10000f, 0f, 10000f);
var urp = GraphicsSettings.currentRenderPipeline as UniversalRenderPipelineAsset;
var bf = BindingFlags.NonPublic | BindingFlags.Instance;
var rendererList = urp.GetType().GetField("m_RendererDataList", bf).GetValue(urp) as ScriptableRendererData[];
var rendererData = rendererList[(int)urp.GetType().GetField("m_DefaultRendererIndex", bf).GetValue(urp)] as UniversalRendererData;
var origPriming = rendererData.depthPrimingMode;
var origFeatures = rendererData.rendererFeatures.Where(f => f != null).Select(f => (f, f.isActive)).ToList();
bool origHiZ = MeshletHiZ.enabled;
float origShadowDistance = urp.shadowDistance;
int origMqf = QualitySettings.maxQueuedFrames;
void Restore()
{
    if (rendererData.depthPrimingMode != origPriming) rendererData.depthPrimingMode = origPriming;
    foreach (var (f, a) in origFeatures) if (f.isActive != a) f.SetActive(a);
    MeshletHiZ.enabled = origHiZ;
    if (urp.shadowDistance != origShadowDistance) urp.shadowDistance = origShadowDistance;
    if (QualitySettings.maxQueuedFrames != origMqf) QualitySettings.maxQueuedFrames = origMqf;
    MeshShaderNative.SetDebugFlags(0);
    MeshShaderNative.SetBindingLayout(0);
    foreach (var c in disabledCams) if (c) c.enabled = true;
    for (int i = temps.Count - 1; i >= 0; --i) if (temps[i] != null) Object.DestroyImmediate(temps[i]);
}

Camera cam;
RenderTexture rt;
MeshletRenderer msTiny = null, msTinyCast = null;
MeshletRenderer msDirect, msIndirect, msDirectRecv, msIndirectRecv, msDirectCast, msIndirectCast;
try
{
    rendererData.depthPrimingMode = DepthPrimingMode.Disabled;
    foreach (var (f, a) in origFeatures) if (a) f.SetActive(false);
    MeshletHiZ.enabled = opt["hiz"] == "1";
    urp.shadowDistance = float.Parse(opt["shadowDistance"], inv);
    if (opt.TryGetValue("mqf", out var mqf)) QualitySettings.maxQueuedFrames = int.Parse(mqf);
    log.AppendLine($"lights={(opt.TryGetValue("lights", out var lo) ? lo : "0")} camShadows={(opt.TryGetValue("camShadows", out var co) ? co : "1")}");
    log.AppendLine($"dll={MeshShaderNative.dllName} maxQueuedFrames={QualitySettings.maxQueuedFrames} shadowDistance={urp.shadowDistance} hiz={MeshletHiZ.enabled} frames={frameCount}");

    var gateAsset = AssetDatabase.LoadAssetAtPath<MeshletAsset>(MeshShaderPaths.Meshlets + "/Gate_400_01_LOD0_Meshlets.asset");
    var gateMats = MeshletEditorUtility.FindSourceMaterials(gateAsset, null, out _);
    var mats4 = gateMats.Take(gateAsset.sourceMesh.subMeshCount).ToList();

    rt = new RenderTexture(W, H, 24, RenderTextureFormat.ARGB32) { hideFlags = HideFlags.DontSave, antiAliasing = 1 };
    rt.Create(); temps.Add(rt);
    var camGo = new GameObject("HMS_InFlight_Cam") { hideFlags = HideFlags.DontSave }; temps.Add(camGo);
    cam = camGo.AddComponent<Camera>();
    cam.depth = 100; cam.targetTexture = rt; cam.fieldOfView = 60f; cam.nearClipPlane = 0.1f; cam.farClipPlane = 1200f;
    var acd = camGo.AddComponent<UniversalAdditionalCameraData>();
    acd.renderPostProcessing = false; acd.antialiasing = AntialiasingMode.None; acd.renderShadows = !opt.TryGetValue("camShadows", out var cs) || cs != "0";
    foreach (var c in Camera.allCameras) if (c != cam && c.enabled) { c.enabled = false; disabledCams.Add(c); }
    cam.transform.position = O + new Vector3(0f, 2f, 0f);
    cam.transform.rotation = Quaternion.LookRotation(Quaternion.Euler(2f, 30f, 0f) * Vector3.forward);

    if (opt.TryGetValue("lights", out var lightsOpt) && lightsOpt == "1")
    {
        // 점광원 31 개: 카메라 앞 (yaw 30°) 3..40 m, 높이 1..4 m, 반경 10 m, 색 무작위 (seed 7)
        var lr = new System.Random(7);
        for (int i = 0; i < 31; i++)
        {
            var lgo = new GameObject("HMS_InFlight_L" + i) { hideFlags = HideFlags.DontSave }; temps.Add(lgo);
            float d = 3f + 37f * (float)lr.NextDouble(), side = -12f + 24f * (float)lr.NextDouble();
            lgo.transform.position = cam.transform.position + cam.transform.forward * d + cam.transform.right * side + Vector3.up * (1f + 3f * (float)lr.NextDouble() - 2f);
            var l = lgo.AddComponent<Light>();
            l.type = LightType.Point; l.range = 10f; l.intensity = 3f; l.shadows = LightShadows.None;
            l.color = Color.HSVToRGB((float)lr.NextDouble(), 0.5f, 1f);
        }
    }
    // 벤치마크 Gate 2,500 과 같은 배치 (seed 5, 50 × 50, 간격 24, 스케일 0.01)
    var rng = new System.Random(5);
    float Rand() => (float)rng.NextDouble();
    const int n = 50; const float spacing = 24f, scale = 0.01f;
    var matrices = new Matrix4x4[n * n];
    for (int i = 0; i < n; i++)
        for (int j = 0; j < n; j++)
        {
            var p = O + new Vector3((i - (n - 1) * 0.5f + (Rand() - 0.5f) * 0.5f) * spacing, 0f, (j - (n - 1) * 0.5f + (Rand() - 0.5f) * 0.5f) * spacing);
            matrices[i * n + j] = Matrix4x4.TRS(p, Quaternion.Euler(0f, Rand() * 360f, 0f), Vector3.one * scale);
        }
    MeshletRenderer Make(string name, MeshletInstancingMode mode, ShadowCastingMode cast, bool receive)
    {
        var go = new GameObject("HMS_InFlight_" + name) { hideFlags = HideFlags.DontSave };
        go.SetActive(false);
        temps.Add(go);
        var r = go.AddComponent<MeshletRenderer>();
        r.asset = gateAsset; r.materials = mats4; r.renderInSceneView = false; r.collectStats = false;
        r.motionVectors = MeshletMotionVectorMode.Off; r.debugMode = MeshletDebugMode.Lit;
        r.shadowCasting = cast; r.receiveShadows = receive;
        r.screenSpaceAmbientOcclusion = MeshletSsaoMode.Off;
        r.lodMode = MeshletLodMode.Off;
        r.instancing = mode;
        r.instanceSource = MeshletInstanceSource.Matrices;
        r.SyncSubmeshVisibility();
        r.SetInstances(matrices, false);
        return r;
    }
    msDirect = Make("Direct", MeshletInstancingMode.Direct, ShadowCastingMode.On, true);
    msIndirect = Make("Indirect", MeshletInstancingMode.Indirect, ShadowCastingMode.On, true);
    msDirectRecv = Make("DirectRecv", MeshletInstancingMode.Direct, ShadowCastingMode.Off, true);
    msIndirectRecv = Make("IndirectRecv", MeshletInstancingMode.Indirect, ShadowCastingMode.Off, true);
    msDirectCast = Make("DirectCast", MeshletInstancingMode.Direct, ShadowCastingMode.ShadowsOnly, false);
    msIndirectCast = Make("IndirectCast", MeshletInstancingMode.Indirect, ShadowCastingMode.ShadowsOnly, false);
    // 화면에 거의 안 보이는 Indirect 렌더러 하나 (인스턴스 1 개, 카메라 앞 하늘에 아주 작게): 색 패스 컴퓨트만 더한다
    var tinyPos = cam.transform.position + cam.transform.forward * 60f + Vector3.up * 25f;
    matrices = new[] { Matrix4x4.TRS(tinyPos, Quaternion.identity, Vector3.one * 0.0005f) };
    msTiny = Make("TinyIndirect", MeshletInstancingMode.Indirect, ShadowCastingMode.Off, true);
    msTinyCast = Make("TinyIndirectCast", MeshletInstancingMode.Indirect, ShadowCastingMode.On, true);
}
catch (Exception e)
{
    Restore();
    File.WriteAllText(outFile, log + "\nEXCEPTION " + e + "\nDONE");
    return "setup failed";
}

int stepIndex = 0, frames = 0, lastFrame = Time.frameCount;
Color32[] reference = null;
uint[] refSnapshot = null;
// URP 스냅샷 버퍼 (MeshletUrpLighting.s_Buffer) 를 읽어 정답 (Direct) 과 다른 uint 수 / 첫 위치
var snapField = typeof(MeshletUrpLighting).GetField("s_Buffer", BindingFlags.NonPublic | BindingFlags.Static);
uint[] ReadSnapshot()
{
    var buf = snapField?.GetValue(null) as GraphicsBuffer;
    if (buf == null) return null;
    var req = UnityEngine.Rendering.AsyncGPUReadback.Request(buf);
    req.WaitForCompletion();
    return req.hasError ? null : req.GetData<uint>().ToArray();
}
// URP 메인 라이트 섀도 아틀라스 (전역 _MainLightShadowmapTexture) → RFloat 로 Blit 해 읽는다: (쓴 텍셀 수, 합)
float[] ReadAtlas(out string info)
{
    info = "n/a";
    var tex = Shader.GetGlobalTexture("_MainLightShadowmapTexture") as RenderTexture;
    if (tex == null) return null;
    var tmp = RenderTexture.GetTemporary(tex.width, tex.height, 0, RenderTextureFormat.RFloat);
    Graphics.Blit(tex, tmp);
    var prev = RenderTexture.active; RenderTexture.active = tmp;
    var t2 = new Texture2D(tex.width, tex.height, TextureFormat.RFloat, false);
    t2.ReadPixels(new Rect(0, 0, tex.width, tex.height), 0, 0); t2.Apply();
    RenderTexture.active = prev;
    var data = t2.GetRawTextureData<float>().ToArray();
    Object.DestroyImmediate(t2); RenderTexture.ReleaseTemporary(tmp);
    int written = 0; double sum = 0;
    foreach (var v in data) { if (v > 0f && v < 1f) written++; sum += v; }
    info = $"{tex.name} {tex.width}x{tex.height} {tex.format} written {written} sum {sum:0.0}";
    return data;
}
string SnapDiff(uint[] a, uint[] b)
{
    if (a == null || b == null) return "n/a";
    int diff = 0; var first = new List<string>();
    for (int i = 0; i < Math.Min(a.Length, b.Length); i++)
        if (a[i] != b[i]) { diff++; if (first.Count < 8) first.Add($"{i * 4}:{BitConverter.Int32BitsToSingle((int)b[i]):G4}->{BitConverter.Int32BitsToSingle((int)a[i]):G4}"); }
    return $"{diff} words differ [{string.Join(", ", first)}]";
}
var t0 = DateTime.Now;
var objs = new[] { msDirect, msIndirect, msDirectRecv, msIndirectRecv, msDirectCast, msIndirectCast, msTiny, msTinyCast };
void Apply(int ci)
{
    var c = all[ci];
    var on = new HashSet<MeshletRenderer>();
    if (c.split == 0) on.Add(c.indirect ? msIndirect : msDirect);
    else if (c.split == 1) { on.Add(msIndirectRecv); on.Add(msDirectCast); }
    else if (c.split == 2) { on.Add(msDirectRecv); on.Add(msIndirectCast); }
    else if (c.split == 3) { on.Add(msDirect); on.Add(msTiny); }
    else { on.Add(msDirect); on.Add(msTinyCast); }
    foreach (var r in objs) if (r.gameObject.activeSelf != on.Contains(r)) r.gameObject.SetActive(on.Contains(r));
    MeshShaderNative.SetDebugFlags(c.dbg);
    MeshShaderNative.SetBindingLayout(c.layout);
    MeshletHiZ.enabled = c.name.Contains("hiz on") || opt["hiz"] == "1";
}
Color32[] Capture()
{
    var prev = RenderTexture.active; RenderTexture.active = rt;
    var tex = new Texture2D(W, H, TextureFormat.RGB24, false);
    tex.ReadPixels(new Rect(0, 0, W, H), 0, 0); tex.Apply();
    RenderTexture.active = prev;
    var px = tex.GetPixels32();
    File.WriteAllBytes(outDir + $"img_{stepIndex}_{configs[stepIndex]}.png", tex.EncodeToPNG());
    Object.DestroyImmediate(tex);
    return px;
}
double Psnr(Color32[] a, Color32[] b)
{
    double se = 0;
    for (int i = 0; i < a.Length; i++)
    {
        int dr = a[i].r - b[i].r, dg = a[i].g - b[i].g, db = a[i].b - b[i].b;
        se += dr * dr + dg * dg + db * db;
    }
    double mse = se / (a.Length * 3.0);
    return mse == 0 ? 99.0 : 10 * Math.Log10(255.0 * 255.0 / mse);
}

Apply(configs[0]);
EditorApplication.CallbackFunction tick = null;
tick = () =>
{
    try
    {
        if (Time.frameCount == lastFrame) return;
        lastFrame = Time.frameCount;
        if (ShaderUtil.anythingCompiling) { frames = 0; return; }
        if (++frames < frameCount) return;
        int ci = configs[stepIndex];
        var px = Capture();
        var snap = ReadSnapshot();
        ReadAtlas(out string atlasInfo);
        if (reference == null && ci == 0) { reference = px; refSnapshot = snap; }
        string ps = reference != null && reference != px ? Psnr(px, reference).ToString("0.0", inv) + " dB" : (reference == px ? "reference" : "no reference yet");
        log.AppendLine($"[{ci}] {all[ci].name,-30} vs direct: {ps}   (lastError '{MeshShaderNative.LastError}')");
        log.AppendLine($"      snapshot vs direct: {SnapDiff(snap, refSnapshot)}");
        log.AppendLine($"      shadow atlas: {atlasInfo}");
        File.WriteAllText(outDir + "progress.txt", $"{stepIndex + 1}/{configs.Length}");
        stepIndex++; frames = 0;
        if (stepIndex < configs.Length) { Apply(configs[stepIndex]); return; }
        EditorApplication.update -= tick;
        Restore();
        File.WriteAllText(outFile, log + $"elapsed {(DateTime.Now - t0).TotalSeconds:0} s\nDONE");
    }
    catch (Exception e)
    {
        EditorApplication.update -= tick;
        Restore();
        File.WriteAllText(outFile, log + "\nEXCEPTION " + e + "\nDONE");
    }
};
EditorApplication.update += tick;
return $"started {configs.Length} configs → {outFile}";

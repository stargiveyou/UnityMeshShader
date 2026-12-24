// G-buffer pass target / stencil binding test (unity script eval, EDIT mode, 2026-12-23). Needs no scene, asset or URP setup.
// Draws a quad as one meshlet with MeshletPassKind.GBuffer + k_FlagTestPattern into 64x64 render textures and reads everything back:
//   draw 1: +-0.5 NDC, near, stencil ref 0x2A / draw 2: +-0.8 NDC, far, stencil ref 0x40, stencil write mask 0x60 (URP material bits)
//   -> center pixel = draw 1 (draw 2 fails the depth test), ring = draw 2, outside = cleared values
//   V1 every target holds its own constant (PSMeshletGBufferTest in MeshletRender.hlsl) in its own view format, for URP target layouts:
//      5 targets, + rendering layers (5), + shadow mask (6) with 5 bound and with 5 left empty
//   V2 stencil: only the write mask bits change, only where the depth test passes; write mask 0 leaves it alone (also with a depth-only format)
//   V3 a Unity draw after the plugin event still gets its own stencil reference (same value before and after the event)
//   V4 targets the plugin must refuse (no stencil in the depth buffer, size mismatch): nothing is drawn and failCount goes up
// Expected warnings in the console: the two V4 cases log one [UnityMeshShader] warning each.
using UnityEngine;
using UnityEditor;
using UnityEngine.Rendering;
using UnityEngine.Experimental.Rendering;
using HuskyLibs.Rendering.MeshShader;
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using Object = UnityEngine.Object;

const int N = 64;
const int Center = 32, Ring = 10, Outside = 2; // pixel (x, N / 2)
const byte ClearStencil = 0x8F, WriteMask = 0x60, Ref1 = 0x2A, Ref2 = 0x40;
const byte Stencil1 = (ClearStencil & ~WriteMask) | (Ref1 & WriteMask), Stencil2 = (ClearStencil & ~WriteMask) | (Ref2 & WriteMask);
const uint Layers1 = 5, Layers2 = 9;

if (!MeshShaderNative.TryInitialize(out string reason))
    return "FAIL plugin not available: " + reason;
if (!MeshShaderNative.supportsGBufferTargets)
    return $"FAIL {MeshShaderNative.dllName} has no G-buffer pass (old DLL - run build.bat)";

var log = new StringBuilder();
int failed = 0;
void Check(bool ok, string text)
{
    if (!ok) failed++;
    log.AppendLine((ok ? "ok   " : "FAIL ") + text);
}

var temps = new List<Object>();
object gpuAsset = null;
Type gpuType = typeof(MeshletRenderer).Assembly.GetType("HuskyLibs.Rendering.MeshShader.MeshletGpuAsset");
const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
bool reversedZ = SystemInfo.usesReversedZBuffer;
float nearZ = 0.5f, farZ = reversedZ ? 0.25f : 0.75f;

RenderTexture Rt(string name, GraphicsFormat color, GraphicsFormat depth, int size)
{
    var rt = new RenderTexture(new RenderTextureDescriptor(size, size) { graphicsFormat = color, depthStencilFormat = depth, msaaSamples = 1 })
        { name = name, hideFlags = HideFlags.DontSave, filterMode = FilterMode.Point };
    rt.Create();
    temps.Add(rt);
    return rt;
}

IntPtr Native(RenderTexture rt, bool depth)
{
    if (depth) rt.GetNativeDepthBufferPtr(); else rt.GetNativeTexturePtr(); // 리소스가 만들어진 뒤에 렌더 버퍼 포인터를 얻는다
    return depth ? rt.depthBuffer.GetNativeRenderBufferPtr() : rt.colorBuffer.GetNativeRenderBufferPtr();
}

byte[] Pixel(RenderTexture rt, int x)
{
    var req = AsyncGPUReadback.Request(rt);
    req.WaitForCompletion();
    if (req.hasError)
        throw new Exception($"readback of {rt.name} ({rt.graphicsFormat}) failed");
    var data = req.GetData<byte>();
    int size = data.Length / (N * N);
    var pixel = new byte[size];
    for (int i = 0; i < size; i++)
        pixel[i] = data[(N / 2 * N + x) * size + i];
    return pixel;
}

// 한 픽셀 → 채널 값 (UNORM / SNORM / sRGB 는 저장된 정수 그대로, BGRA 는 RGBA 순서로)
float[] Decode(byte[] p, GraphicsFormat format)
{
    switch (format)
    {
    case GraphicsFormat.R8G8B8A8_SNorm: return new float[] { (sbyte)p[0], (sbyte)p[1], (sbyte)p[2], (sbyte)p[3] };
    case GraphicsFormat.B8G8R8A8_UNorm: return new float[] { p[2], p[1], p[0], p[3] };
    case GraphicsFormat.R32_SFloat: return new[] { BitConverter.ToSingle(p, 0) };
    case GraphicsFormat.R8_UInt: return new float[] { p[0] };
    case GraphicsFormat.R16_UInt: return new float[] { BitConverter.ToUInt16(p, 0) };
    case GraphicsFormat.R32_UInt: return new float[] { BitConverter.ToUInt32(p, 0) };
    case GraphicsFormat.R16G16B16A16_SFloat:
        return new[] { Mathf.HalfToFloat(BitConverter.ToUInt16(p, 0)), Mathf.HalfToFloat(BitConverter.ToUInt16(p, 2)),
                       Mathf.HalfToFloat(BitConverter.ToUInt16(p, 4)), Mathf.HalfToFloat(BitConverter.ToUInt16(p, 6)) };
    case GraphicsFormat.B10G11R11_UFloatPack32:
    {
        // 11 비트 = 지수 5 + 가수 6, 10 비트 = 지수 5 + 가수 5 → half (지수 5 + 가수 10) 로 옮겨 읽는다
        uint v = BitConverter.ToUInt32(p, 0);
        return new[] { Mathf.HalfToFloat((ushort)((v & 0x7FF) << 4)), Mathf.HalfToFloat((ushort)(((v >> 11) & 0x7FF) << 4)),
                       Mathf.HalfToFloat((ushort)((v >> 22) << 5)) };
    }
    default: return new float[] { p[0], p[1], p[2], p[3] };
    }
}

MeshletTargetView ViewOf(GraphicsFormat format)
{
    switch (format)
    {
    case GraphicsFormat.R8G8B8A8_SRGB: return MeshletTargetView.SRgb;
    case GraphicsFormat.R8G8B8A8_SNorm: return MeshletTargetView.SNorm;
    case GraphicsFormat.R8_UInt:
    case GraphicsFormat.R16_UInt:
    case GraphicsFormat.R32_UInt: return MeshletTargetView.UInt;
    default: return MeshletTargetView.Default;
    }
}

// PSMeshletGBufferTest 가 쓰는 값을 Decode 와 같은 단위로 (z / layers = 그 드로우의 깊이 / 렌더링 레이어)
float[] Expected(int target, GraphicsFormat format, float z, uint layers)
{
    switch ((MeshletGBufferTarget)target)
    {
    case MeshletGBufferTarget.Albedo: return new float[] { 137, 188, 225, 51 };      // 0.25 0.5 0.75 을 sRGB 로, 알파 0.2 는 선형
    case MeshletGBufferTarget.Specular: return new float[] { 51, 102, 153, 204 };    // 0.2 0.4 0.6 0.8
    case MeshletGBufferTarget.Normal: return new float[] { -76, 25, -127, 102 };     // -0.6 0.2 -1 0.8
    case MeshletGBufferTarget.Lighting:
        return format == GraphicsFormat.B10G11R11_UFloatPack32 ? new[] { 2.5f, 0.125f, 4f } : new[] { 2.5f, 0.125f, 4f, 1f };
    case MeshletGBufferTarget.Depth: return new[] { z };
    case MeshletGBufferTarget.RenderingLayers: return new float[] { layers };
    default: return new float[] { 204, 153, 102, 51 };                               // 0.8 0.6 0.4 0.2
    }
}

bool Near(float[] a, float[] b, float tolerance)
{
    if (a.Length != b.Length) return false;
    for (int i = 0; i < a.Length; i++)
        if (Mathf.Abs(a[i] - b[i]) > tolerance) return false;
    return true;
}

string Text(float[] v) => "(" + string.Join(" ", Array.ConvertAll(v, f => f.ToString("0.######"))) + ")";

try
{
    // 사각형 하나 = meshlet 하나
    var quad = new Mesh { name = "HMS GBuffer Test Quad", hideFlags = HideFlags.DontSave };
    quad.vertices = new[] { new Vector3(-0.5f, -0.5f), new Vector3(0.5f, -0.5f), new Vector3(-0.5f, 0.5f), new Vector3(0.5f, 0.5f) };
    quad.normals = new[] { Vector3.back, Vector3.back, Vector3.back, Vector3.back };
    quad.uv = new[] { Vector2.zero, Vector2.right, Vector2.up, Vector2.one };
    quad.triangles = new[] { 0, 2, 1, 2, 3, 1 };
    quad.RecalculateTangents();
    temps.Add(quad);
    var asset = ScriptableObject.CreateInstance<MeshletAsset>();
    asset.hideFlags = HideFlags.DontSave;
    asset.name = quad.name;
    asset.SetData(MeshletBuilder.Build(quad, new MeshletBuildSettings()));
    temps.Add(asset);
    if (asset.meshletCount != 1)
        return $"FAIL expected 1 meshlet, got {asset.meshletCount}";
    gpuAsset = gpuType.GetMethod("Acquire", Any).Invoke(null, new object[] { asset });
    IntPtr Buffer(string field) => (IntPtr)gpuType.GetField(field, Any).GetValue(gpuAsset);
    // 정점 압축 (MeshletVertexPacking, 기본 켬): 드로우에 플래그와 푸는 상수를 직접 넣는다 (MeshletRenderer.BuildDraws 와 같게)
    bool packed = (bool)gpuType.GetProperty("isPacked", Any).GetValue(gpuAsset);
    MeshletVertexDecode decode = packed ? (MeshletVertexDecode)gpuType.GetMethod("VertexDecode", Any).Invoke(gpuAsset, new object[] { 0 }) : default;

    MeshletDrawParams Draw(float scale, float z, uint layers)
    {
        Matrix4x4 viewProj = Matrix4x4.identity; // 클립 공간 = (x, y, z 상수, 1)
        viewProj.m22 = 0f;
        viewProj.m23 = z;
        return new MeshletDrawParams
        {
            vertices = Buffer("verticesPtr"),
            meshlets = Buffer("meshletsPtr"),
            meshletVertices = Buffer("meshletVerticesPtr"),
            meshletTriangles = Buffer("meshletTrianglesPtr"),
            bounds = Buffer("boundsPtr"),
            passKind = (uint)MeshletPassKind.GBuffer,
            reversedZ = reversedZ ? 1u : 0u,
            dispatchGroups = 1,
            drawFlags = packed ? MeshletDrawParams.k_DrawFlagPackedVertices : 0u,
            constants = new MeshletConstants
            {
                viewProj = viewProj,
                objectToWorld0 = new Vector4(scale, 0f, 0f, 0f),
                objectToWorld1 = new Vector4(0f, scale, 0f, 0f),
                objectToWorld2 = new Vector4(0f, 0f, scale, 0f),
                meshletCount = 1,
                flags = MeshletConstants.PackFlags(MeshletDrawFlags.None, asset.maxVertices, asset.maxTriangles, MeshletDebugMode.Lit),
            },
            drawData = new MeshletDrawData
            {
                maxScale = scale, renderingLayers = layers, positionOrigin = decode.positionOrigin, positionStep = decode.positionStep,
                uvOrigin = decode.uvOrigin, uvStep = decode.uvStep,
            },
        };
    }

    var shader = ShaderUtil.CreateShaderAsset(
        "Shader \"Hidden/HmsStencilProbe\" { Properties { _Ref(\"\", Int) = 0 } SubShader { Pass { ZTest Always ZWrite Off Cull Off Stencil { Ref [_Ref] Comp Equal }\n" +
        "HLSLPROGRAM\n#pragma vertex vert\n#pragma fragment frag\n" +
        "float4 vert(uint id : SV_VertexID) : SV_Position { float2 uv = float2((id << 1) & 2, id & 2); return float4(uv * 2.0 - 1.0, 0.5, 1.0); }\n" +
        "float4 frag() : SV_Target { return 1.0; }\nENDHLSL } } }", true);
    shader.hideFlags = HideFlags.DontSave;
    temps.Add(shader);
    Material Probe(byte stencil)
    {
        var m = new Material(shader) { hideFlags = HideFlags.DontSave };
        m.SetInt("_Ref", stencil);
        temps.Add(m);
        return m;
    }
    Material probeClear = Probe(ClearStencil), probe1 = Probe(Stencil1), probe2 = Probe(Stencil2);

    // formats: 타깃 번호마다 포맷 (None = 없음). expectDraw = false 면 플러그인이 거절해야 한다
    void Run(string name, GraphicsFormat[] formats, GraphicsFormat depthFormat, byte writeMask, bool expectDraw, int oddSizeTarget = -1)
    {
        bool hasStencil = depthFormat == GraphicsFormat.D32_SFloat_S8_UInt;
        RenderTexture depth = Rt(name + " depth", GraphicsFormat.None, depthFormat, N);
        var targets = new RenderTexture[formats.Length];
        var block = new MeshletGBufferParams { stencilWriteMask = writeMask, flags = MeshletGBufferParams.k_FlagTestPattern };
        for (int i = 0; i < formats.Length; i++)
        {
            if (formats[i] == GraphicsFormat.None) continue;
            targets[i] = Rt($"{name} target {i}", formats[i], GraphicsFormat.None, i == oddSizeTarget ? N / 2 : N);
            block.SetTarget((MeshletGBufferTarget)i, Native(targets[i], false), ViewOf(formats[i]));
        }
        IntPtr depthBuffer = Native(depth, true);

        var cmd = new CommandBuffer { name = "HMS GBuffer Test " + name };
        foreach (RenderTexture t in targets)
        {
            if (t == null) continue;
            cmd.SetRenderTarget(t);
            cmd.ClearRenderTarget(false, true, Color.clear);
        }
        cmd.SetRenderTarget(depth);
        cmd.ClearRenderTarget(hasStencil ? RTClearFlags.DepthStencil : RTClearFlags.Depth, Color.clear, 1f, ClearStencil);
        RenderTexture ProbePass(string label, Material probe)
        {
            RenderTexture mask = Rt($"{name} {label}", GraphicsFormat.R8G8B8A8_UNorm, GraphicsFormat.None, N);
            cmd.SetRenderTarget(mask.colorBuffer, depth.depthBuffer);
            cmd.ClearRenderTarget(false, true, Color.clear);
            cmd.DrawProcedural(Matrix4x4.identity, probe, 0, MeshTopology.Triangles, 3);
            return mask;
        }
        RenderTexture before = hasStencil ? ProbePass("stencil before", probeClear) : null; // Unity 의 마지막 스텐실 참조값 = ClearStencil
        void Issue(MeshletDrawParams p, byte stencilRef)
        {
            block.stencilRef = stencilRef;
            p.depthBuffer = depthBuffer;
            p.colorBuffer1 = NativeEventRing.Write(block);
            cmd.IssuePluginEventAndData(MeshShaderNative.eventFunc, MeshShaderNative.meshletEventId, NativeEventRing.Write(p));
        }
        Issue(Draw(1f, nearZ, Layers1), Ref1);
        Issue(Draw(1.6f, farZ, Layers2), Ref2);
        RenderTexture afterClear = hasStencil ? ProbePass("stencil after", probeClear) : null; // 같은 참조값 — Unity 가 다시 보내지 않으면 플러그인 값 (Ref2) 이 남는다
        RenderTexture after1 = hasStencil ? ProbePass("stencil draw 1", probe1) : null;
        RenderTexture after2 = hasStencil ? ProbePass("stencil draw 2", probe2) : null;

        ulong fails = MeshShaderNative.failCount;
        Graphics.ExecuteCommandBuffer(cmd);
        cmd.Release();
        AsyncGPUReadback.WaitAllRequests();
        for (int i = 0; i < targets.Length; i++)
        {
            if (targets[i] == null || i == oddSizeTarget) continue;
            GraphicsFormat f = targets[i].graphicsFormat;
            float tolerance = i == (int)MeshletGBufferTarget.Depth || i == (int)MeshletGBufferTarget.Lighting || i == (int)MeshletGBufferTarget.RenderingLayers ? 1e-6f : 1f;
            float[] c = Decode(Pixel(targets[i], Center), f), r = Decode(Pixel(targets[i], Ring), f), o = Decode(Pixel(targets[i], Outside), f);
            float[] zero = new float[o.Length];
            float[] wantC = expectDraw ? Expected(i, f, nearZ, Layers1) : zero, wantR = expectDraw ? Expected(i, f, farZ, Layers2) : zero;
            Check(f == formats[i] && Near(c, wantC, tolerance) && Near(r, wantR, tolerance) && Near(o, zero, 0f),
                $"{name}: target {i} {f} center {Text(c)} want {Text(wantC)}, ring {Text(r)} want {Text(wantR)}, outside {Text(o)}");
        }
        ulong newFails = MeshShaderNative.failCount - fails; // 위의 리드백이 렌더 스레드를 기다린 뒤에 읽는다
        Check(expectDraw ? newFails == 0 : newFails > 0, $"{name}: plugin failures {newFails}{(newFails > 0 ? " '" + MeshShaderNative.LastError + "'" : "")}");
        if (!hasStencil) return;
        string Mask(RenderTexture rt)
        {
            char At(int x) => Pixel(rt, x)[0] > 127 ? '1' : '0';
            return $"{At(Center)}{At(Ring)}{At(Outside)}"; // 중앙, 고리, 바깥
        }
        bool written = expectDraw && writeMask != 0;
        string b = Mask(before), a = Mask(afterClear), s1 = Mask(after1), s2 = Mask(after2);
        Check(b == "111", $"{name}: stencil 0x{ClearStencil:X2} before the event at center/ring/outside = {b}, want 111");
        Check(a == (written ? "001" : "111"), $"{name}: stencil 0x{ClearStencil:X2} after = {a}, want {(written ? "001" : "111")}");
        Check(s1 == (written ? "100" : "000"), $"{name}: stencil 0x{Stencil1:X2} (draw 1) = {s1}, want {(written ? "100" : "000")}");
        Check(s2 == (written ? "010" : "000"), $"{name}: stencil 0x{Stencil2:X2} (draw 2) = {s2}, want {(written ? "010" : "000")}");
    }

    const GraphicsFormat None = GraphicsFormat.None, DepthStencil = GraphicsFormat.D32_SFloat_S8_UInt;
    const GraphicsFormat Albedo = GraphicsFormat.R8G8B8A8_SRGB, Specular = GraphicsFormat.R8G8B8A8_UNorm, Normal = GraphicsFormat.R8G8B8A8_SNorm;
    const GraphicsFormat Hdr = GraphicsFormat.B10G11R11_UFloatPack32, Hdr64 = GraphicsFormat.R16G16B16A16_SFloat, Depth = GraphicsFormat.R32_SFloat;
    const GraphicsFormat ShadowMask = GraphicsFormat.B8G8R8A8_UNorm;
    var urp5 = new[] { Albedo, Specular, Normal, Hdr, Depth, None, None };

    log.AppendLine($"Unity {Application.unityVersion}, {MeshShaderNative.dllName}, {SystemInfo.graphicsDeviceName}, reversedZ {reversedZ}, {(packed ? "packed" : "full")} vertices");
    Run("5 targets", urp5, DepthStencil, WriteMask, true);
    Run("rendering layers R8", new[] { Albedo, Specular, Normal, Hdr64, Depth, GraphicsFormat.R8_UInt, None }, DepthStencil, WriteMask, true);
    Run("7 targets, layers R16", new[] { Albedo, Specular, Normal, Hdr, Depth, GraphicsFormat.R16_UInt, ShadowMask }, DepthStencil, WriteMask, true);
    Run("7 targets, layers R32", new[] { Albedo, Specular, Normal, Hdr64, Depth, GraphicsFormat.R32_UInt, ShadowMask }, DepthStencil, WriteMask, true);
    Run("shadow mask, 5 empty", new[] { Albedo, Specular, Normal, Hdr, Depth, None, ShadowMask }, DepthStencil, WriteMask, true);
    Run("stencil mask 0", urp5, DepthStencil, 0, true);
    Run("no stencil format", urp5, GraphicsFormat.D32_SFloat, 0, true);
    Run("refuse: stencil without stencil buffer", urp5, GraphicsFormat.D32_SFloat, WriteMask, false);
    Run("refuse: target size", urp5, DepthStencil, WriteMask, false, 2);
}
catch (Exception e)
{
    Check(false, e.ToString());
}
finally
{
    if (gpuAsset != null)
        gpuType.GetMethod("Release", Any).Invoke(gpuAsset, null);
    for (int i = temps.Count - 1; i >= 0; i--)
        if (temps[i] != null)
        {
            if (temps[i] is RenderTexture rt) rt.Release();
            Object.DestroyImmediate(temps[i]);
        }
}
return (failed == 0 ? "PASS" : $"FAIL ({failed})") + "\n" + log;

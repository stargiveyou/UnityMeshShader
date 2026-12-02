// TessPoC (2026-11-27): AS / MS 프로그래머블 테셀레이션 vs 하드웨어 테셀레이션 vs 미리 쪼갠 meshlet — 독립 실행 D3D12 측정 프로그램.
// Unity 와 무관하게 자기 장치를 만들어 오프스크린 1920x1080 에 그리고 GPU 타임스탬프 / 파이프라인 통계를 잰다.
//   tess_poc.exe <meshlet.bin> <shader 폴더 (*.cso)> <출력 폴더> [-debug]
// 입력 .bin 은 exportMeshlets.cs (unity script eval) 가 만든다. 셰이더는 tess_poc.hlsl (build.bat 가 DXC 로 컴파일).
#define NOMINMAX
#include <windows.h>
#include <d3d12.h>
#include <dxgi1_6.h>
#include <DirectXMath.h>
#include <wrl/client.h>
#include <algorithm>
#include <chrono>
#include <cmath>
#include <cstdarg>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <string>
#include <unordered_map>
#include <vector>
#include "meshoptimizer.h"

using Microsoft::WRL::ComPtr;
using namespace DirectX;

static const UINT kWidth = 1920, kHeight = 1080;
static const float kFovY = 60.0f * 3.14159265f / 180.0f;
static const float kNear = 0.1f, kFar = 5000.0f;
enum : uint32_t { FLAG_SNAP = 1, FLAG_CULL = 2, FLAG_COLOR = 4, FLAG_NODISP = 8 };
enum Mode { MODE_MS_TESS, MODE_HW_TESS, MODE_STATIC, MODE_MS_TESS2, MODE_MS_TESS3, MODE_COUNT };
static const char* kModeNames[] = { "AS/MS tess v1 (naive)", "HW tess (HS/DS)", "pre-tessellated meshlets", "AS/MS tess v2 (tri-parallel)", "AS/MS tess v3 (64-out)" };

struct Vertex { float pos[3]; float nrm[3]; float tangent[4]; float uv[2]; };
struct SVertex { float pos[3]; float nrm[3]; };
struct Meshlet { uint32_t vertexOffset, vertexCount, triangleOffset, triangleCount; };
struct MeshletExt { float center[3]; float radius; float maxEdge; float pad[3]; };
struct Instance { float r0[4], r1[4], r2[4]; };

struct FrameConsts
{
    XMFLOAT4X4 viewProj;
    XMFLOAT4 frustum[4];
    XMFLOAT3 cameraPos; float projScale;
    float targetPx; uint32_t maxFactor, uniformFactor, meshletCount;
    float amplitude, frequency; uint32_t flags, pad0;
    XMFLOAT3 lightDir; float nearPlane;
};

struct GpuMesh
{
    ComPtr<ID3D12Resource> vertices, meshlets, meshletVertices, meshletTriangles, exts, indices;
    uint32_t meshletCount = 0, vertexCount = 0, indexCount = 0;
    uint64_t triangles = 0, bytes = 0;
    UINT vertexStride = 0;
};

static ComPtr<ID3D12Device2> g_device;
static ComPtr<ID3D12CommandQueue> g_queue;
static ComPtr<ID3D12CommandAllocator> g_alloc;
static ComPtr<ID3D12GraphicsCommandList6> g_list;
static ComPtr<ID3D12Fence> g_fence;
static HANDLE g_fenceEvent;
static UINT64 g_fenceValue = 0;
static ComPtr<ID3D12RootSignature> g_rootSig;
static ComPtr<ID3D12PipelineState> g_pso[MODE_COUNT];
static ComPtr<ID3D12Resource> g_rt, g_depth, g_cb, g_queryReadback, g_imageReadback, g_instances, g_tables;
static ComPtr<ID3D12DescriptorHeap> g_rtvHeap, g_dsvHeap;
static ComPtr<ID3D12QueryHeap> g_tsHeap, g_statsHeap;
static void* g_cbPtr = nullptr;
static UINT64 g_tsFrequency = 1;
static D3D12_PLACED_SUBRESOURCE_FOOTPRINT g_imageFootprint;
static std::vector<ComPtr<ID3D12Resource>> g_pendingUploads;
static FILE* g_log = nullptr;

static void Log(const char* fmt, ...)
{
    char buf[4096];
    va_list ap; va_start(ap, fmt); vsnprintf(buf, sizeof(buf), fmt, ap); va_end(ap);
    printf("%s", buf); fflush(stdout);
    if (g_log) { fputs(buf, g_log); fflush(g_log); }
}

static void Check(HRESULT hr, const char* what)
{
    if (SUCCEEDED(hr)) return;
    Log("FAILED %s: 0x%08lX\n", what, (unsigned long)hr);
    if (g_device)
    {
        ComPtr<ID3D12InfoQueue> q;
        if (SUCCEEDED(g_device.As(&q)))
            for (UINT64 i = 0; i < q->GetNumStoredMessages() && i < 20; i++)
            {
                SIZE_T len = 0; q->GetMessage(i, nullptr, &len);
                std::vector<char> mem(len);
                auto* msg = reinterpret_cast<D3D12_MESSAGE*>(mem.data());
                q->GetMessage(i, msg, &len);
                Log("  d3d12: %s\n", msg->pDescription);
            }
    }
    exit(1);
}

static int DumpMessages()
{
    ComPtr<ID3D12InfoQueue> q;
    if (FAILED(g_device.As(&q))) return 0;
    int n = (int)q->GetNumStoredMessages();
    for (int i = 0; i < n && i < 30; i++)
    {
        SIZE_T len = 0; q->GetMessage(i, nullptr, &len);
        std::vector<char> mem(len);
        auto* msg = reinterpret_cast<D3D12_MESSAGE*>(mem.data());
        q->GetMessage(i, msg, &len);
        Log("  d3d12 [%d]: %s\n", (int)msg->Severity, msg->pDescription);
    }
    q->ClearStoredMessages();
    return n;
}

static std::vector<uint8_t> ReadFile(const std::string& path)
{
    FILE* f = fopen(path.c_str(), "rb");
    if (!f) { Log("cannot open %s\n", path.c_str()); exit(1); }
    fseek(f, 0, SEEK_END); long n = ftell(f); fseek(f, 0, SEEK_SET);
    std::vector<uint8_t> d(n);
    fread(d.data(), 1, n, f); fclose(f);
    return d;
}

static void WaitGpu()
{
    Check(g_queue->Signal(g_fence.Get(), ++g_fenceValue), "Signal");
    if (g_fence->GetCompletedValue() < g_fenceValue)
    {
        g_fence->SetEventOnCompletion(g_fenceValue, g_fenceEvent);
        WaitForSingleObject(g_fenceEvent, INFINITE);
    }
}

static D3D12_RESOURCE_DESC BufferDesc(UINT64 bytes)
{
    D3D12_RESOURCE_DESC d{};
    d.Dimension = D3D12_RESOURCE_DIMENSION_BUFFER; d.Width = std::max<UINT64>(bytes, 16); d.Height = 1; d.DepthOrArraySize = 1; d.MipLevels = 1;
    d.SampleDesc.Count = 1; d.Layout = D3D12_TEXTURE_LAYOUT_ROW_MAJOR;
    return d;
}

static ComPtr<ID3D12Resource> CreateBuffer(UINT64 bytes, D3D12_HEAP_TYPE heap, D3D12_RESOURCE_STATES state)
{
    D3D12_HEAP_PROPERTIES hp{}; hp.Type = heap;
    D3D12_RESOURCE_DESC d = BufferDesc(bytes);
    ComPtr<ID3D12Resource> r;
    Check(g_device->CreateCommittedResource(&hp, D3D12_HEAP_FLAG_NONE, &d, state, nullptr, IID_PPV_ARGS(&r)), "CreateBuffer");
    return r;
}

// 기본 힙 버퍼 + 업로드 복사 (g_list 가 열려 있어야 한다). 버퍼는 COMMON 에서 읽기 상태로 암묵 승격된다.
static ComPtr<ID3D12Resource> UploadBuffer(const void* data, UINT64 bytes)
{
    auto dst = CreateBuffer(bytes, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_STATE_COMMON);
    auto src = CreateBuffer(bytes, D3D12_HEAP_TYPE_UPLOAD, D3D12_RESOURCE_STATE_GENERIC_READ);
    void* p = nullptr;
    Check(src->Map(0, nullptr, &p), "Map upload");
    memcpy(p, data, bytes);
    src->Unmap(0, nullptr);
    g_list->CopyBufferRegion(dst.Get(), 0, src.Get(), 0, bytes);
    g_pendingUploads.push_back(src);
    return dst;
}

static void BeginSetup()
{
    Check(g_alloc->Reset(), "alloc reset");
    Check(g_list->Reset(g_alloc.Get(), nullptr), "list reset");
}

static void EndSetup()
{
    Check(g_list->Close(), "close");
    ID3D12CommandList* lists[] = { g_list.Get() };
    g_queue->ExecuteCommandLists(1, lists);
    WaitGpu();
    g_pendingUploads.clear();
}

// ---------------------------------------------------------------------------
// 파이프라인
// ---------------------------------------------------------------------------
template <typename T, D3D12_PIPELINE_STATE_SUBOBJECT_TYPE Type>
struct alignas(void*) Sub
{
    D3D12_PIPELINE_STATE_SUBOBJECT_TYPE type = Type;
    T value{};
};

struct MeshPsoStream
{
    Sub<ID3D12RootSignature*, D3D12_PIPELINE_STATE_SUBOBJECT_TYPE_ROOT_SIGNATURE> rootSig;
    Sub<D3D12_SHADER_BYTECODE, D3D12_PIPELINE_STATE_SUBOBJECT_TYPE_AS> as;
    Sub<D3D12_SHADER_BYTECODE, D3D12_PIPELINE_STATE_SUBOBJECT_TYPE_MS> ms;
    Sub<D3D12_SHADER_BYTECODE, D3D12_PIPELINE_STATE_SUBOBJECT_TYPE_PS> ps;
    Sub<D3D12_BLEND_DESC, D3D12_PIPELINE_STATE_SUBOBJECT_TYPE_BLEND> blend;
    Sub<UINT, D3D12_PIPELINE_STATE_SUBOBJECT_TYPE_SAMPLE_MASK> sampleMask;
    Sub<D3D12_RASTERIZER_DESC, D3D12_PIPELINE_STATE_SUBOBJECT_TYPE_RASTERIZER> raster;
    Sub<D3D12_DEPTH_STENCIL_DESC, D3D12_PIPELINE_STATE_SUBOBJECT_TYPE_DEPTH_STENCIL> depth;
    Sub<D3D12_RT_FORMAT_ARRAY, D3D12_PIPELINE_STATE_SUBOBJECT_TYPE_RENDER_TARGET_FORMATS> rtFormats;
    Sub<DXGI_FORMAT, D3D12_PIPELINE_STATE_SUBOBJECT_TYPE_DEPTH_STENCIL_FORMAT> dsFormat;
    Sub<DXGI_SAMPLE_DESC, D3D12_PIPELINE_STATE_SUBOBJECT_TYPE_SAMPLE_DESC> sample;
};

static D3D12_BLEND_DESC BlendOpaque()
{
    D3D12_BLEND_DESC b{};
    b.RenderTarget[0].RenderTargetWriteMask = D3D12_COLOR_WRITE_ENABLE_ALL;
    return b;
}
static D3D12_RASTERIZER_DESC RasterNoCull()
{
    D3D12_RASTERIZER_DESC r{};
    r.FillMode = D3D12_FILL_MODE_SOLID; r.CullMode = D3D12_CULL_MODE_NONE; r.DepthClipEnable = TRUE;
    return r;
}
static D3D12_DEPTH_STENCIL_DESC DepthLess()
{
    D3D12_DEPTH_STENCIL_DESC d{};
    d.DepthEnable = TRUE; d.DepthWriteMask = D3D12_DEPTH_WRITE_MASK_ALL; d.DepthFunc = D3D12_COMPARISON_FUNC_LESS;
    return d;
}

static ComPtr<ID3D12PipelineState> CreateMeshPso(const std::vector<uint8_t>& as, const std::vector<uint8_t>& ms, const std::vector<uint8_t>& ps)
{
    MeshPsoStream s;
    s.rootSig.value = g_rootSig.Get();
    s.as.value = { as.data(), as.size() };
    s.ms.value = { ms.data(), ms.size() };
    s.ps.value = { ps.data(), ps.size() };
    s.blend.value = BlendOpaque();
    s.sampleMask.value = UINT_MAX;
    s.raster.value = RasterNoCull();
    s.depth.value = DepthLess();
    s.rtFormats.value.NumRenderTargets = 1;
    s.rtFormats.value.RTFormats[0] = DXGI_FORMAT_R8G8B8A8_UNORM;
    s.dsFormat.value = DXGI_FORMAT_D32_FLOAT;
    s.sample.value = { 1, 0 };
    D3D12_PIPELINE_STATE_STREAM_DESC desc{ sizeof(s), &s };
    ComPtr<ID3D12PipelineState> pso;
    Check(g_device->CreatePipelineState(&desc, IID_PPV_ARGS(&pso)), "CreatePipelineState (mesh)");
    return pso;
}

static void CreateDeviceObjects(const std::string& shaderDir, bool debug)
{
    if (debug)
    {
        ComPtr<ID3D12Debug> dbg;
        if (SUCCEEDED(D3D12GetDebugInterface(IID_PPV_ARGS(&dbg)))) dbg->EnableDebugLayer();
    }
    ComPtr<IDXGIFactory6> factory;
    Check(CreateDXGIFactory1(IID_PPV_ARGS(&factory)), "CreateDXGIFactory1");
    ComPtr<IDXGIAdapter1> adapter;
    Check(factory->EnumAdapterByGpuPreference(0, DXGI_GPU_PREFERENCE_HIGH_PERFORMANCE, IID_PPV_ARGS(&adapter)), "EnumAdapter");
    DXGI_ADAPTER_DESC1 ad{}; adapter->GetDesc1(&ad);
    Check(D3D12CreateDevice(adapter.Get(), D3D_FEATURE_LEVEL_12_0, IID_PPV_ARGS(&g_device)), "D3D12CreateDevice");
    D3D12_FEATURE_DATA_D3D12_OPTIONS7 o7{};
    g_device->CheckFeatureSupport(D3D12_FEATURE_D3D12_OPTIONS7, &o7, sizeof(o7));
    Log("adapter: %ls, MeshShaderTier %d, debug layer %s\n", ad.Description, (int)o7.MeshShaderTier, debug ? "on" : "off");
    if (o7.MeshShaderTier == D3D12_MESH_SHADER_TIER_NOT_SUPPORTED) { Log("mesh shaders not supported\n"); exit(1); }

    D3D12_COMMAND_QUEUE_DESC qd{}; qd.Type = D3D12_COMMAND_LIST_TYPE_DIRECT;
    Check(g_device->CreateCommandQueue(&qd, IID_PPV_ARGS(&g_queue)), "CreateCommandQueue");
    Check(g_device->CreateCommandAllocator(D3D12_COMMAND_LIST_TYPE_DIRECT, IID_PPV_ARGS(&g_alloc)), "CreateCommandAllocator");
    Check(g_device->CreateCommandList(0, D3D12_COMMAND_LIST_TYPE_DIRECT, g_alloc.Get(), nullptr, IID_PPV_ARGS(&g_list)), "CreateCommandList");
    g_list->Close();
    Check(g_device->CreateFence(0, D3D12_FENCE_FLAG_NONE, IID_PPV_ARGS(&g_fence)), "CreateFence");
    g_fenceEvent = CreateEventW(nullptr, FALSE, FALSE, nullptr);
    g_queue->GetTimestampFrequency(&g_tsFrequency);

    // 루트 시그니처: b0 + t0..t6 (전부 루트 디스크립터)
    D3D12_ROOT_PARAMETER params[9]{};
    params[0].ParameterType = D3D12_ROOT_PARAMETER_TYPE_CBV;
    for (int i = 1; i < 9; i++)
    {
        params[i].ParameterType = D3D12_ROOT_PARAMETER_TYPE_SRV;
        params[i].Descriptor.ShaderRegister = i - 1;
    }
    D3D12_ROOT_SIGNATURE_DESC rd{};
    rd.NumParameters = 9; rd.pParameters = params;
    rd.Flags = D3D12_ROOT_SIGNATURE_FLAG_ALLOW_INPUT_ASSEMBLER_INPUT_LAYOUT;
    ComPtr<ID3DBlob> blob, err;
    HRESULT hr = D3D12SerializeRootSignature(&rd, D3D_ROOT_SIGNATURE_VERSION_1_0, &blob, &err);
    if (FAILED(hr)) { Log("root signature: %s\n", err ? (const char*)err->GetBufferPointer() : "?"); exit(1); }
    Check(g_device->CreateRootSignature(0, blob->GetBufferPointer(), blob->GetBufferSize(), IID_PPV_ARGS(&g_rootSig)), "CreateRootSignature");

    auto load = [&](const char* name) { return ReadFile(shaderDir + "\\" + name + ".cso"); };
    auto ps = load("PSMain");
    g_pso[MODE_MS_TESS] = CreateMeshPso(load("ASTess"), load("MSTess"), ps);
    g_pso[MODE_STATIC] = CreateMeshPso(load("ASStatic"), load("MSStatic"), ps);
    g_pso[MODE_MS_TESS2] = CreateMeshPso(load("ASTess2"), load("MSTess2"), ps);
    g_pso[MODE_MS_TESS3] = CreateMeshPso(load("ASTess3"), load("MSTess3"), ps);
    {
        auto vs = load("VSTess"), hs = load("HSTess"), ds = load("DSTess");
        D3D12_INPUT_ELEMENT_DESC layout[] = {
            { "POSITION", 0, DXGI_FORMAT_R32G32B32_FLOAT, 0, 0, D3D12_INPUT_CLASSIFICATION_PER_VERTEX_DATA, 0 },
            { "NORMAL", 0, DXGI_FORMAT_R32G32B32_FLOAT, 0, 12, D3D12_INPUT_CLASSIFICATION_PER_VERTEX_DATA, 0 },
        };
        D3D12_GRAPHICS_PIPELINE_STATE_DESC d{};
        d.pRootSignature = g_rootSig.Get();
        d.VS = { vs.data(), vs.size() }; d.HS = { hs.data(), hs.size() }; d.DS = { ds.data(), ds.size() }; d.PS = { ps.data(), ps.size() };
        d.BlendState = BlendOpaque(); d.SampleMask = UINT_MAX; d.RasterizerState = RasterNoCull(); d.DepthStencilState = DepthLess();
        d.InputLayout = { layout, 2 };
        d.PrimitiveTopologyType = D3D12_PRIMITIVE_TOPOLOGY_TYPE_PATCH;
        d.NumRenderTargets = 1; d.RTVFormats[0] = DXGI_FORMAT_R8G8B8A8_UNORM; d.DSVFormat = DXGI_FORMAT_D32_FLOAT;
        d.SampleDesc = { 1, 0 };
        Check(g_device->CreateGraphicsPipelineState(&d, IID_PPV_ARGS(&g_pso[MODE_HW_TESS])), "CreateGraphicsPipelineState (HS/DS)");
    }

    // 렌더 타깃 / 깊이
    D3D12_HEAP_PROPERTIES hp{}; hp.Type = D3D12_HEAP_TYPE_DEFAULT;
    D3D12_RESOURCE_DESC td{};
    td.Dimension = D3D12_RESOURCE_DIMENSION_TEXTURE2D; td.Width = kWidth; td.Height = kHeight; td.DepthOrArraySize = 1; td.MipLevels = 1;
    td.SampleDesc.Count = 1; td.Format = DXGI_FORMAT_R8G8B8A8_UNORM; td.Flags = D3D12_RESOURCE_FLAG_ALLOW_RENDER_TARGET;
    D3D12_CLEAR_VALUE cv{}; cv.Format = td.Format; cv.Color[0] = 1.0f; cv.Color[1] = 0.0f; cv.Color[2] = 1.0f; cv.Color[3] = 1.0f;
    Check(g_device->CreateCommittedResource(&hp, D3D12_HEAP_FLAG_NONE, &td, D3D12_RESOURCE_STATE_RENDER_TARGET, &cv, IID_PPV_ARGS(&g_rt)), "create RT");
    UINT64 imageBytes = 0;
    g_device->GetCopyableFootprints(&td, 0, 1, 0, &g_imageFootprint, nullptr, nullptr, &imageBytes);
    g_imageReadback = CreateBuffer(imageBytes, D3D12_HEAP_TYPE_READBACK, D3D12_RESOURCE_STATE_COPY_DEST);
    td.Format = DXGI_FORMAT_D32_FLOAT; td.Flags = D3D12_RESOURCE_FLAG_ALLOW_DEPTH_STENCIL;
    D3D12_CLEAR_VALUE dv{}; dv.Format = td.Format; dv.DepthStencil.Depth = 1.0f;
    Check(g_device->CreateCommittedResource(&hp, D3D12_HEAP_FLAG_NONE, &td, D3D12_RESOURCE_STATE_DEPTH_WRITE, &dv, IID_PPV_ARGS(&g_depth)), "create depth");
    D3D12_DESCRIPTOR_HEAP_DESC hd{}; hd.NumDescriptors = 1; hd.Type = D3D12_DESCRIPTOR_HEAP_TYPE_RTV;
    Check(g_device->CreateDescriptorHeap(&hd, IID_PPV_ARGS(&g_rtvHeap)), "rtv heap");
    hd.Type = D3D12_DESCRIPTOR_HEAP_TYPE_DSV;
    Check(g_device->CreateDescriptorHeap(&hd, IID_PPV_ARGS(&g_dsvHeap)), "dsv heap");
    g_device->CreateRenderTargetView(g_rt.Get(), nullptr, g_rtvHeap->GetCPUDescriptorHandleForHeapStart());
    g_device->CreateDepthStencilView(g_depth.Get(), nullptr, g_dsvHeap->GetCPUDescriptorHandleForHeapStart());

    g_cb = CreateBuffer(256, D3D12_HEAP_TYPE_UPLOAD, D3D12_RESOURCE_STATE_GENERIC_READ);
    Check(g_cb->Map(0, nullptr, &g_cbPtr), "map cb");
    D3D12_QUERY_HEAP_DESC qh{}; qh.Type = D3D12_QUERY_HEAP_TYPE_TIMESTAMP; qh.Count = 2;
    Check(g_device->CreateQueryHeap(&qh, IID_PPV_ARGS(&g_tsHeap)), "ts heap");
    qh.Type = D3D12_QUERY_HEAP_TYPE_PIPELINE_STATISTICS; qh.Count = 1;
    Check(g_device->CreateQueryHeap(&qh, IID_PPV_ARGS(&g_statsHeap)), "stats heap");
    g_queryReadback = CreateBuffer(256, D3D12_HEAP_TYPE_READBACK, D3D12_RESOURCE_STATE_COPY_DEST);
}

// ---------------------------------------------------------------------------
// 메시
// ---------------------------------------------------------------------------
struct SourceMesh
{
    std::vector<Vertex> vertices;
    std::vector<Meshlet> meshlets;
    std::vector<uint32_t> meshletVertices, meshletTriangles;
    std::vector<uint32_t> indices;     // 펼친 삼각형 (하드웨어 테셀레이션 / CPU 분할용)
    XMFLOAT3 boundsMin, boundsMax;
    double avgEdge = 0;
};

static SourceMesh LoadSource(const std::string& path)
{
    auto d = ReadFile(path);
    const uint32_t* h = reinterpret_cast<const uint32_t*>(d.data());
    if (h[0] != 0x58534D48u) { Log("bad magic in %s\n", path.c_str()); exit(1); }
    SourceMesh m;
    const uint8_t* p = d.data() + 20;
    m.vertices.resize(h[1]); memcpy(m.vertices.data(), p, h[1] * sizeof(Vertex)); p += h[1] * sizeof(Vertex);
    m.meshlets.resize(h[2]); memcpy(m.meshlets.data(), p, h[2] * sizeof(Meshlet)); p += h[2] * sizeof(Meshlet);
    m.meshletVertices.resize(h[3]); memcpy(m.meshletVertices.data(), p, h[3] * 4); p += h[3] * 4;
    m.meshletTriangles.resize(h[4]); memcpy(m.meshletTriangles.data(), p, h[4] * 4);
    m.boundsMin = { 1e30f, 1e30f, 1e30f }; m.boundsMax = { -1e30f, -1e30f, -1e30f };
    double edgeSum = 0; uint64_t edges = 0;
    for (const Meshlet& ml : m.meshlets)
        for (uint32_t t = 0; t < ml.triangleCount; t++)
        {
            uint32_t packed = m.meshletTriangles[ml.triangleOffset + t];
            uint32_t idx[3];
            for (int k = 0; k < 3; k++)
            {
                idx[k] = m.meshletVertices[ml.vertexOffset + ((packed >> (8 * k)) & 0xFF)];
                m.indices.push_back(idx[k]);
                const float* q = m.vertices[idx[k]].pos;
                m.boundsMin = { std::min(m.boundsMin.x, q[0]), std::min(m.boundsMin.y, q[1]), std::min(m.boundsMin.z, q[2]) };
                m.boundsMax = { std::max(m.boundsMax.x, q[0]), std::max(m.boundsMax.y, q[1]), std::max(m.boundsMax.z, q[2]) };
            }
            for (int k = 0; k < 3; k++)
            {
                const float* a = m.vertices[idx[k]].pos; const float* b = m.vertices[idx[(k + 1) % 3]].pos;
                edgeSum += sqrt((a[0] - b[0]) * (a[0] - b[0]) + (a[1] - b[1]) * (a[1] - b[1]) + (a[2] - b[2]) * (a[2] - b[2])); edges++;
            }
        }
    m.avgEdge = edgeSum / std::max<uint64_t>(edges, 1);
    return m;
}

template <typename V>
static std::vector<MeshletExt> ComputeExts(const std::vector<V>& verts, const std::vector<Meshlet>& meshlets,
                                           const std::vector<uint32_t>& mv, const std::vector<uint32_t>& mt)
{
    std::vector<MeshletExt> exts(meshlets.size());
    for (size_t i = 0; i < meshlets.size(); i++)
    {
        const Meshlet& ml = meshlets[i];
        double c[3] = { 0, 0, 0 };
        for (uint32_t v = 0; v < ml.vertexCount; v++)
            for (int k = 0; k < 3; k++) c[k] += verts[mv[ml.vertexOffset + v]].pos[k];
        for (int k = 0; k < 3; k++) c[k] /= std::max(1u, ml.vertexCount);
        float r = 0;
        for (uint32_t v = 0; v < ml.vertexCount; v++)
        {
            const float* p = verts[mv[ml.vertexOffset + v]].pos;
            r = std::max(r, (float)sqrt((p[0] - c[0]) * (p[0] - c[0]) + (p[1] - c[1]) * (p[1] - c[1]) + (p[2] - c[2]) * (p[2] - c[2])));
        }
        float maxEdge = 0;
        for (uint32_t t = 0; t < ml.triangleCount; t++)
        {
            uint32_t packed = mt[ml.triangleOffset + t];
            for (int k = 0; k < 3; k++)
            {
                const float* a = verts[mv[ml.vertexOffset + ((packed >> (8 * k)) & 0xFF)]].pos;
                const float* b = verts[mv[ml.vertexOffset + ((packed >> (8 * ((k + 1) % 3))) & 0xFF)]].pos;
                maxEdge = std::max(maxEdge, (float)sqrt((a[0] - b[0]) * (a[0] - b[0]) + (a[1] - b[1]) * (a[1] - b[1]) + (a[2] - b[2]) * (a[2] - b[2])));
            }
        }
        exts[i] = { { (float)c[0], (float)c[1], (float)c[2] }, r * 1.0001f + 1e-5f, maxEdge, { 0, 0, 0 } };
    }
    return exts;
}

static GpuMesh UploadSource(const SourceMesh& m)
{
    GpuMesh g;
    auto exts = ComputeExts(m.vertices, m.meshlets, m.meshletVertices, m.meshletTriangles);
    g.vertices = UploadBuffer(m.vertices.data(), m.vertices.size() * sizeof(Vertex));
    g.meshlets = UploadBuffer(m.meshlets.data(), m.meshlets.size() * sizeof(Meshlet));
    g.meshletVertices = UploadBuffer(m.meshletVertices.data(), m.meshletVertices.size() * 4);
    g.meshletTriangles = UploadBuffer(m.meshletTriangles.data(), m.meshletTriangles.size() * 4);
    g.exts = UploadBuffer(exts.data(), exts.size() * sizeof(MeshletExt));
    g.indices = UploadBuffer(m.indices.data(), m.indices.size() * 4);
    g.meshletCount = (uint32_t)m.meshlets.size(); g.vertexCount = (uint32_t)m.vertices.size(); g.indexCount = (uint32_t)m.indices.size();
    g.triangles = m.indices.size() / 3; g.vertexStride = sizeof(Vertex);
    g.bytes = m.vertices.size() * sizeof(Vertex) + m.meshlets.size() * sizeof(Meshlet) + (m.meshletVertices.size() + m.meshletTriangles.size()) * 4 + exts.size() * sizeof(MeshletExt);
    return g;
}

static float HeightCpu(const float* p, float amplitude, float frequency)
{
    float x = p[0] * frequency, y = p[1] * frequency, z = p[2] * frequency;
    float h = 0.55f * sinf(x + 1.3f * sinf(z * 0.7f)) * cosf(y * 1.1f)
            + 0.30f * sinf(2.3f * y + x) * sinf(2.1f * z)
            + 0.15f * sinf(4.7f * x) * sinf(4.3f * y) * sinf(4.9f * z);
    return amplitude * h;
}

struct PosKey
{
    uint32_t x, y, z;
    bool operator==(const PosKey& o) const { return x == o.x && y == o.y && z == o.z; }
};
struct PosKeyHash
{
    size_t operator()(const PosKey& k) const
    {
        uint64_t h = k.x * 0x9E3779B97F4A7C15ull;
        h ^= (k.y + 0x7F4A7C15u) * 0xC2B2AE3D27D4EB4Full; h = (h << 31) | (h >> 33);
        h ^= (k.z + 0x165667B1u) * 0xD6E8FEB86659FD93ull;
        return (size_t)(h ^ (h >> 29));
    }
};

static bool CanonLess(const float* a, const float* b)
{
    if (a[0] != b[0]) return a[0] < b[0];
    if (a[1] != b[1]) return a[1] < b[1];
    return a[2] < b[2];
}

// 빌드 시점 테셀레이션 기준: 삼각형마다 N 분할 (변 정점은 셰이더와 같은 사전순 보간 → 비트까지 같아 정확히 용접됨) + 변위 → meshopt meshlet (64 / 124)
static GpuMesh BuildStatic(const SourceMesh& src, uint32_t N, float amplitude, float frequency, double* buildSeconds)
{
    auto t0 = std::chrono::high_resolution_clock::now();
    std::vector<SVertex> verts;
    std::vector<uint32_t> indices;
    std::unordered_map<PosKey, uint32_t, PosKeyHash> weld;
    size_t triCount = src.indices.size() / 3;
    weld.reserve(triCount * N * N / 2 + 1024);
    indices.reserve(triCount * N * N * 3);
    uint32_t vpt = (N + 1) * (N + 2) / 2;
    std::vector<uint32_t> grid(vpt);
    for (size_t t = 0; t < triCount; t++)
    {
        const Vertex* V[3] = { &src.vertices[src.indices[t * 3]], &src.vertices[src.indices[t * 3 + 1]], &src.vertices[src.indices[t * 3 + 2]] };
        for (uint32_t r = 0, k = 0; r <= N; r++)
            for (uint32_t c = 0; c <= r; c++, k++)
            {
                uint32_t w[3] = { N - r, r - c, c };
                float pos[3], nrm[3];
                int zero = w[0] == 0 ? 0 : w[1] == 0 ? 1 : w[2] == 0 ? 2 : -1;
                int full = w[0] == N ? 0 : w[1] == N ? 1 : w[2] == N ? 2 : -1;
                if (full >= 0) { memcpy(pos, V[full]->pos, 12); memcpy(nrm, V[full]->nrm, 12); }
                else if (zero >= 0)
                {
                    int ia = (zero + 1) % 3, ib = (zero + 2) % 3;
                    if (ia > ib) std::swap(ia, ib);
                    const Vertex* P = V[ia]; const Vertex* Q = V[ib]; uint32_t i = w[ib];
                    if (CanonLess(Q->pos, P->pos)) { std::swap(P, Q); i = N - i; }
                    float tt = (float)i / (float)N;
                    for (int a = 0; a < 3; a++) { pos[a] = P->pos[a] * (1.0f - tt) + Q->pos[a] * tt; nrm[a] = P->nrm[a] * (1.0f - tt) + Q->nrm[a] * tt; }
                }
                else
                {
                    float inv = 1.0f / (float)N;
                    for (int a = 0; a < 3; a++)
                    {
                        pos[a] = (V[0]->pos[a] * (w[0] * inv) + V[1]->pos[a] * (w[1] * inv)) + V[2]->pos[a] * (w[2] * inv);
                        nrm[a] = (V[0]->nrm[a] * (w[0] * inv) + V[1]->nrm[a] * (w[1] * inv)) + V[2]->nrm[a] * (w[2] * inv);
                    }
                }
                PosKey key; memcpy(&key, pos, 12);
                if (pos[0] == 0) key.x = 0; if (pos[1] == 0) key.y = 0; if (pos[2] == 0) key.z = 0;   // -0 == +0
                auto it = weld.find(key);
                uint32_t index;
                if (it == weld.end())
                {
                    index = (uint32_t)verts.size();
                    weld.emplace(key, index);
                    verts.push_back({ { pos[0], pos[1], pos[2] }, { 0, 0, 0 } });
                }
                else index = it->second;
                for (int a = 0; a < 3; a++) verts[index].nrm[a] += nrm[a];
                grid[k] = index;
            }
        for (uint32_t r = 0; r < N; r++)
            for (uint32_t c = 0; c < 2 * r + 1; c++)
            {
                uint32_t row0 = r * (r + 1) / 2, row1 = (r + 1) * (r + 2) / 2, k = c >> 1;
                if ((c & 1) == 0) { indices.push_back(grid[row0 + k]); indices.push_back(grid[row1 + k]); indices.push_back(grid[row1 + k + 1]); }
                else { indices.push_back(grid[row0 + k]); indices.push_back(grid[row1 + k + 1]); indices.push_back(grid[row0 + k + 1]); }
            }
    }
    weld = {};
    for (SVertex& v : verts)
    {
        float len = sqrtf(v.nrm[0] * v.nrm[0] + v.nrm[1] * v.nrm[1] + v.nrm[2] * v.nrm[2]);
        if (len > 1e-12f) for (int a = 0; a < 3; a++) v.nrm[a] /= len;
        float h = HeightCpu(v.pos, amplitude, frequency);
        for (int a = 0; a < 3; a++) v.pos[a] += v.nrm[a] * h;
    }

    const size_t kMaxVerts = 64, kMaxTris = 124;
    size_t maxMeshlets = meshopt_buildMeshletsBound(indices.size(), kMaxVerts, kMaxTris);
    std::vector<meshopt_Meshlet> mm(maxMeshlets);
    std::vector<uint32_t> mv(maxMeshlets * kMaxVerts);
    std::vector<uint8_t> mt8(maxMeshlets * kMaxTris * 3);
    size_t count = meshopt_buildMeshlets(mm.data(), mv.data(), mt8.data(), indices.data(), indices.size(), verts[0].pos, verts.size(), sizeof(SVertex), kMaxVerts, kMaxTris, 0.0f);
    mm.resize(count);
    std::vector<Meshlet> meshlets(count);
    std::vector<uint32_t> mt;
    mt.reserve(indices.size() / 3);
    for (size_t i = 0; i < count; i++)
    {
        meshlets[i] = { mm[i].vertex_offset, mm[i].vertex_count, (uint32_t)mt.size(), mm[i].triangle_count };
        for (uint32_t t = 0; t < mm[i].triangle_count; t++)
        {
            const uint8_t* q = &mt8[mm[i].triangle_offset + t * 3];
            mt.push_back(q[0] | (q[1] << 8) | (q[2] << 16));
        }
    }
    mv.resize(mm.back().vertex_offset + mm.back().vertex_count);
    auto exts = ComputeExts(verts, meshlets, mv, mt);
    *buildSeconds = std::chrono::duration<double>(std::chrono::high_resolution_clock::now() - t0).count();

    GpuMesh g;
    BeginSetup();
    g.vertices = UploadBuffer(verts.data(), verts.size() * sizeof(SVertex));
    g.meshlets = UploadBuffer(meshlets.data(), meshlets.size() * sizeof(Meshlet));
    g.meshletVertices = UploadBuffer(mv.data(), mv.size() * 4);
    g.meshletTriangles = UploadBuffer(mt.data(), mt.size() * 4);
    g.exts = UploadBuffer(exts.data(), exts.size() * sizeof(MeshletExt));
    EndSetup();
    g.meshletCount = (uint32_t)count; g.vertexCount = (uint32_t)verts.size(); g.triangles = indices.size() / 3; g.vertexStride = sizeof(SVertex);
    g.bytes = verts.size() * sizeof(SVertex) + meshlets.size() * sizeof(Meshlet) + (mv.size() + mt.size()) * 4 + exts.size() * sizeof(MeshletExt);
    return g;
}

// ---------------------------------------------------------------------------
// 프레임
// ---------------------------------------------------------------------------
struct Camera { XMFLOAT3 eye, target; };

static void SetCamera(FrameConsts& fc, const Camera& cam)
{
    XMMATRIX view = XMMatrixLookAtLH(XMLoadFloat3(&cam.eye), XMLoadFloat3(&cam.target), XMVectorSet(0, 1, 0, 0));
    XMMATRIX proj = XMMatrixPerspectiveFovLH(kFovY, (float)kWidth / (float)kHeight, kNear, kFar);
    XMStoreFloat4x4(&fc.viewProj, view * proj);
    const XMFLOAT4X4& m = fc.viewProj;
    auto col = [&](int j) { return XMFLOAT4(m.m[0][j], m.m[1][j], m.m[2][j], m.m[3][j]); };
    XMFLOAT4 c0 = col(0), c1 = col(1), c3 = col(3);
    XMFLOAT4 planes[4] = {
        { c3.x + c0.x, c3.y + c0.y, c3.z + c0.z, c3.w + c0.w }, { c3.x - c0.x, c3.y - c0.y, c3.z - c0.z, c3.w - c0.w },
        { c3.x + c1.x, c3.y + c1.y, c3.z + c1.z, c3.w + c1.w }, { c3.x - c1.x, c3.y - c1.y, c3.z - c1.z, c3.w - c1.w } };
    for (int i = 0; i < 4; i++)
    {
        float len = sqrtf(planes[i].x * planes[i].x + planes[i].y * planes[i].y + planes[i].z * planes[i].z);
        fc.frustum[i] = { planes[i].x / len, planes[i].y / len, planes[i].z / len, planes[i].w / len };
    }
    fc.cameraPos = cam.eye;
    fc.projScale = kHeight * 0.5f / tanf(kFovY * 0.5f);
    fc.nearPlane = kNear;
    XMStoreFloat3(&fc.lightDir, XMVector3Normalize(XMVectorSet(0.35f, 0.7f, 0.6f, 0)));
}

struct FrameResult
{
    double gpuMs = 0, wallMs = 0;
    D3D12_QUERY_DATA_PIPELINE_STATISTICS stats{};
};

static FrameResult RenderFrame(Mode mode, const FrameConsts& fcIn, const GpuMesh& base, const GpuMesh* stat, UINT instances, std::vector<uint8_t>* image)
{
    FrameConsts fc = fcIn;
    fc.meshletCount = mode == MODE_STATIC ? stat->meshletCount : base.meshletCount;
    memcpy(g_cbPtr, &fc, sizeof(fc));
    Check(g_alloc->Reset(), "alloc reset");
    Check(g_list->Reset(g_alloc.Get(), nullptr), "list reset");
    D3D12_VIEWPORT vp{ 0, 0, (float)kWidth, (float)kHeight, 0, 1 };
    D3D12_RECT sc{ 0, 0, (LONG)kWidth, (LONG)kHeight };
    g_list->RSSetViewports(1, &vp); g_list->RSSetScissorRects(1, &sc);
    auto rtv = g_rtvHeap->GetCPUDescriptorHandleForHeapStart();
    auto dsv = g_dsvHeap->GetCPUDescriptorHandleForHeapStart();
    g_list->OMSetRenderTargets(1, &rtv, FALSE, &dsv);
    const float clear[4] = { 1, 0, 1, 1 };
    g_list->ClearRenderTargetView(rtv, clear, 0, nullptr);
    g_list->ClearDepthStencilView(dsv, D3D12_CLEAR_FLAG_DEPTH, 1.0f, 0, 0, nullptr);
    g_list->SetGraphicsRootSignature(g_rootSig.Get());
    g_list->SetPipelineState(g_pso[mode].Get());
    g_list->SetGraphicsRootConstantBufferView(0, g_cb->GetGPUVirtualAddress());
    const GpuMesh& m = mode == MODE_STATIC ? *stat : base;
    g_list->SetGraphicsRootShaderResourceView(1, base.vertices->GetGPUVirtualAddress());
    g_list->SetGraphicsRootShaderResourceView(2, m.meshlets->GetGPUVirtualAddress());
    g_list->SetGraphicsRootShaderResourceView(3, m.meshletVertices->GetGPUVirtualAddress());
    g_list->SetGraphicsRootShaderResourceView(4, m.meshletTriangles->GetGPUVirtualAddress());
    g_list->SetGraphicsRootShaderResourceView(5, m.exts->GetGPUVirtualAddress());
    g_list->SetGraphicsRootShaderResourceView(6, g_instances->GetGPUVirtualAddress());
    g_list->SetGraphicsRootShaderResourceView(7, m.vertices->GetGPUVirtualAddress());
    g_list->SetGraphicsRootShaderResourceView(8, g_tables->GetGPUVirtualAddress());

    g_list->BeginQuery(g_statsHeap.Get(), D3D12_QUERY_TYPE_PIPELINE_STATISTICS, 0);
    g_list->EndQuery(g_tsHeap.Get(), D3D12_QUERY_TYPE_TIMESTAMP, 0);
    if (mode == MODE_HW_TESS)
    {
        D3D12_VERTEX_BUFFER_VIEW vb{ base.vertices->GetGPUVirtualAddress(), base.vertexCount * (UINT)sizeof(Vertex), (UINT)sizeof(Vertex) };
        D3D12_INDEX_BUFFER_VIEW ib{ base.indices->GetGPUVirtualAddress(), base.indexCount * 4, DXGI_FORMAT_R32_UINT };
        g_list->IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY_3_CONTROL_POINT_PATCHLIST);
        g_list->IASetVertexBuffers(0, 1, &vb);
        g_list->IASetIndexBuffer(&ib);
        g_list->DrawIndexedInstanced(base.indexCount, instances, 0, 0, 0);
    }
    else if (mode == MODE_MS_TESS2 || mode == MODE_MS_TESS3)
        g_list->DispatchMesh(m.meshletCount, instances, 1);      // AS 그룹 1 개 = meshlet 1 개
    else
        g_list->DispatchMesh((m.meshletCount + 31) / 32, instances, 1);
    g_list->EndQuery(g_tsHeap.Get(), D3D12_QUERY_TYPE_TIMESTAMP, 1);
    g_list->EndQuery(g_statsHeap.Get(), D3D12_QUERY_TYPE_PIPELINE_STATISTICS, 0);
    g_list->ResolveQueryData(g_tsHeap.Get(), D3D12_QUERY_TYPE_TIMESTAMP, 0, 2, g_queryReadback.Get(), 0);
    g_list->ResolveQueryData(g_statsHeap.Get(), D3D12_QUERY_TYPE_PIPELINE_STATISTICS, 0, 1, g_queryReadback.Get(), 16);
    if (image)
    {
        D3D12_RESOURCE_BARRIER b{};
        b.Type = D3D12_RESOURCE_BARRIER_TYPE_TRANSITION; b.Transition.pResource = g_rt.Get(); b.Transition.Subresource = 0;
        b.Transition.StateBefore = D3D12_RESOURCE_STATE_RENDER_TARGET; b.Transition.StateAfter = D3D12_RESOURCE_STATE_COPY_SOURCE;
        g_list->ResourceBarrier(1, &b);
        D3D12_TEXTURE_COPY_LOCATION dst{}; dst.pResource = g_imageReadback.Get(); dst.Type = D3D12_TEXTURE_COPY_TYPE_PLACED_FOOTPRINT; dst.PlacedFootprint = g_imageFootprint;
        D3D12_TEXTURE_COPY_LOCATION srcLoc{}; srcLoc.pResource = g_rt.Get(); srcLoc.Type = D3D12_TEXTURE_COPY_TYPE_SUBRESOURCE_INDEX;
        g_list->CopyTextureRegion(&dst, 0, 0, 0, &srcLoc, nullptr);
        std::swap(b.Transition.StateBefore, b.Transition.StateAfter);
        g_list->ResourceBarrier(1, &b);
    }
    Check(g_list->Close(), "close");
    ID3D12CommandList* lists[] = { g_list.Get() };
    auto w0 = std::chrono::high_resolution_clock::now();
    g_queue->ExecuteCommandLists(1, lists);
    WaitGpu();
    FrameResult r;
    r.wallMs = std::chrono::duration<double, std::milli>(std::chrono::high_resolution_clock::now() - w0).count();
    void* p = nullptr;
    D3D12_RANGE range{ 0, 16 + sizeof(D3D12_QUERY_DATA_PIPELINE_STATISTICS) };
    Check(g_queryReadback->Map(0, &range, &p), "map query");
    const UINT64* ts = static_cast<const UINT64*>(p);
    r.gpuMs = (double)(ts[1] - ts[0]) * 1000.0 / (double)g_tsFrequency;
    memcpy(&r.stats, static_cast<const uint8_t*>(p) + 16, sizeof(r.stats));
    g_queryReadback->Unmap(0, nullptr);
    if (image)
    {
        image->resize((size_t)kWidth * kHeight * 4);
        Check(g_imageReadback->Map(0, nullptr, &p), "map image");
        for (UINT y = 0; y < kHeight; y++)
            memcpy(image->data() + (size_t)y * kWidth * 4, static_cast<const uint8_t*>(p) + g_imageFootprint.Offset + (size_t)y * g_imageFootprint.Footprint.RowPitch, kWidth * 4);
        g_imageReadback->Unmap(0, nullptr);
    }
    return r;
}

static void SaveBmp(const std::string& path, const std::vector<uint8_t>& rgba)
{
    BITMAPFILEHEADER fh{}; BITMAPINFOHEADER ih{};
    fh.bfType = 0x4D42; fh.bfOffBits = sizeof(fh) + sizeof(ih); fh.bfSize = fh.bfOffBits + kWidth * kHeight * 4;
    ih.biSize = sizeof(ih); ih.biWidth = kWidth; ih.biHeight = -(LONG)kHeight; ih.biPlanes = 1; ih.biBitCount = 32; ih.biCompression = BI_RGB;
    std::vector<uint8_t> bgra(rgba.size());
    for (size_t i = 0; i < rgba.size(); i += 4) { bgra[i] = rgba[i + 2]; bgra[i + 1] = rgba[i + 1]; bgra[i + 2] = rgba[i]; bgra[i + 3] = 255; }
    FILE* f = fopen(path.c_str(), "wb");
    if (!f) return;
    fwrite(&fh, sizeof(fh), 1, f); fwrite(&ih, sizeof(ih), 1, f); fwrite(bgra.data(), 1, bgra.size(), f);
    fclose(f);
}

struct Measure { double gpuMs, wallMs; D3D12_QUERY_DATA_PIPELINE_STATISTICS stats; };

static Measure Run(Mode mode, const FrameConsts& fc, const GpuMesh& base, const GpuMesh* stat, UINT instances, const std::string& imagePath = "")
{
    const int kWarm = 4, kFrames = 30;
    for (int i = 0; i < kWarm; i++) RenderFrame(mode, fc, base, stat, instances, nullptr);
    std::vector<double> gpu, wall;
    FrameResult last;
    for (int i = 0; i < kFrames; i++)
    {
        last = RenderFrame(mode, fc, base, stat, instances, nullptr);
        gpu.push_back(last.gpuMs); wall.push_back(last.wallMs);
    }
    std::sort(gpu.begin(), gpu.end()); std::sort(wall.begin(), wall.end());
    if (!imagePath.empty())
    {
        std::vector<uint8_t> image;
        RenderFrame(mode, fc, base, stat, instances, &image);
        SaveBmp(imagePath, image);
    }
    return { gpu[gpu.size() / 2], wall[wall.size() / 2], last.stats };
}

// 패턴 표 (v2): 계수 N = 1 << bin 마다 출력 정점 i → (삼각형, wB, wC), 출력 삼각형 i → 정점 인덱스 3 개
static void CreateTessTables()
{
    const int kBins = 5;
    std::vector<uint32_t> table(kBins * 2 * 256, 0);
    for (int bin = 0; bin < kBins; bin++)
    {
        uint32_t N = 1u << bin, vpt = (N + 1) * (N + 2) / 2, ppt = N * N;
        for (uint32_t i = 0; i < 256; i++)
        {
            uint32_t t = i / vpt, k = i % vpt, r = 0;
            while ((r + 1) * (r + 2) / 2 <= k) r++;
            uint32_t c = k - r * (r + 1) / 2;
            table[bin * 256 + i] = t | ((r - c) << 8) | (c << 13);
            uint32_t tt = i / ppt, q = i % ppt, rr = 0;
            while ((rr + 1) * (rr + 1) <= q) rr++;
            uint32_t cc = q - rr * rr, base = tt * vpt, row0 = base + rr * (rr + 1) / 2, row1 = base + (rr + 1) * (rr + 2) / 2, kk = cc >> 1;
            uint32_t i0 = row0 + kk, i1 = (cc & 1) == 0 ? row1 + kk : row1 + kk + 1, i2 = (cc & 1) == 0 ? row1 + kk + 1 : row0 + kk + 1;
            table[(kBins + bin) * 256 + i] = std::min(i0, 255u) | (std::min(i1, 255u) << 8) | (std::min(i2, 255u) << 16);
        }
    }
    BeginSetup();
    g_tables = UploadBuffer(table.data(), table.size() * 4);
    EndSetup();
}

static void SetInstances(const std::vector<XMFLOAT3>& positions)
{
    std::vector<Instance> inst(positions.size());
    for (size_t i = 0; i < positions.size(); i++)
        inst[i] = { { 1, 0, 0, positions[i].x }, { 0, 1, 0, positions[i].y }, { 0, 0, 1, positions[i].z } };
    BeginSetup();
    g_instances = UploadBuffer(inst.data(), inst.size() * sizeof(Instance));
    EndSetup();
}

static void Row(const char* label, const Measure& m)
{
    // CInvocations = 래스터라이저로 간 프리미티브 수 (클리핑 단계 입력)
    Log("  %-34s GPU %8.3f ms (wall %8.3f) | raster prims %11llu | %7.2f M tris/ms | PS px %10llu | HS %9llu DS %10llu\n",
        label, m.gpuMs, m.wallMs, (unsigned long long)m.stats.CInvocations, m.gpuMs > 0 ? m.stats.CInvocations / m.gpuMs / 1e6 : 0.0,
        (unsigned long long)m.stats.PSInvocations, (unsigned long long)m.stats.HSInvocations, (unsigned long long)m.stats.DSInvocations);
}

int main(int argc, char** argv)
{
    if (argc < 4) { printf("usage: tess_poc <meshlet.bin> <shaderDir> <outDir> [-debug]\n"); return 1; }
    std::string dataPath = argv[1], shaderDir = argv[2], outDir = argv[3];
    bool debug = argc > 4 && strcmp(argv[4], "-debug") == 0;
    g_log = fopen((outDir + "\\results.txt").c_str(), "w");
    CreateDeviceObjects(shaderDir, debug);

    SourceMesh src = LoadSource(dataPath);
    XMFLOAT3 size = { src.boundsMax.x - src.boundsMin.x, src.boundsMax.y - src.boundsMin.y, src.boundsMax.z - src.boundsMin.z };
    XMFLOAT3 center = { (src.boundsMax.x + src.boundsMin.x) * 0.5f, (src.boundsMax.y + src.boundsMin.y) * 0.5f, (src.boundsMax.z + src.boundsMin.z) * 0.5f };
    Log("mesh %s: %zu verts, %zu meshlets (L0), %zu tris, size %.2f x %.2f x %.2f, avg edge %.3f\n", dataPath.c_str(),
        src.vertices.size(), src.meshlets.size(), src.indices.size() / 3, size.x, size.y, size.z, src.avgEdge);
    BeginSetup();
    GpuMesh base = UploadSource(src);
    EndSetup();
    CreateTessTables();

    FrameConsts fc{};
    fc.amplitude = (float)src.avgEdge * 0.25f;            // 변위 진폭 = 평균 변의 1/4
    fc.frequency = 6.2831853f / ((float)src.avgEdge * 2.0f);   // 기본 파장 = 평균 변의 2 배
    fc.maxFactor = 16; fc.targetPx = 8.0f;
    Log("displacement amplitude %.3f, base wavelength %.3f\n\n", fc.amplitude, src.avgEdge * 2.0);

    float sx = size.x * 1.03f, sy = size.y * 1.05f;

    // ===== 1. 균일 계수: 4 x 4 벽 (전부 화면 안) =====
    {
        std::vector<XMFLOAT3> pos;
        for (int y = 0; y < 4; y++) for (int x = 0; x < 4; x++) pos.push_back({ x * sx, y * sy, 0 });
        SetInstances(pos);
        XMFLOAT3 wall = { center.x + 1.5f * sx, center.y + 1.5f * sy, center.z };
        float dist = (2.0f * sy + size.y * 0.5f) / tanf(kFovY * 0.5f) * 1.15f + size.z;
        SetCamera(fc, { { wall.x, wall.y, wall.z + dist }, wall });
        Log("=== 1. uniform factor, 16 instances (4x4 wall, all in view), %ux%u ===\n", kWidth, kHeight);
        for (uint32_t N : { 1u, 2u, 4u, 8u, 16u })
        {
            fc.uniformFactor = N; fc.flags = FLAG_SNAP | FLAG_CULL;
            double buildSec = 0;
            GpuMesh stat = BuildStatic(src, N, fc.amplitude, fc.frequency, &buildSec);
            Log("N = %u (source %llu tris x N^2 = %llu per instance; pre-tessellated: %u verts, %u meshlets, %.1f MB, CPU build %.2f s; source asset %.2f MB)\n",
                N, (unsigned long long)base.triangles, (unsigned long long)stat.triangles, stat.vertexCount, stat.meshletCount, stat.bytes / 1048576.0, buildSec, base.bytes / 1048576.0);
            bool save = N == 4 || N == 16;
            std::string tag = outDir + "\\uniform_N" + std::to_string(N);
            Row(kModeNames[MODE_MS_TESS], Run(MODE_MS_TESS, fc, base, nullptr, 16, save ? tag + "_ms.bmp" : ""));
            Row(kModeNames[MODE_MS_TESS2], Run(MODE_MS_TESS2, fc, base, nullptr, 16, save ? tag + "_ms2.bmp" : ""));
            Row(kModeNames[MODE_MS_TESS3], Run(MODE_MS_TESS3, fc, base, nullptr, 16, save ? tag + "_ms3.bmp" : ""));
            Row(kModeNames[MODE_HW_TESS], Run(MODE_HW_TESS, fc, base, nullptr, 16, save ? tag + "_hw.bmp" : ""));
            Row(kModeNames[MODE_STATIC], Run(MODE_STATIC, fc, base, &stat, 16, save ? tag + "_static.bmp" : ""));
            if (N == 8)
            {
                fc.flags |= FLAG_NODISP;
                Row("AS/MS tess v2, no displacement", Run(MODE_MS_TESS2, fc, base, nullptr, 16));
                Row("AS/MS tess v3, no displacement", Run(MODE_MS_TESS3, fc, base, nullptr, 16));
                Row("HW tess, no displacement", Run(MODE_HW_TESS, fc, base, nullptr, 16));
                fc.flags &= ~FLAG_NODISP;
            }
            if (debug && DumpMessages() > 0) Log("  (debug layer messages above)\n");
        }

        // ===== 2. 컬링: 한 개에 바짝 붙음 (대부분 화면 밖) =====
        XMFLOAT3 one = { center.x + sx, center.y + sy, center.z };
        SetCamera(fc, { { one.x, one.y, one.z + size.z * 0.5f + size.y * 0.45f }, one });
        fc.uniformFactor = 8;
        double buildSec = 0;
        GpuMesh stat8 = BuildStatic(src, 8, fc.amplitude, fc.frequency, &buildSec);
        Log("\n=== 2. culling before amplification: camera close to one instance, uniform N = 8, 16 instances submitted ===\n");
        fc.flags = FLAG_SNAP | FLAG_CULL;
        Row("AS/MS tess v1, AS meshlet cull", Run(MODE_MS_TESS, fc, base, nullptr, 16));
        Row("AS/MS tess v2, meshlet + tri cull", Run(MODE_MS_TESS2, fc, base, nullptr, 16, outDir + "\\cull_ms2.bmp"));
        Row("AS/MS tess v3, meshlet + tri cull", Run(MODE_MS_TESS3, fc, base, nullptr, 16, outDir + "\\cull_ms3.bmp"));
        Row("HW tess, HS patch cull", Run(MODE_HW_TESS, fc, base, nullptr, 16));
        Row("pre-tessellated, AS meshlet cull", Run(MODE_STATIC, fc, base, &stat8, 16));
        fc.flags = FLAG_SNAP;
        Row("AS/MS tess v1, no cull", Run(MODE_MS_TESS, fc, base, nullptr, 16));
        Row("AS/MS tess v2, no cull", Run(MODE_MS_TESS2, fc, base, nullptr, 16));
        Row("AS/MS tess v3, no cull", Run(MODE_MS_TESS3, fc, base, nullptr, 16));
        Row("HW tess, no cull", Run(MODE_HW_TESS, fc, base, nullptr, 16));
        Row("pre-tessellated, no cull", Run(MODE_STATIC, fc, base, &stat8, 16));
    }

    // ===== 3. 적응형 (변 길이 목표 px, 최대 16): 긴 벽을 비스듬히 =====
    {
        std::vector<XMFLOAT3> pos;
        for (int y = 0; y < 2; y++) for (int x = 0; x < 32; x++) pos.push_back({ x * sx, y * sy, 0 });
        SetInstances(pos);
        UINT count = (UINT)pos.size();
        XMFLOAT3 eye = { center.x - size.x * 0.2f, center.y + sy * 0.5f, center.z + size.z * 0.5f + size.y * 0.35f };
        XMFLOAT3 target = { center.x + sx * 6.0f, center.y + sy * 0.5f, center.z };
        SetCamera(fc, { eye, target });
        double buildSec = 0;
        GpuMesh stat16 = BuildStatic(src, 16, fc.amplitude, fc.frequency, &buildSec);
        Log("\n=== 3. adaptive (edge <= %.0f px, max factor %u), %u instances (32x2 wall seen at a grazing angle) ===\n", fc.targetPx, fc.maxFactor, count);
        fc.uniformFactor = 0; fc.flags = FLAG_SNAP | FLAG_CULL;
        Row("AS/MS tess v1 adaptive (snap)", Run(MODE_MS_TESS, fc, base, nullptr, count, outDir + "\\adaptive_ms_snap.bmp"));
        Row("AS/MS tess v2 adaptive (snap)", Run(MODE_MS_TESS2, fc, base, nullptr, count, outDir + "\\adaptive_ms2_snap.bmp"));
        Row("AS/MS tess v3 adaptive (snap)", Run(MODE_MS_TESS3, fc, base, nullptr, count, outDir + "\\adaptive_ms3_snap.bmp"));
        Row("HW tess adaptive", Run(MODE_HW_TESS, fc, base, nullptr, count, outDir + "\\adaptive_hw.bmp"));
        fc.flags = FLAG_CULL;
        Row("AS/MS tess v1 adaptive (no snap)", Run(MODE_MS_TESS, fc, base, nullptr, count, outDir + "\\adaptive_ms_nosnap.bmp"));
        Row("AS/MS tess v2 adaptive (no snap)", Run(MODE_MS_TESS2, fc, base, nullptr, count, outDir + "\\adaptive_ms2_nosnap.bmp"));
        Row("AS/MS tess v3 adaptive (no snap)", Run(MODE_MS_TESS3, fc, base, nullptr, count, outDir + "\\adaptive_ms3_nosnap.bmp"));
        fc.flags = FLAG_SNAP | FLAG_CULL | FLAG_COLOR;
        Run(MODE_MS_TESS, fc, base, nullptr, count, outDir + "\\adaptive_ms_factors.bmp");
        Run(MODE_MS_TESS2, fc, base, nullptr, count, outDir + "\\adaptive_ms2_factors.bmp");
        Run(MODE_MS_TESS3, fc, base, nullptr, count, outDir + "\\adaptive_ms3_factors.bmp");
        Run(MODE_HW_TESS, fc, base, nullptr, count, outDir + "\\adaptive_hw_factors.bmp");
        fc.flags = FLAG_SNAP | FLAG_CULL;
        fc.uniformFactor = 16;
        Row("AS/MS tess v1 uniform 16", Run(MODE_MS_TESS, fc, base, nullptr, count));
        Row("AS/MS tess v2 uniform 16", Run(MODE_MS_TESS2, fc, base, nullptr, count));
        Row("AS/MS tess v3 uniform 16", Run(MODE_MS_TESS3, fc, base, nullptr, count));
        Row("HW tess uniform 16", Run(MODE_HW_TESS, fc, base, nullptr, count));
        Row("pre-tessellated x256 (no LOD)", Run(MODE_STATIC, fc, base, &stat16, count, outDir + "\\adaptive_static16.bmp"));
        fc.uniformFactor = 1;
        Row("no tessellation (N = 1)", Run(MODE_MS_TESS, fc, base, nullptr, count));
        // 목표 px 를 바꿔 가며
        for (float px : { 16.0f, 4.0f })
        {
            fc.uniformFactor = 0; fc.targetPx = px;
            char label[64];
            snprintf(label, sizeof(label), "AS/MS tess v1 adaptive, %.0f px", px);
            Row(label, Run(MODE_MS_TESS, fc, base, nullptr, count));
            snprintf(label, sizeof(label), "AS/MS tess v2 adaptive, %.0f px", px);
            Row(label, Run(MODE_MS_TESS2, fc, base, nullptr, count));
            snprintf(label, sizeof(label), "AS/MS tess v3 adaptive, %.0f px", px);
            Row(label, Run(MODE_MS_TESS3, fc, base, nullptr, count));
            snprintf(label, sizeof(label), "HW tess adaptive, %.0f px", px);
            Row(label, Run(MODE_HW_TESS, fc, base, nullptr, count));
        }
    }
    if (debug) { int n = DumpMessages(); Log("debug layer messages at end: %d\n", n); }
    Log("DONE\n");
    if (g_log) fclose(g_log);
    return 0;
}

// Standalone capability probe: D3D12 ray tracing tiers + NVAPI cluster / PTLAS / OMM caps on the default adapter.
#include <windows.h>
#include <d3d12.h>
#include <dxgi1_6.h>
#include <cstdio>
#include "nvapi.h"

int main()
{
    IDXGIFactory6* factory = nullptr;
    CreateDXGIFactory1(IID_PPV_ARGS(&factory));
    IDXGIAdapter1* adapter = nullptr;
    factory->EnumAdapterByGpuPreference(0, DXGI_GPU_PREFERENCE_HIGH_PERFORMANCE, IID_PPV_ARGS(&adapter));
    DXGI_ADAPTER_DESC1 desc{};
    adapter->GetDesc1(&desc);
    wprintf(L"adapter: %s, dedicated VRAM %llu MB\n", desc.Description, desc.DedicatedVideoMemory >> 20);

    ID3D12Device5* device = nullptr;
    HRESULT hr = D3D12CreateDevice(adapter, D3D_FEATURE_LEVEL_12_0, IID_PPV_ARGS(&device));
    if (FAILED(hr)) { printf("D3D12CreateDevice failed 0x%08lX\n", hr); return 1; }

    D3D12_FEATURE_DATA_D3D12_OPTIONS5 o5{};
    device->CheckFeatureSupport(D3D12_FEATURE_D3D12_OPTIONS5, &o5, sizeof(o5));
    printf("D3D12 RaytracingTier = %d (10 = 1.0, 11 = 1.1, 12 = 1.2)\n", int(o5.RaytracingTier));
    D3D12_FEATURE_DATA_D3D12_OPTIONS7 o7{};
    device->CheckFeatureSupport(D3D12_FEATURE_D3D12_OPTIONS7, &o7, sizeof(o7));
    printf("MeshShaderTier = %d\n", int(o7.MeshShaderTier));
    D3D12_FEATURE_DATA_SHADER_MODEL sm{D3D_SHADER_MODEL(0x69)};
    while (FAILED(device->CheckFeatureSupport(D3D12_FEATURE_SHADER_MODEL, &sm, sizeof(sm))) && sm.HighestShaderModel > 0x60)
        sm.HighestShaderModel = D3D_SHADER_MODEL(int(sm.HighestShaderModel) - 1);
    printf("HighestShaderModel (system D3D12 runtime) = 0x%X\n", int(sm.HighestShaderModel));

    NvAPI_Status st = NvAPI_Initialize();
    printf("NvAPI_Initialize = %d\n", int(st));
    if (st != NVAPI_OK) return 2;
    NvAPI_ShortString ver{};
    NvAPI_GetInterfaceVersionString(ver);
    NvU32 drv = 0; NvAPI_ShortString branch{};
    NvAPI_SYS_GetDriverAndBranchVersion(&drv, branch);
    printf("NVAPI interface '%s', driver %u.%02u branch '%s'\n", ver, drv / 100, drv % 100, branch);

    struct { NVAPI_D3D12_RAYTRACING_CAPS_TYPE type; const char* name; } caps[] = {
        { NVAPI_D3D12_RAYTRACING_CAPS_TYPE_THREAD_REORDERING, "thread reordering (SER)" },
        { NVAPI_D3D12_RAYTRACING_CAPS_TYPE_OPACITY_MICROMAP, "opacity micromap" },
        { NVAPI_D3D12_RAYTRACING_CAPS_TYPE_DISPLACEMENT_MICROMAP, "displacement micromap" },
        { NVAPI_D3D12_RAYTRACING_CAPS_TYPE_CLUSTER_OPERATIONS, "cluster operations (CLAS, RTX Mega Geometry)" },
        { NVAPI_D3D12_RAYTRACING_CAPS_TYPE_PARTITIONED_TLAS, "partitioned TLAS" },
        { NVAPI_D3D12_RAYTRACING_CAPS_TYPE_SPHERES, "spheres" },
        { NVAPI_D3D12_RAYTRACING_CAPS_TYPE_LINEAR_SWEPT_SPHERES, "linear swept spheres" },
    };
    for (auto& c : caps)
    {
        NvU32 value = 0;
        NvAPI_Status s = NvAPI_D3D12_GetRaytracingCaps(device, c.type, &value, sizeof(value));
        printf("  %-46s status %d caps 0x%X\n", c.name, int(s), value);
    }
    NvAPI_Unload();
    return 0;
}

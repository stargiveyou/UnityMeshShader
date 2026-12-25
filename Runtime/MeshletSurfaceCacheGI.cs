// Surface Cache GI (Unity 7) 의 빛을 주는 쪽 (2026-12-25)
//
// Surface Cache GI 는 씬의 MeshRenderer 로 레이트레이싱 장면을 만들어 간접광을 구한다. MeshletRenderer 는 거기에 없으므로 meshlet 은 간접광을 받기만 하고,
// 주변의 간접광을 가리거나 튕기지 않았다. 숨긴 MeshRenderer 를 짝으로 세워 넣는다: forceRenderingOff 라 그려지지도, 그림자를 드리우지도 않지만
// URP 의 수집 (SurfaceCacheWorldAdapter.MeshRendererSource.Visible) 은 이 값을 보지 않는다.
//
// - 짝의 메시는 meshlet 에셋에서 만든다 (원본 메시는 에디터 전용 참조라 플레이어에 없다). LOD 에셋이면 오차가 크기의 k_ErrorRatio 이하인 컷이라 삼각형이 적다.
//   에셋마다 한 벌을 렌더러들이 공유한다.
// - 짝은 저장하지 않는다 (DontSave). Surface Cache GI 가 켜진 카메라가 처음 그릴 때 만들고, 렌더러가 꺼지면 지운다.
//   Hierarchy 에서 숨기면 (HideInHierarchy) 안 된다: URP 의 수집 (ObjectDispatcher 의 SceneObjects) 에서 빠진다. 부모만 숨겨도 같다 (7000.0.0b2 에서 확인).
//   그래서 보이는 루트 오브젝트 하나 (k_RootName) 아래에 모은다.
// - GPU 인스턴싱 렌더러는 넣지 않는다 (인스턴스마다 GameObject 가 필요하다).
// - 머티리얼에 Meta 패스가 없으면 URP 가 그 서브메시를 뺀다 (MeshRenderer 와 같다).
// - 레이트레이싱 그림자 (MeshletRayTracing) 의 가속 구조에는 meshlet 이 이미 있으므로 짝은 rayTracingMode = Off 로 뺀다.

#if UNITY_7000_0_OR_NEWER
using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace HuskyLibs.Rendering.MeshShader
{
    internal static class MeshletSurfaceCacheGI
    {
        /// <summary>LOD 에셋에서 짝의 메시로 쓰는 컷의 허용 오차 (에셋 바운딩 구 반지름에 대한 비율).</summary>
        const float k_ErrorRatio = 0.0025f;

        const string k_RootName = "Meshlet Surface Cache GI (auto)";
        const HideFlags k_HideFlags = HideFlags.DontSave | HideFlags.NotEditable;

        /// <summary>에셋 하나에서 만든 메시 (렌더러들이 공유, 참조 수로 지운다).</summary>
        internal sealed class SharedMesh
        {
            public MeshletAsset asset;
            public int version;
            public Mesh mesh;
            public int[] submeshes; // 메시의 서브메시 -> 에셋의 서브메시 (빈 것은 뺐다)
            public int users;
        }

        /// <summary>렌더러 하나의 짝.</summary>
        internal sealed class Proxy
        {
            public GameObject gameObject;
            public MeshRenderer renderer;
            public SharedMesh shared;
            public Material[] materials = Array.Empty<Material>();
            public Matrix4x4 localToWorld;
        }

        static readonly Dictionary<MeshletAsset, SharedMesh> s_Meshes = new Dictionary<MeshletAsset, SharedMesh>();
        static GameObject s_Root; // 모든 짝의 부모 (짝이 하나도 없으면 지운다)
        static int s_ProxyCount;

        /// <summary>MeshletBatcher.OnBeginCamera: 렌더러의 짝을 지금 상태에 맞춘다. active = 이 카메라에서 Surface Cache GI 가 돈다.</summary>
        internal static void Sync(MeshletRenderer r, ref Proxy proxy, bool active)
        {
            if (!active && proxy == null)
                return;
            if (!MeshletUrpFeatures.surfaceCacheGI || !r.surfaceCacheGIContribution || r.instancing != MeshletInstancingMode.Off ||
                r.asset == null || !r.asset.isValid || IsInPreviewScene(r))
            {
                Release(ref proxy);
                return;
            }
            // 다른 카메라만 GI 를 쓸 수 있다 -> 이미 있는 짝은 두고, 갱신은 GI 카메라에서만 한다
            if (!active)
                return;
            SharedMesh shared = proxy?.shared;
            if (proxy == null || proxy.gameObject == null || shared.asset != r.asset || shared.version != r.asset.version || shared.mesh == null)
            {
                Release(ref proxy);
                shared = AcquireMesh(r.asset);
                if (shared == null)
                    return;
                proxy = Create(r, shared);
            }
            Matrix4x4 localToWorld = r.transform.localToWorldMatrix;
            if (proxy.localToWorld != localToWorld)
                Place(proxy, r.transform);
            bool changed = false;
            for (int i = 0; i < shared.submeshes.Length; i++)
            {
                int submesh = shared.submeshes[i];
                Material material = r.IsSubmeshVisible(submesh) ? r.GetMaterial(submesh) : null; // null = URP 가 뺀다
                if (proxy.materials[i] == material)
                    continue;
                proxy.materials[i] = material;
                changed = true;
            }
            if (changed)
                proxy.renderer.sharedMaterials = proxy.materials;
            uint layers = (uint)r.renderingLayerMask;
            if (proxy.renderer.renderingLayerMask != layers)
                proxy.renderer.renderingLayerMask = layers;
        }

        /// <summary>짝을 지운다 (렌더러 OnDisable, 옵션을 껐을 때).</summary>
        internal static void Release(ref Proxy proxy)
        {
            if (proxy == null)
                return;
            Remove(proxy.gameObject);
            ReleaseMesh(proxy.shared);
            proxy = null;
            if (--s_ProxyCount > 0)
                return;
            Remove(s_Root);
            s_Root = null;
        }

        // 프리팹 미리보기 등의 렌더러: 짝은 활성 씬에 생기므로 본 씬의 GI 에 섞이지 않게 뺀다 (URP 도 그런 MeshRenderer 를 뺀다)
        static bool IsInPreviewScene(MeshletRenderer r)
        {
#if UNITY_EDITOR
            return UnityEditor.SceneManagement.EditorSceneManager.IsPreviewSceneObject(r);
#else
            return false;
#endif
        }

        static void Remove(GameObject go)
        {
            if (go == null)
                return;
            go.SetActive(false); // 플레이 중의 Destroy 는 프레임 끝에 지운다 -> 이번 프레임부터 빠지게
            CoreUtils.Destroy(go);
        }

        static Proxy Create(MeshletRenderer r, SharedMesh shared)
        {
            if (s_Root == null)
                s_Root = new GameObject(k_RootName) { hideFlags = k_HideFlags };
            s_ProxyCount++;
            var go = new GameObject("Meshlet Surface Cache GI") { hideFlags = k_HideFlags, layer = r.gameObject.layer };
            go.transform.SetParent(s_Root.transform, false);
            go.AddComponent<MeshFilter>().sharedMesh = shared.mesh;
            var renderer = go.AddComponent<MeshRenderer>();
            renderer.forceRenderingOff = true;
            renderer.shadowCastingMode = ShadowCastingMode.Off;
            renderer.receiveShadows = false;
            renderer.lightProbeUsage = LightProbeUsage.Off;
            renderer.reflectionProbeUsage = ReflectionProbeUsage.Off;
            renderer.motionVectorGenerationMode = MotionVectorGenerationMode.ForceNoMotion;
            renderer.rayTracingMode = RayTracingMode.Off;
            var proxy = new Proxy { gameObject = go, renderer = renderer, shared = shared, materials = new Material[shared.submeshes.Length] };
            renderer.sharedMaterials = proxy.materials;
            Place(proxy, r.transform);
            return proxy;
        }

        // 부모 (s_Root) 는 원점에 있으므로 위치 / 회전 / 스케일로 나눠 옮긴다 (부모의 비균등 스케일 + 회전이 만든 기울임은 근사)
        static void Place(Proxy proxy, Transform source)
        {
            Transform t = proxy.gameObject.transform;
            t.SetPositionAndRotation(source.position, source.rotation);
            t.localScale = source.lossyScale;
            proxy.localToWorld = source.localToWorldMatrix;
        }

        static SharedMesh AcquireMesh(MeshletAsset asset)
        {
            if (s_Meshes.TryGetValue(asset, out SharedMesh shared) && shared.version == asset.version && shared.mesh != null)
            {
                shared.users++;
                return shared;
            }
            shared = BuildMesh(asset);
            if (shared == null)
                return null;
            shared.users = 1;
            s_Meshes[asset] = shared; // 예전 버전을 쓰던 렌더러는 자기 참조를 놓을 때 그 메시를 지운다
            return shared;
        }

        static void ReleaseMesh(SharedMesh shared)
        {
            if (--shared.users > 0)
                return;
            if (s_Meshes.TryGetValue(shared.asset, out SharedMesh current) && current == shared)
                s_Meshes.Remove(shared.asset);
            CoreUtils.Destroy(shared.mesh);
            shared.mesh = null;
        }

        static SharedMesh BuildMesh(MeshletAsset a)
        {
            var submeshes = new List<int>();
            var indices = new List<List<int>>();
            var remap = new int[a.vertices.Length]; // 에셋 정점 -> 메시 정점 + 1 (0 = 아직 안 씀)
            var positions = new List<Vector3>();
            var normals = new List<Vector3>();
            var uvs = new List<Vector2>();
            float error = a.localBounds.extents.magnitude * k_ErrorRatio;
            for (int s = 0; s < a.submeshCount; s++)
            {
                MeshletSubmesh sub = a.GetSubmesh(s);
                if (sub.skipped)
                    continue;
                var list = new List<int>();
                uint count = a.hasLod ? sub.totalMeshletCount : sub.meshletCount;
                for (uint m = sub.meshletOffset; m < sub.meshletOffset + count; m++)
                {
                    // LOD 컷 (크랙 없음): 자기 오차는 허용 안이고 한 단계 더 거친 것은 허용 밖
                    if (a.hasLod && !(a.lods[m].selfError <= error && error < a.lods[m].parentError))
                        continue;
                    MeshletDesc d = a.meshlets[m];
                    for (uint t = 0; t < d.triangleCount; t++)
                    {
                        uint packed = a.meshletTriangles[d.triangleOffset + t];
                        for (int k = 0; k < 3; k++)
                        {
                            uint v = a.meshletVertices[d.vertexOffset + ((packed >> (8 * k)) & 0xFF)];
                            if (remap[v] == 0)
                            {
                                positions.Add(a.vertices[v].position);
                                normals.Add(a.vertices[v].normal);
                                uvs.Add(a.vertices[v].uv);
                                remap[v] = positions.Count;
                            }
                            list.Add(remap[v] - 1);
                        }
                    }
                }
                if (list.Count == 0)
                    continue;
                submeshes.Add(s);
                indices.Add(list);
            }
            if (submeshes.Count == 0)
                return null;
            var mesh = new Mesh
            {
                name = a.name + " (Surface Cache GI)",
                hideFlags = HideFlags.HideAndDontSave,
                indexFormat = positions.Count > 65535 ? IndexFormat.UInt32 : IndexFormat.UInt16,
            };
            // URP 의 GI 레이트레이싱은 원시 버퍼로만 정점 / 인덱스를 읽는다
            mesh.vertexBufferTarget |= GraphicsBuffer.Target.Raw;
            mesh.indexBufferTarget |= GraphicsBuffer.Target.Raw;
            mesh.SetVertices(positions);
            mesh.SetNormals(normals);
            mesh.SetUVs(0, uvs);
            mesh.subMeshCount = submeshes.Count;
            for (int i = 0; i < submeshes.Count; i++)
                mesh.SetTriangles(indices[i], i, false);
            mesh.RecalculateBounds();
            mesh.UploadMeshData(false);
            return new SharedMesh { asset = a, version = a.version, mesh = mesh, submeshes = submeshes.ToArray() };
        }
    }
}
#endif

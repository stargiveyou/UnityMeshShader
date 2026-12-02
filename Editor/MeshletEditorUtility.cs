// Meshlet 에디터 공통 기능: 생성 / 재빌드 / 검증 / 디버그 메시 / 씬 배치 + 메뉴

using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace HuskyLibs.Rendering.MeshShader.Editor
{
    public static class MeshletEditorUtility
    {
        /// <summary>
        /// 새 MeshletAsset 을 만드는 폴더. 모듈이 Assets 아래에 있으면 모듈의 Meshlets 폴더 (지금까지와 같음),
        /// 패키지 (Packages/…, git / tarball 설치면 읽기 전용) 로 설치됐으면 프로젝트의 Assets/Meshlets.
        /// </summary>
        public static string OutputFolder => MeshShaderPaths.Root.StartsWith("Assets/") ? MeshShaderPaths.Meshlets : k_ProjectOutputFolder;
        const string k_ProjectOutputFolder = "Assets/Meshlets";
        const string k_DebugShader = "HuskyWork/Meshlet Debug Vertex Color";

        // ------------------------------------------------------------------
        // 메뉴
        // ------------------------------------------------------------------

        [MenuItem("Assets/HuskyWork/Create Meshlet Asset", true)]
        [MenuItem("Tools/HuskyWork/Meshlet/Create Meshlet Asset From Selection", true)]
        static bool ValidateCreateFromSelection() => SelectedMeshes().Any();

        [MenuItem("Assets/HuskyWork/Create Meshlet Asset", false, 2000)]
        [MenuItem("Tools/HuskyWork/Meshlet/Create Meshlet Asset From Selection", false, 100)]
        static void CreateFromSelection()
        {
            var created = new List<Object>();
            foreach (var mesh in SelectedMeshes())
            {
                var asset = CreateFromMesh(mesh);
                if (asset != null) created.Add(asset);
            }
            if (created.Count > 0)
            {
                Selection.objects = created.ToArray();
                EditorGUIUtility.PingObject(created[0]);
            }
        }

        [MenuItem("CONTEXT/MeshFilter/Convert To Meshlet Renderer (Mesh Shader)")]
        static void ConvertMeshFilter(MenuCommand command)
        {
            var filter = (MeshFilter)command.context;
            if (filter.sharedMesh == null)
                return;
            var asset = CreateFromMesh(filter.sharedMesh);
            if (asset == null)
                return;
            var go = filter.gameObject;
            var renderer = Undo.AddComponent<MeshletRenderer>(go);
            renderer.asset = asset;
            if (go.TryGetComponent(out MeshRenderer meshRenderer))
            {
                // 원래 머티리얼로 보이도록 머티리얼을 옮기고 Lit 모드로 시작
                renderer.materials = new List<Material>(meshRenderer.sharedMaterials);
                renderer.debugMode = MeshletDebugMode.Lit;
                Undo.RecordObject(meshRenderer, "Disable MeshRenderer");
                meshRenderer.enabled = false; // 같은 메시를 두 번 그리지 않도록
            }
            Selection.activeGameObject = go;
        }

        // ------------------------------------------------------------------
        // 머티리얼 찾기
        // ------------------------------------------------------------------

        /// <summary>
        /// 원본 메시를 그리던 MeshRenderer 의 머티리얼을 찾는다.
        /// 순서: context GameObject → 원본 메시 파일에 직접 의존하는 프리팹 → 원본 모델(FBX) → 열린 씬.
        /// 각 단계에서 머티리얼 수가 서브메시 수 이상인 것을 우선한다. 못 찾으면 null.
        /// </summary>
        public static Material[] FindSourceMaterials(MeshletAsset asset, GameObject context, out string from)
        {
            from = null;
            Mesh mesh = asset.sourceMesh;
            if (mesh == null)
                return null;
            int need = asset.submeshCount;
            Material[] fallback = null;
            string fallbackFrom = null;

            bool Consider(GameObject root, string label, out Material[] result)
            {
                result = null;
                if (root == null)
                    return false;
                foreach (var f in root.GetComponentsInChildren<MeshFilter>(true))
                {
                    if (f.sharedMesh != mesh || !f.TryGetComponent(out MeshRenderer mr))
                        continue;
                    Material[] mats = mr.sharedMaterials;
                    if (mats.Length >= need && mats.Take(need).All(m => m != null))
                    {
                        result = mats;
                        return true;
                    }
                    if (fallback == null && mats.Any(m => m != null))
                    {
                        fallback = mats;
                        fallbackFrom = $"{label} / {f.name} (머티리얼 {mats.Length}개 < 서브메시 {need}개)";
                    }
                }
                return false;
            }

            if (context != null && context.TryGetComponent(out MeshFilter own) && own.sharedMesh == mesh &&
                Consider(context, $"GameObject '{context.name}'", out var r0))
            {
                from = $"GameObject '{context.name}'";
                return r0;
            }

            string meshPath = AssetDatabase.GetAssetPath(mesh);
            if (!string.IsNullOrEmpty(meshPath))
            {
                foreach (string guid in AssetDatabase.FindAssets("t:Prefab"))
                {
                    string path = AssetDatabase.GUIDToAssetPath(guid);
                    if (!AssetDatabase.GetDependencies(path, false).Contains(meshPath))
                        continue;
                    if (Consider(AssetDatabase.LoadAssetAtPath<GameObject>(path), path, out var r1))
                    {
                        from = path;
                        return r1;
                    }
                }
                if (Consider(AssetDatabase.LoadAssetAtPath<GameObject>(meshPath), meshPath, out var r2))
                {
                    from = meshPath;
                    return r2;
                }
            }

            foreach (var f in Object.FindObjectsByType<MeshFilter>(FindObjectsInactive.Include))
            {
                if (f.sharedMesh == mesh && Consider(f.gameObject, $"씬 '{f.gameObject.scene.name}'", out var r3))
                {
                    from = $"씬 '{f.gameObject.scene.name}' / {f.name}";
                    return r3;
                }
            }

            from = fallbackFrom;
            return fallback;
        }

        static IEnumerable<Mesh> SelectedMeshes()
        {
            var set = new HashSet<Mesh>();
            foreach (var o in Selection.objects)
            {
                if (o is Mesh m) set.Add(m);
                else if (o is GameObject go)
                {
                    foreach (var f in go.GetComponentsInChildren<MeshFilter>(true))
                        if (f.sharedMesh != null) set.Add(f.sharedMesh);
                    foreach (var s in go.GetComponentsInChildren<SkinnedMeshRenderer>(true))
                        if (s.sharedMesh != null) set.Add(s.sharedMesh);
                }
            }
            return set;
        }

        // ------------------------------------------------------------------
        // 생성 / 재빌드 / 검증
        // ------------------------------------------------------------------

        public static MeshletAsset CreateFromMesh(Mesh mesh, MeshletBuildSettings settings = null)
        {
            Directory.CreateDirectory(OutputFolder);
            string path = AssetDatabase.GenerateUniqueAssetPath($"{OutputFolder}/{Sanitize(mesh.name)}_Meshlets.asset");
            var asset = ScriptableObject.CreateInstance<MeshletAsset>();
            asset.sourceMesh = mesh;
            if (settings != null) asset.settings = settings.Clone();
            AssetDatabase.CreateAsset(asset, path);
            if (!Rebuild(asset))
                return null;
            Debug.Log($"[Meshlet] {path} 생성: {asset.buildInfo}", asset);
            return asset;
        }

        /// <summary>이미 빌드된 에셋에 원본 메시의 정점 색만 붙인다 (MeshletBuilder.AttachVertexColors — 형상 / meshlet / LOD 는 그대로).</summary>
        public static bool AttachVertexColors(MeshletAsset asset)
        {
            Undo.RecordObject(asset, "Attach Meshlet Vertex Colors");
            if (!MeshletBuilder.AttachVertexColors(asset, out string reason))
            {
                Debug.LogWarning($"[Meshlet] '{asset.name}': 정점 색을 붙이지 못했습니다 — {reason}", asset);
                return false;
            }
            EditorUtility.SetDirty(asset);
            AssetDatabase.SaveAssetIfDirty(asset);
            Debug.Log($"[Meshlet] '{asset.name}': 정점 색 {asset.colors.Length:N0} 개를 붙였습니다.", asset);
            return true;
        }

        public static bool Rebuild(MeshletAsset asset)
        {
            if (asset.sourceMesh == null)
            {
                Debug.LogError("[Meshlet] sourceMesh 가 비어 있습니다.", asset);
                return false;
            }
            try
            {
                string title = $"Meshlet 빌드: {asset.sourceMesh.name}";
                System.Action<float> report = p => EditorUtility.DisplayProgressBar(title, $"{p:P0}", p);
                // LOD 켜짐 = 클러스터 DAG (meshoptimizer DLL, 레벨 0 도 meshoptimizer 클러스터), 아니면 기존 빌더
                var result = asset.settings.lod != null && asset.settings.lod.enabled
                    ? MeshletLodBuilder.Build(asset.sourceMesh, asset.settings, report)
                    : MeshletBuilder.Build(asset.sourceMesh, asset.settings, report);
                Undo.RecordObject(asset, "Rebuild Meshlets");
                asset.SetData(result);
                if (asset.debugMesh != null)
                    GenerateDebugMesh(asset);
                EditorUtility.SetDirty(asset);
                AssetDatabase.SaveAssetIfDirty(asset);
                return true;
            }
            catch (System.Exception e)
            {
                Debug.LogException(e, asset);
                return false;
            }
            finally
            {
                EditorUtility.ClearProgressBar();
            }
        }

        public static MeshletBuilder.ValidationReport Validate(MeshletAsset asset)
        {
            if (!MeshletBuilder.TryReadMesh(asset.sourceMesh, out var source, out string error))
            {
                var r = new MeshletBuilder.ValidationReport();
                r.messages.Add(error);
                r.errorCount = 1;
                return r;
            }
            return MeshletBuilder.Validate(asset, source);
        }

        // ------------------------------------------------------------------
        // 디버그 메시 / 씬 배치
        // ------------------------------------------------------------------

        /// <summary>meshlet 색 정점 메시 + 머티리얼을 에셋의 서브에셋으로 생성/갱신한다.</summary>
        public static void GenerateDebugMesh(MeshletAsset asset) => GenerateDebugMesh(asset, null, null);

        /// <summary>include / color: MeshletBuilder.CreateDebugMesh 참고 (null = 레벨 0, meshlet 색). LOD 컷 미리보기용.</summary>
        public static void GenerateDebugMesh(MeshletAsset asset, System.Func<int, bool> include, System.Func<int, Color> color)
        {
            Mesh generated = MeshletBuilder.CreateDebugMesh(asset, include, color);
            if (asset.debugMesh == null)
            {
                generated.name = asset.name + "_MeshletDebug";
                AssetDatabase.AddObjectToAsset(generated, asset);
                asset.debugMesh = generated;
            }
            else
            {
                // 참조 유지를 위해 기존 서브에셋 내용을 교체
                asset.debugMesh.Clear();
                asset.debugMesh.indexFormat = generated.indexFormat;
                asset.debugMesh.SetVertices(generated.vertices);
                asset.debugMesh.SetNormals(generated.normals);
                asset.debugMesh.SetColors(generated.colors);
                asset.debugMesh.subMeshCount = generated.subMeshCount;
                for (int s = 0; s < generated.subMeshCount; s++)
                    asset.debugMesh.SetIndices(generated.GetIndices(s), MeshTopology.Triangles, s, false);
                asset.debugMesh.bounds = generated.bounds;
                Object.DestroyImmediate(generated);
            }
            if (asset.debugMaterial == null)
            {
                var shader = Shader.Find(k_DebugShader);
                if (shader != null)
                {
                    asset.debugMaterial = new Material(shader) { name = asset.name + "_MeshletDebug" };
                    AssetDatabase.AddObjectToAsset(asset.debugMaterial, asset);
                }
            }
            EditorUtility.SetDirty(asset);
            AssetDatabase.SaveAssetIfDirty(asset);
        }

        /// <summary>
        /// Scene 뷰 피벗에 MeshletRenderer(메시 셰이더)와, 옆에 CPU 디버그 메시(일반 파이프라인)를 배치한다.
        /// 두 결과가 같은 색/형태면 meshlet 변환과 GPU 경로가 일치한다는 뜻.
        /// </summary>
        public static GameObject Spawn(MeshletAsset asset, bool withCpuComparison)
        {
            Vector3 pivot = SceneView.lastActiveSceneView != null ? SceneView.lastActiveSceneView.pivot : Vector3.zero;
            var go = new GameObject($"{asset.name} (Mesh Shader)");
            Undo.RegisterCreatedObjectUndo(go, "Spawn Meshlet Renderer");
            go.transform.position = pivot;
            var r = go.AddComponent<MeshletRenderer>();
            r.asset = asset;

            if (withCpuComparison)
            {
                if (asset.debugMesh == null)
                    GenerateDebugMesh(asset);
                var cpu = new GameObject($"{asset.name} (CPU Debug Mesh)");
                Undo.RegisterCreatedObjectUndo(cpu, "Spawn Meshlet Debug Mesh");
                cpu.transform.position = pivot + Vector3.right * (asset.localBounds.size.x * 1.25f + 0.5f);
                cpu.AddComponent<MeshFilter>().sharedMesh = asset.debugMesh;
                cpu.AddComponent<MeshRenderer>().sharedMaterials = DebugMaterials(asset);
            }
            Selection.activeGameObject = go;
            return go;
        }

        /// <summary>CPU 디버그 메시의 서브메시 수만큼 디버그 머티리얼 배열.</summary>
        public static Material[] DebugMaterials(MeshletAsset asset)
        {
            int n = asset.debugMesh != null ? Mathf.Max(1, asset.debugMesh.subMeshCount) : 1;
            var mats = new Material[n];
            for (int i = 0; i < n; i++) mats[i] = asset.debugMaterial;
            return mats;
        }

        static string Sanitize(string name)
        {
            foreach (char c in Path.GetInvalidFileNameChars())
                name = name.Replace(c, '_');
            return string.IsNullOrWhiteSpace(name) ? "Mesh" : name;
        }
    }
}

// MeshletAsset 인스펙터: 빌드 / 검증 / 통계 + 분포 히스토그램 / 디버그 메시 / 씬 배치

using UnityEditor;
using UnityEngine;

namespace HuskyLibs.Rendering.MeshShader.Editor
{
    [CustomEditor(typeof(MeshletAsset))]
    sealed class MeshletAssetEditor : UnityEditor.Editor
    {
        MeshletBuilder.Stats m_Stats;
        int m_StatsVersion = int.MinValue;
        string m_Validation;
        MessageType m_ValidationType;

        public override void OnInspectorGUI()
        {
            var asset = (MeshletAsset)target;
            serializedObject.Update();
            EditorGUILayout.PropertyField(serializedObject.FindProperty(nameof(MeshletAsset.sourceMesh)));
            EditorGUILayout.PropertyField(serializedObject.FindProperty(nameof(MeshletAsset.settings)), true);
            serializedObject.ApplyModifiedProperties();

            using (new EditorGUILayout.HorizontalScope())
            {
                using (new EditorGUI.DisabledScope(asset.sourceMesh == null))
                {
                    if (GUILayout.Button(asset.isValid ? "Rebuild" : "Build", GUILayout.Height(26)))
                    {
                        if (MeshletEditorUtility.Rebuild(asset))
                            RunValidation(asset);
                    }
                    if (GUILayout.Button("Validate", GUILayout.Height(26)))
                        RunValidation(asset);
                }
            }

            if (!asset.isValid)
            {
                EditorGUILayout.HelpBox("meshlet 데이터가 없습니다. sourceMesh 를 지정하고 Build 하세요.", MessageType.Info);
                return;
            }

            if (!asset.hasMaterialAttributes)
                EditorGUILayout.HelpBox($"예전 정점 포맷 ({asset.formatVersion}): UV/탄젠트가 없어 MeshletRenderer 머티리얼의 텍스처/노멀 맵이 나오지 않습니다. Rebuild 하세요.", MessageType.Warning);
            else if (!asset.hasUVs)
                EditorGUILayout.HelpBox("원본 메시에 UV0 가 없습니다: 머티리얼 텍스처는 (0,0) 한 점만 샘플됩니다.", MessageType.Info);

            // 정점 색 (커스텀 셰이더용): 원본에 있는데 에셋에 없으면 (정점 색 지원 전에 빌드한 에셋) 형상을 바꾸지 않고 붙일 수 있다
            bool sourceHasColors = asset.sourceMesh != null && asset.sourceMesh.HasVertexAttribute(UnityEngine.Rendering.VertexAttribute.Color);
            if (sourceHasColors && !asset.hasVertexColors)
            {
                EditorGUILayout.HelpBox("원본 메시에 정점 색이 있지만 이 에셋에는 없습니다. 정점 색을 읽는 커스텀 셰이더 (예: VegetationSSS 의 정점 색 AO) " +
                                        "는 흰색으로 그려집니다.", MessageType.Info);
                if (GUILayout.Button("정점 색 붙이기 (형상 / LOD 는 그대로)"))
                    MeshletEditorUtility.AttachVertexColors(asset);
            }

            if (!string.IsNullOrEmpty(m_Validation))
                EditorGUILayout.HelpBox(m_Validation, m_ValidationType);

            if (m_StatsVersion != asset.version)
            {
                m_Stats = MeshletBuilder.ComputeStats(asset);
                m_StatsVersion = asset.version;
            }

            EditorGUILayout.Space(6);
            EditorGUILayout.LabelField("통계", EditorStyles.boldLabel);
            EditorGUILayout.HelpBox(MeshletBuilder.FormatStats(m_Stats), MessageType.None);
            EditorGUILayout.LabelField("빌드", asset.buildInfo, EditorStyles.wordWrappedMiniLabel);

            DrawSubmeshTable(m_Stats);

            DrawHistogram($"정점 수 분포 (0 ~ {asset.maxVertices})", m_Stats.vertexHistogram, new Color(0.35f, 0.7f, 1f));
            DrawHistogram($"삼각형 수 분포 (0 ~ {asset.maxTriangles})", m_Stats.triangleHistogram, new Color(0.45f, 0.9f, 0.45f));
            DrawHistogram("노멀 콘 cutoff 분포 (0 = 컬링 잘 됨 ~ 1, 컬링 불가 제외)", m_Stats.coneHistogram, new Color(1f, 0.6f, 0.25f));

            if (asset.hasLod)
                DrawLod(asset);

            EditorGUILayout.Space(6);
            EditorGUILayout.LabelField("디버그", EditorStyles.boldLabel);
            using (new EditorGUI.DisabledScope(true))
            {
                EditorGUILayout.ObjectField("Debug Mesh", asset.debugMesh, typeof(Mesh), false);
                EditorGUILayout.ObjectField("Debug Material", asset.debugMaterial, typeof(Material), false);
            }
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button(asset.debugMesh == null ? "Generate CPU Debug Mesh" : "Regenerate CPU Debug Mesh"))
                    MeshletEditorUtility.GenerateDebugMesh(asset);
                if (GUILayout.Button("Spawn in Scene (Mesh Shader + CPU 비교)"))
                    MeshletEditorUtility.Spawn(asset, true);
            }
            EditorGUILayout.HelpBox(
                "CPU Debug Mesh 는 meshlet ID 를 정점 색으로 넣은 일반 메시입니다. MeshletRenderer 의 MeshletId 뷰와 같은 색이 나와야 하며, " +
                "다르면 GPU 경로(버퍼 업로드/인덱스 언패킹/셰이더) 문제입니다.", MessageType.None);
        }

        // ---- LOD (M8-1) ----
        MeshletLodValidator.Report m_LodReport;
        int m_LodReportVersion = int.MinValue;
        float m_PreviewTau;
        Vector2 m_LodScroll;

        void DrawLod(MeshletAsset asset)
        {
            EditorGUILayout.Space(6);
            EditorGUILayout.LabelField($"LOD — 클러스터 DAG ({asset.lodLevelCount} 레벨, 그룹 {asset.lodGroups.Length:N0}, meshlet {asset.baseMeshletCount:N0} + {asset.meshletCount - asset.baseMeshletCount:N0})", EditorStyles.boldLabel);
            EditorGUILayout.HelpBox(asset.lodInfo, MessageType.None);
            EditorGUILayout.HelpBox("LOD 선택(AS)은 아직 없음 (M8-2): MeshletRenderer 는 레벨 0 만 그립니다. 아래 미리보기는 CPU 디버그 메시로 컷을 봅니다.", MessageType.Info);

            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("Validate LOD (DAG / 크랙 / 표면 오차)"))
                {
                    try
                    {
                        EditorUtility.DisplayProgressBar("Meshlet LOD 검증", asset.name, 0.5f);
                        m_LodReport = MeshletLodValidator.Validate(asset);
                        m_LodReportVersion = asset.version;
                        string text = m_LodReport.Summary + System.Environment.NewLine + m_LodReport.FormatCuts();
                        if (m_LodReport.ok) Debug.Log("[Meshlet LOD] " + text, asset);
                        else Debug.LogError("[Meshlet LOD] " + text, asset);
                    }
                    finally
                    {
                        EditorUtility.ClearProgressBar();
                    }
                }
            }
            if (m_LodReport != null && m_LodReportVersion == asset.version)
            {
                EditorGUILayout.HelpBox(m_LodReport.Summary, m_LodReport.ok ? MessageType.Info : MessageType.Error);
                m_LodScroll = EditorGUILayout.BeginScrollView(m_LodScroll, GUILayout.MaxHeight(220));
                EditorGUILayout.TextArea(m_LodReport.FormatCuts(), EditorStyles.wordWrappedMiniLabel);
                EditorGUILayout.EndScrollView();
            }

            // 시점 무관 컷 미리보기: self.error ≤ τ < parent.error
            float maxErr = 0f;
            foreach (var g in asset.lodGroups)
                if (!g.terminal) maxErr = Mathf.Max(maxErr, g.error);
            if (maxErr > 0f)
            {
                float lo = Mathf.Log10(maxErr) - 4f, hi = Mathf.Log10(maxErr) + 0.3f;
                float logTau = m_PreviewTau > 0f ? Mathf.Log10(m_PreviewTau) : lo;
                logTau = EditorGUILayout.Slider("컷 τ (log10, 물체 단위)", logTau, lo, hi);
                m_PreviewTau = logTau <= lo ? 0f : Mathf.Pow(10f, logTau);
                bool[] sel = MeshletLodValidator.SelectCut(asset, m_PreviewTau);
                int n = 0, tris = 0;
                for (int m = 0; m < sel.Length; m++)
                    if (sel[m]) { n++; tris += (int)asset.meshlets[m].triangleCount; }
                EditorGUILayout.LabelField($"τ = {m_PreviewTau:G3} → meshlet {n:N0}, 삼각형 {tris:N0} ({tris / (float)Mathf.Max(1, asset.sourceTriangleCount):P0})", EditorStyles.miniLabel);
                using (new EditorGUILayout.HorizontalScope())
                {
                    if (GUILayout.Button("Debug Mesh = 이 컷 (meshlet 색)"))
                        MeshletEditorUtility.GenerateDebugMesh(asset, m => sel[m], null);
                    if (GUILayout.Button("Debug Mesh = 이 컷 (레벨 색)"))
                        MeshletEditorUtility.GenerateDebugMesh(asset, m => sel[m], m => LevelColor(asset.LodLevelOf(m), asset.lodLevelCount));
                    if (GUILayout.Button("레벨 0"))
                        MeshletEditorUtility.GenerateDebugMesh(asset);
                }
            }
        }

        public static Color LevelColor(int level, int levelCount)
        {
            Color[] palette =
            {
                new Color(0.25f, 0.55f, 1f), new Color(0.3f, 0.85f, 0.4f), new Color(1f, 0.85f, 0.2f), new Color(1f, 0.5f, 0.15f),
                new Color(0.95f, 0.25f, 0.25f), new Color(0.8f, 0.3f, 0.9f), new Color(0.4f, 0.9f, 0.9f), new Color(0.9f, 0.9f, 0.9f),
            };
            return palette[Mathf.Clamp(level, 0, int.MaxValue) % palette.Length];
        }

        void RunValidation(MeshletAsset asset)
        {
            var report = MeshletEditorUtility.Validate(asset);
            m_Validation = "검증 " + report.Summary;
            m_ValidationType = report.ok ? MessageType.Info : MessageType.Error;
            if (report.ok) Debug.Log("[Meshlet] " + m_Validation, asset);
            else Debug.LogError("[Meshlet] " + m_Validation, asset);
        }

        static void DrawSubmeshTable(in MeshletBuilder.Stats stats)
        {
            if (stats.submeshes == null || stats.submeshes.Length == 0)
                return;
            EditorGUILayout.Space(4);
            EditorGUILayout.LabelField($"서브메시 ({stats.submeshes.Length}) — meshlet 은 서브메시 경계를 넘지 않음", EditorStyles.boldLabel);
            using (new EditorGUILayout.HorizontalScope())
            {
                GUILayout.Label("", GUILayout.Width(14));
                GUILayout.Label("#", EditorStyles.miniBoldLabel, GUILayout.Width(22));
                GUILayout.Label("Meshlets", EditorStyles.miniBoldLabel, GUILayout.Width(60));
                GUILayout.Label("Triangles", EditorStyles.miniBoldLabel, GUILayout.Width(64));
                GUILayout.Label("V/m", EditorStyles.miniBoldLabel, GUILayout.Width(40));
                GUILayout.Label("T/m", EditorStyles.miniBoldLabel, GUILayout.Width(40));
                GUILayout.Label("Cone", EditorStyles.miniBoldLabel, GUILayout.Width(40));
                GUILayout.Label("Radius", EditorStyles.miniBoldLabel);
            }
            for (int s = 0; s < stats.submeshes.Length; s++)
            {
                var ss = stats.submeshes[s];
                using (new EditorGUILayout.HorizontalScope())
                {
                    Rect swatch = GUILayoutUtility.GetRect(14, 14, GUILayout.Width(14));
                    EditorGUI.DrawRect(new Rect(swatch.x, swatch.y + 2, 12, 12), MeshletDebugColors.Submesh((uint)s));
                    GUILayout.Label(s.ToString(), EditorStyles.miniLabel, GUILayout.Width(22));
                    if (ss.skipped)
                    {
                        GUILayout.Label($"건너뜀 ({ss.topology} 토폴로지)", EditorStyles.miniLabel);
                        continue;
                    }
                    GUILayout.Label(ss.meshletCount.ToString("N0"), EditorStyles.miniLabel, GUILayout.Width(60));
                    GUILayout.Label(ss.triangleCount.ToString("N0"), EditorStyles.miniLabel, GUILayout.Width(64));
                    GUILayout.Label(ss.avgVertices.ToString("0.0"), EditorStyles.miniLabel, GUILayout.Width(40));
                    GUILayout.Label(ss.avgTriangles.ToString("0.0"), EditorStyles.miniLabel, GUILayout.Width(40));
                    GUILayout.Label(ss.meshletCount > 0 ? (ss.coneCullableCount / (float)ss.meshletCount).ToString("P0") : "-", EditorStyles.miniLabel, GUILayout.Width(40));
                    GUILayout.Label(ss.avgRadius.ToString("0.###"), EditorStyles.miniLabel);
                }
            }
        }

        static void DrawHistogram(string label, int[] bins, Color color)
        {
            if (bins == null || bins.Length == 0)
                return;
            EditorGUILayout.LabelField(label, EditorStyles.miniLabel);
            Rect rect = GUILayoutUtility.GetRect(10, 54, GUILayout.ExpandWidth(true));
            EditorGUI.DrawRect(rect, new Color(0f, 0f, 0f, 0.2f));
            int max = 1;
            foreach (int b in bins) max = Mathf.Max(max, b);
            float w = rect.width / bins.Length;
            for (int i = 0; i < bins.Length; i++)
            {
                float h = (rect.height - 12) * bins[i] / max;
                var bar = new Rect(rect.x + i * w + 1, rect.yMax - h, w - 2, h);
                EditorGUI.DrawRect(bar, color);
                if (bins[i] > 0)
                    GUI.Label(new Rect(rect.x + i * w, rect.y, w, 12), bins[i].ToString(), EditorStyles.centeredGreyMiniLabel);
            }
        }
    }
}

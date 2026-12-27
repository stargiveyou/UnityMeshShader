// MeshletRenderer 인스펙터: 네이티브 상태 / GPU 컬링 통계 / 패스 GPU 시간 / meshlet 선택·피킹·프레이밍 / 컬링 고정

using UnityEditor;
using UnityEngine;
using UnityEngine.Profiling;

namespace HuskyLibs.Rendering.MeshShader.Editor
{
    [CustomEditor(typeof(MeshletRenderer))]
    sealed class MeshletRendererEditor : UnityEditor.Editor
    {
        static bool s_PickMode;
        double m_LastRepaint;
        Recorder m_Recorder;
        string m_RecorderName;
        float m_GpuMs;

        void OnEnable() => EditorApplication.update += Tick;
        void OnDisable() => EditorApplication.update -= Tick;

        void Tick()
        {
            if (EditorApplication.timeSinceStartup - m_LastRepaint < 0.25)
                return;
            m_LastRepaint = EditorApplication.timeSinceStartup;
            var r = (MeshletRenderer)target;
            if (r != null && !string.IsNullOrEmpty(r.samplerName))
            {
                if (m_Recorder == null || !m_Recorder.isValid || m_RecorderName != r.samplerName)
                {
                    m_RecorderName = r.samplerName; // 다른 렌더러들과 한 패스로 합쳐지면 바뀐다
                    m_Recorder = Recorder.Get(m_RecorderName);
                    m_Recorder.enabled = true;
                }
                if (m_Recorder.gpuElapsedNanoseconds > 0)
                    m_GpuMs = m_Recorder.gpuElapsedNanoseconds / 1e6f;
            }
            Repaint();
        }

        public override void OnInspectorGUI()
        {
            var r = (MeshletRenderer)target;
            DrawNativeStatus(r);

            serializedObject.Update();
            DrawPropertiesExcluding(serializedObject, "m_Script", nameof(MeshletRenderer.selectedMeshlet), nameof(MeshletRenderer.submeshVisibility),
                nameof(MeshletRenderer.materials), nameof(MeshletRenderer.instancing), nameof(MeshletRenderer.instanceSource),
                nameof(MeshletRenderer.gridCount), nameof(MeshletRenderer.gridSpacing), nameof(MeshletRenderer.gridJitter),
                nameof(MeshletRenderer.gridRandomYaw), nameof(MeshletRenderer.gridScaleRange), nameof(MeshletRenderer.gridMirrorRatio),
                nameof(MeshletRenderer.gridSeed), nameof(MeshletRenderer.instanceMatrices), nameof(MeshletRenderer.instanceCullDistance));
            DrawInstancing(r, serializedObject);
            bool validAsset = r.asset != null && r.asset.isValid;
            if (!validAsset)
                EditorGUILayout.PropertyField(serializedObject.FindProperty(nameof(MeshletRenderer.materials)), true);
            else
                DrawMaterials(r, serializedObject);
            serializedObject.ApplyModifiedProperties();

            if (!validAsset)
                return;

            DrawLodAssetWarning(r);
            DrawSubmeshes(r);
            DrawSelection(r);
            DrawCulling(r);
            DrawStats(r);
        }

        // ------------------------------------------------------------------
        // LOD: lodMode 가 켜져 있는데 에셋에 LOD 데이터가 없으면 레벨 0 만 그려진다 (2026-12-01) → 경고 + 같은 원본 메시의 LOD 에셋으로 바꾸기
        // ------------------------------------------------------------------

        MeshletAsset m_LodCandidateFor;
        MeshletAsset m_LodCandidate;

        void DrawLodAssetWarning(MeshletRenderer r)
        {
            if (r.lodMode == MeshletLodMode.Off || r.asset.hasLod)
                return;
            if (m_LodCandidateFor != r.asset)
            {
                m_LodCandidateFor = r.asset;
                m_LodCandidate = null;
                if (r.asset.sourceMesh != null)
                    foreach (string guid in AssetDatabase.FindAssets("t:MeshletAsset"))
                    {
                        var a = AssetDatabase.LoadAssetAtPath<MeshletAsset>(AssetDatabase.GUIDToAssetPath(guid));
                        if (a != null && a != r.asset && a.hasLod && a.sourceMesh == r.asset.sourceMesh)
                        {
                            m_LodCandidate = a;
                            break;
                        }
                    }
            }
            EditorGUILayout.HelpBox($"LOD Mode 가 {r.lodMode} 이지만 에셋 '{r.asset.name}' 에 LOD 데이터가 없어 레벨 0 만 그립니다 (LOD / 크로스페이드 미적용). " +
                                    (m_LodCandidate != null
                                        ? $"같은 원본 메시의 LOD 에셋: {m_LodCandidate.name}"
                                        : "MeshletAsset 설정에서 LOD 를 켜고 Rebuild 하세요."), MessageType.Warning);
            if (m_LodCandidate != null && GUILayout.Button($"LOD 에셋으로 바꾸기 ({m_LodCandidate.name})"))
            {
                Undo.RecordObjects(targets, "Use LOD Meshlet Asset");
                foreach (Object t in targets)
                    if (t is MeshletRenderer mr && mr.asset == r.asset)
                    {
                        mr.asset = m_LodCandidate;
                        EditorUtility.SetDirty(mr);
                    }
            }
        }

        // ------------------------------------------------------------------
        // 머티리얼: 서브메시마다 한 칸 + 감지 결과 요약
        // ------------------------------------------------------------------

        static void DrawMaterials(MeshletRenderer r, SerializedObject so)
        {
            MeshletAsset a = r.asset;
            SerializedProperty list = so.FindProperty(nameof(MeshletRenderer.materials));
            EditorGUILayout.Space(6);
            using (new EditorGUILayout.HorizontalScope())
            {
                EditorGUILayout.LabelField($"머티리얼 ({a.submeshCount} 서브메시)", EditorStyles.boldLabel);
                if (GUILayout.Button(new GUIContent("원본에서 가져오기", "같은 GameObject 의 MeshRenderer → 원본 메시를 쓰는 프리팹 → 원본 모델(FBX) → 열린 씬 순으로 찾는다"),
                        EditorStyles.miniButtonLeft, GUILayout.Width(110)))
                {
                    Material[] found = MeshletEditorUtility.FindSourceMaterials(a, r.gameObject, out string from);
                    if (found == null)
                        Debug.LogWarning($"[Meshlet] '{(a.sourceMesh ? a.sourceMesh.name : a.name)}' 를 쓰는 MeshRenderer 를 찾지 못했습니다.", r);
                    else
                    {
                        AssignAll(list, found);
                        Debug.Log($"[Meshlet] 머티리얼 {found.Length}개를 가져왔습니다: {from}", r);
                    }
                }
                if (GUILayout.Button("Clear", EditorStyles.miniButtonRight, GUILayout.Width(44)))
                    list.arraySize = 0;
            }

            bool needsVertexColors = false;
            for (int s = 0; s < a.submeshCount; s++)
            {
                Material current = s < list.arraySize ? list.GetArrayElementAtIndex(s).objectReferenceValue as Material : null;
                using (new EditorGUILayout.HorizontalScope())
                {
                    Rect swatch = GUILayoutUtility.GetRect(14, 16, GUILayout.Width(14));
                    EditorGUI.DrawRect(new Rect(swatch.x, swatch.y + 3, 12, 12), MeshletDebugColors.Submesh((uint)s));
                    EditorGUI.BeginChangeCheck();
                    var picked = (Material)EditorGUILayout.ObjectField($"#{s}", current, typeof(Material), false);
                    if (EditorGUI.EndChangeCheck())
                    {
                        if (list.arraySize <= s) list.arraySize = s + 1;
                        list.GetArrayElementAtIndex(s).objectReferenceValue = picked;
                    }
                }
                EditorGUI.indentLevel++;
                MeshletMaterialInfo info = MeshletMaterialReader.Read(current);
                EditorGUILayout.LabelField(info.Summary(), EditorStyles.miniLabel);
                EditorGUI.indentLevel--;
                needsVertexColors |= info.usesVertexColor && !a.hasVertexColors;
            }
            if (needsVertexColors)
                EditorGUILayout.HelpBox("정점 색을 읽는 커스텀 셰이더가 있지만 에셋에 정점 색이 없습니다 (흰색으로 그려짐). " +
                                        "MeshletAsset 인스펙터의 '정점 색 붙이기' 또는 Rebuild 로 넣을 수 있습니다.", MessageType.Info);
            if (list.arraySize > a.submeshCount)
                EditorGUILayout.HelpBox($"머티리얼이 서브메시보다 {list.arraySize - a.submeshCount}개 많습니다 (남는 것은 무시).", MessageType.None);

            if (!a.hasMaterialAttributes)
            {
                using (new EditorGUILayout.HorizontalScope())
                {
                    EditorGUILayout.HelpBox("에셋이 예전 정점 포맷(UV/탄젠트 없음)이라 텍스처/노멀 맵이 나오지 않습니다.", MessageType.Warning);
                    if (GUILayout.Button("에셋 Rebuild", GUILayout.Width(90), GUILayout.Height(38)))
                        MeshletEditorUtility.Rebuild(a);
                }
            }
            if (r.debugMode != MeshletDebugMode.Lit && list.arraySize > 0)
            {
                using (new EditorGUILayout.HorizontalScope())
                {
                    EditorGUILayout.HelpBox("머티리얼 셰이딩은 Debug Mode = Lit (Material) 에서 보입니다 (양면 머티리얼의 콘 컬링 해제는 모든 모드에 적용).", MessageType.None);
                    if (GUILayout.Button("Lit 으로", GUILayout.Width(70), GUILayout.Height(38)))
                        so.FindProperty(nameof(MeshletRenderer.debugMode)).enumValueIndex = (int)MeshletDebugMode.Lit;
                }
            }
        }

        // ------------------------------------------------------------------
        // GPU 인스턴싱: 방식 / 소스 / Grid 설정 / 현재 배치
        // ------------------------------------------------------------------

        static void DrawInstancing(MeshletRenderer r, SerializedObject so)
        {
            EditorGUILayout.Space(6);
            EditorGUILayout.LabelField("GPU Instancing", EditorStyles.boldLabel);
            SerializedProperty mode = so.FindProperty(nameof(MeshletRenderer.instancing));
            EditorGUILayout.PropertyField(mode);
            if (mode.enumValueIndex == (int)MeshletInstancingMode.Off)
                return;

            EditorGUI.indentLevel++;
            SerializedProperty source = so.FindProperty(nameof(MeshletRenderer.instanceSource));
            EditorGUILayout.PropertyField(source);
            if (source.enumValueIndex == (int)MeshletInstanceSource.Grid)
            {
                EditorGUILayout.PropertyField(so.FindProperty(nameof(MeshletRenderer.gridCount)));
                EditorGUILayout.PropertyField(so.FindProperty(nameof(MeshletRenderer.gridSpacing)));
                EditorGUILayout.PropertyField(so.FindProperty(nameof(MeshletRenderer.gridJitter)));
                EditorGUILayout.PropertyField(so.FindProperty(nameof(MeshletRenderer.gridRandomYaw)));
                EditorGUILayout.PropertyField(so.FindProperty(nameof(MeshletRenderer.gridScaleRange)));
                EditorGUILayout.PropertyField(so.FindProperty(nameof(MeshletRenderer.gridMirrorRatio)));
                EditorGUILayout.PropertyField(so.FindProperty(nameof(MeshletRenderer.gridSeed)));
            }
            else
            {
                int n = so.FindProperty(nameof(MeshletRenderer.instanceMatrices)).arraySize;
                EditorGUILayout.HelpBox($"instanceMatrices {n:N0}개 (렌더러 로컬 공간). 코드에서 MeshletRenderer.SetInstances(matrices) 로 지정합니다.", MessageType.None);
            }
            SerializedProperty cullDistance = so.FindProperty(nameof(MeshletRenderer.instanceCullDistance));
            EditorGUILayout.PropertyField(cullDistance, new GUIContent("Cull Distance", cullDistance.tooltip));
            if (cullDistance.floatValue > 0f && r.isActiveAndEnabled && r.allInstancesBeyondCullDistance)
                EditorGUILayout.HelpBox($"Game 카메라: 모든 인스턴스가 {cullDistance.floatValue:0.##} 밖 → 패스 없음 (GPU 통계는 마지막으로 그린 때 값).", MessageType.None);

            var want = (MeshletInstancingMode)mode.enumValueIndex;
            string support = MeshShaderNative.isLoaded && !MeshShaderNative.supportsIndirect ? " (이 디바이스/DLL 은 Indirect 미지원 → Direct)" : "";
            string effective = r.isActiveAndEnabled && r.instanceCount > 0 && r.effectiveInstancing != want && r.effectiveInstancing != MeshletInstancingMode.Off
                ? $" → 실제 {r.effectiveInstancing}" : "";
            int hidden = r.instanceCount - r.visibleInstanceCount;
            EditorGUILayout.HelpBox(
                $"인스턴스 {r.instanceCount:N0} (거울상 {r.mirroredInstanceCount:N0}{(hidden > 0 ? $", 숨김 {hidden:N0}" : "")}) | 배치 {r.batchCount} × 보이는 서브메시 = 이벤트 수{effective}{support}\n" +
                "플러그인 동적 버퍼: SetInstanceTransforms / SetInstanceColors / SetInstanceVisible 로 일부만 갱신 (바뀐 범위만 업로드).\n" +
                (want == MeshletInstancingMode.Direct
                    ? "Direct: DispatchMesh(meshlet 그룹, 인스턴스) — 컬링된 인스턴스도 AS 그룹이 실행된다."
                    : "Indirect: CS 가 보이는 인스턴스만 압축 → ExecuteIndirect(DISPATCH_MESH), 인자 Y 는 GPU 카운터."),
                MessageType.None);
            EditorGUI.indentLevel--;
        }

        static void AssignAll(SerializedProperty list, Material[] materials)
        {
            list.arraySize = materials.Length;
            for (int i = 0; i < materials.Length; i++)
                list.GetArrayElementAtIndex(i).objectReferenceValue = materials[i];
        }

        static void DrawNativeStatus(MeshletRenderer r)
        {
            string native = MeshShaderNative.isLoaded
                ? $"{MeshShaderNative.dllName} | Tier {MeshShaderNative.meshShaderTier} | meshlet draws {MeshShaderNative.meshletDrawCount:N0} | fails {MeshShaderNative.failCount}"
                : "네이티브 플러그인 미로드";
            string error = MeshShaderNative.isLoaded ? MeshShaderNative.LastError : string.Empty;
            bool bad = !MeshShaderNative.isLoaded || !string.IsNullOrEmpty(error) || r.status.StartsWith("비활성");
            EditorGUILayout.HelpBox($"{r.status}\n{native}" + (string.IsNullOrEmpty(error) ? "" : $"\n마지막 오류: {error}"),
                bad ? MessageType.Warning : MessageType.Info);
        }

        static void DrawSubmeshes(MeshletRenderer r)
        {
            MeshletAsset a = r.asset;
            r.SyncSubmeshVisibility();
            EditorGUILayout.Space(6);
            using (new EditorGUILayout.HorizontalScope())
            {
                EditorGUILayout.LabelField($"서브메시 ({a.submeshCount}) — 서브메시마다 DispatchMesh", EditorStyles.boldLabel);
                if (GUILayout.Button("All", EditorStyles.miniButtonLeft, GUILayout.Width(40)))
                    SetAll(r, true);
                if (GUILayout.Button("None", EditorStyles.miniButtonRight, GUILayout.Width(44)))
                    SetAll(r, false);
            }
            for (int s = 0; s < a.submeshCount; s++)
            {
                MeshletSubmesh sub = a.GetSubmesh(s);
                using (new EditorGUILayout.HorizontalScope())
                {
                    Rect swatch = GUILayoutUtility.GetRect(14, 16, GUILayout.Width(14));
                    EditorGUI.DrawRect(new Rect(swatch.x, swatch.y + 3, 12, 12), MeshletDebugColors.Submesh((uint)s));
                    using (new EditorGUI.DisabledScope(sub.skipped))
                    {
                        EditorGUI.BeginChangeCheck();
                        bool visible = EditorGUILayout.ToggleLeft(
                            sub.skipped ? $"#{s}  건너뜀 ({sub.topology})" : $"#{s}  meshlet {sub.meshletCount:N0} ({sub.meshletOffset}~{sub.meshletOffset + sub.meshletCount - 1}), 삼각형 {sub.triangleCount:N0}",
                            r.IsSubmeshVisible(s));
                        if (EditorGUI.EndChangeCheck())
                        {
                            Undo.RecordObject(r, "Toggle Submesh");
                            r.SetSubmeshVisible(s, visible);
                            SceneView.RepaintAll();
                        }
                        if (GUILayout.Button("Solo", EditorStyles.miniButton, GUILayout.Width(40)))
                        {
                            Undo.RecordObject(r, "Solo Submesh");
                            for (int i = 0; i < a.submeshCount; i++) r.SetSubmeshVisible(i, i == s);
                            SceneView.RepaintAll();
                        }
                        if (GUILayout.Button("Select", EditorStyles.miniButton, GUILayout.Width(46)) && sub.meshletCount > 0)
                        {
                            Undo.RecordObject(r, "Select Meshlet");
                            r.selectedMeshlet = (int)sub.meshletOffset;
                            SceneView.RepaintAll();
                        }
                    }
                }
            }
        }

        static void SetAll(MeshletRenderer r, bool visible)
        {
            Undo.RecordObject(r, "Toggle Submeshes");
            for (int i = 0; i < r.asset.submeshCount; i++) r.SetSubmeshVisible(i, visible);
            SceneView.RepaintAll();
        }

        void DrawSelection(MeshletRenderer r)
        {
            MeshletAsset a = r.asset;
            EditorGUILayout.Space(6);
            EditorGUILayout.LabelField("선택한 meshlet", EditorStyles.boldLabel);
            using (new EditorGUILayout.HorizontalScope())
            {
                EditorGUI.BeginChangeCheck();
                int sel = EditorGUILayout.IntSlider(r.selectedMeshlet, 0, a.meshletCount - 1);
                if (GUILayout.Button("◀", GUILayout.Width(26))) sel = Mathf.Max(0, sel - 1);
                if (GUILayout.Button("▶", GUILayout.Width(26))) sel = Mathf.Min(a.meshletCount - 1, sel + 1);
                if (EditorGUI.EndChangeCheck())
                {
                    Undo.RecordObject(r, "Select Meshlet");
                    r.selectedMeshlet = sel;
                    SceneView.RepaintAll();
                }
            }

            int m = Mathf.Clamp(r.selectedMeshlet, 0, a.meshletCount - 1);
            MeshletDesc d = a.meshlets[m];
            MeshletBounds b = a.bounds[m];
            string cone = b.coneCutoff >= 1f
                ? "콘 컬링 불가 (노멀이 넓게 퍼짐)"
                : $"cutoff {b.coneCutoff:0.000} → 노멀 확산 반각 {Mathf.Asin(b.coneCutoff) * Mathf.Rad2Deg:0.0}°";
            int sm = a.SubmeshOf(m);
            EditorGUILayout.HelpBox(
                $"서브메시 #{sm} (서브메시 내 {m - (int)a.GetSubmesh(sm).meshletOffset}번째){(r.IsSubmeshVisible(sm) ? "" : " — 숨김 상태")}\n" +
                $"정점 {d.vertexCount}/{a.maxVertices}, 삼각형 {d.triangleCount}/{a.maxTriangles}\n" +
                $"구 중심 {b.center:F3}, 반지름 {b.radius:0.###}\n{cone}", MessageType.None);

            using (new EditorGUILayout.HorizontalScope())
            {
                s_PickMode = GUILayout.Toggle(s_PickMode, "Scene 뷰 클릭으로 선택", "Button");
                if (GUILayout.Button("Frame in Scene View"))
                    FrameMeshlet(r, m);
                if (GUILayout.Button(r.highlightSelected ? "Highlight OFF" : "Highlight ON"))
                {
                    Undo.RecordObject(r, "Toggle Highlight");
                    r.highlightSelected = !r.highlightSelected;
                }
            }
        }

        static void DrawCulling(MeshletRenderer r)
        {
            if (!r.freezeCulling)
                return;
            using (new EditorGUILayout.HorizontalScope())
            {
                float distance = r.effectiveInstanceCullDistance;
                bool instanceGizmos = r.instancing != MeshletInstancingMode.Off && r.drawInstanceGizmos;
                EditorGUILayout.HelpBox(r.hasFrozenCulling
                    ? "컬링 고정됨 (주황색 프러스텀" +
                      (distance > 0f ? $", 하늘색 구 = 거리 컬링 범위 {distance:0.##} — 인스턴스 구가 닿으면 그림" : "") +
                      "). Scene 뷰에서 둘러보며 컬링 결과를 확인하세요." +
                      (instanceGizmos
                          ? "\n인스턴스 구: 그려짐 = 인스턴스 색" + (distance > 0f ? ", 거리 밖 = 회색" : "") + (r.frustumCulling ? ", 프러스텀 밖 = 빨간색" : "")
                          : "")
                    : "Game 카메라가 다음에 그려질 때 컬링이 고정됩니다.", MessageType.None);
                if (GUILayout.Button("다시 고정", GUILayout.Width(80), GUILayout.Height(38)))
                    r.ClearFrozenCulling();
            }
        }

        void DrawStats(MeshletRenderer r)
        {
            EditorGUILayout.Space(6);
            EditorGUILayout.LabelField("GPU 통계 (Game 카메라)", EditorStyles.boldLabel);
            MeshletGpuStats s = r.lastStats;
            if (!s.valid)
            {
                EditorGUILayout.HelpBox(r.collectStats ? "아직 수신된 통계가 없습니다 (Game 뷰가 그려져야 함)." : "collectStats 가 꺼져 있습니다.", MessageType.None);
                return;
            }
            float tested = Mathf.Max(1, s.tested);
            uint hizCulled = s.instancesOccluded - System.Math.Min(s.instancesOccluded, s.instancesRecovered);
            uint distanceCulled = System.Math.Min(s.instancesDistanceCulled, s.instancesCulled);
            uint frustumCulled = s.instancesCulled - distanceCulled - System.Math.Min(s.instancesCulled - distanceCulled, hizCulled);
            string instances = s.instancesTested == 0
                ? ""
                : $"인스턴스 {s.instancesTested:N0} → 컬링 {s.instancesCulled:N0} ({s.instancesCulled / (float)s.instancesTested:P0}: " +
                  (distanceCulled > 0 || r.effectiveInstanceCullDistance > 0f ? $"거리 {distanceCulled:N0} + " : "") +
                  $"프러스텀 {frustumCulled:N0} + HiZ {hizCulled:N0}), " +
                  $"그림 {s.instancesTested - s.instancesCulled:N0}\n" +
                  (s.instancesOccluded > 0 ? $"  HiZ: 1차 보류 {s.instancesOccluded:N0} → 2차에서 다시 보임 {s.instancesRecovered:N0}\n" : "");
            bool shadingKnown = r.shadingPathFrame >= 0 && Time.frameCount - r.shadingPathFrame <= 2;
            bool drawnInGBuffer = shadingKnown && r.shadingPathStatus.StartsWith("G 버퍼", System.StringComparison.Ordinal);
            string shading = $"셰이딩: {(shadingKnown ? r.shadingPathStatus : "그리지 않음")}\n";
            string hiz = !r.occlusionCulling ? "HiZ 오클루전: Off\n"
                : !MeshletHiZ.enabled ? "HiZ 오클루전: 전역 스위치 꺼짐\n"
                : !MeshShaderNative.supportsHiZ ? "HiZ 오클루전: DLL / 장치 미지원\n"
                : r.passEvent != MeshletHiZ.k_Event && !drawnInGBuffer ? $"HiZ 오클루전: passEvent 가 {MeshletHiZ.k_Event} 가 아님\n"
                : $"HiZ 오클루전: 켬 (Direct / 인스턴싱 끔은 Indirect 가 HiZ 를 만드는 카메라에서만, meshlet HiZ 컬링 {s.meshletsOccluded:N0})\n";
            string motion = r.motionVectors == MeshletMotionVectorMode.Off
                ? "모션 벡터: Off\n"
                : $"모션 벡터: {(r.motionVectorFrame >= 0 && Time.frameCount - r.motionVectorFrame <= 2 ? "기록 중" : "기록 안 함")} ({r.motionVectorStatus})\n";
            string shadows = r.shadowCasting == UnityEngine.Rendering.ShadowCastingMode.Off
                ? "그림자: Off\n"
                : $"그림자 ({r.shadowCasting}): {(r.shadowFrame >= 0 && Time.frameCount - r.shadowFrame <= 2 ? r.shadowStatus : "그리지 않음")}\n";
            string receive = !r.receiveShadows
                ? "그림자 받기: Off\n"
                : $"그림자 받기: {(r.shadowReceiveFrame >= 0 && Time.frameCount - r.shadowReceiveFrame <= 2 ? r.shadowReceiveStatus : "그리지 않음")}\n";
            receive += r.screenSpaceAmbientOcclusion == MeshletSsaoMode.Off
                ? "SSAO 프리패스: Off\n"
                : $"SSAO 프리패스: {(r.ssaoFrame >= 0 && Time.frameCount - r.ssaoFrame <= 2 ? r.ssaoStatus : "넣지 않음")}\n";
            receive += $"데칼 (DBuffer): {(r.decalFrame >= 0 && Time.frameCount - r.decalFrame <= 2 ? r.decalStatus : "그리지 않음")}\n";
            receive += !r.rayTracing
                ? "레이트레이싱 그림자: Off\n"
                : $"레이트레이싱 그림자: {(r.rayTracingFrame >= 0 && Time.frameCount - r.rayTracingFrame <= 2 ? r.rayTracingStatus : "그리지 않음")}\n" +
                  $"  방식: {MeshletRayTracing.modeStatus} / URP 수신자: {MeshletRayTracing.sceneReceiverStatus}\n";
            receive += $"배칭: {r.batchStatus} (전체: 렌더러 {MeshletBatcher.rendererCount}, 그룹 {MeshletBatcher.activeGroupCount}개에 {MeshletBatcher.batchedRendererCount}개)\n";
            string lod = r.asset == null || !r.asset.hasLod
                ? "LOD: 에셋에 LOD 없음\n"
                : r.lodActive
                    ? $"LOD: {(r.lodForceLevel >= 0 ? $"레벨 {r.lodForceLevel} 고정" : $"τ {r.lodPixelError:0.##} px")}" +
                      (r.lodCrossFadeActive
                          ? $", 크로스페이드 {r.lodCrossFadeWidth:0.##} 옥타브 (τ·{Mathf.Pow(2f, (MeshletRenderer.lodCrossFadeBandPosition - 1f) * r.lodCrossFadeWidth):0.##} ~ " +
                            $"τ·{Mathf.Pow(2f, MeshletRenderer.lodCrossFadeBandPosition * r.lodCrossFadeWidth):0.##}, 구간 meshlet 은 두 레벨 모두)"
                          : "") +
                      $" — 테스트 = 컷에 든 meshlet (전체 {r.asset.meshletCount:N0}, 레벨 0 = {r.asset.baseMeshletCount:N0})\n"
                    : "LOD: Off (레벨 0)\n";
            EditorGUILayout.HelpBox(
                instances + shading + hiz + motion + shadows + receive + lod +
                $"테스트 {s.tested:N0} meshlets{(instances.Length > 0 ? " (컬링되지 않은 인스턴스의 것만)" : "")}\n" +
                $"  프러스텀 컬링 {s.frustumCulled:N0} ({s.frustumCulled / tested:P0})\n" +
                $"  콘(백페이스) 컬링 {s.coneCulled:N0} ({s.coneCulled / tested:P0})\n" +
                $"  그림 {s.drawn:N0} ({s.drawn / tested:P0}) → 삼각형 {s.triangles:N0}, 정점 {s.vertices:N0}\n" +
                $"패스 GPU {m_GpuMs:0.000} ms (모든 카메라 합{(r.samplerRendererCount > 1 ? $", 함께 그리는 렌더러 {r.samplerRendererCount}개의 합" : "")}) | " +
                $"수신 프레임 {s.frame}", MessageType.None);
        }

        static void FrameMeshlet(MeshletRenderer r, int m)
        {
            var view = SceneView.lastActiveSceneView;
            if (view == null)
                return;
            MeshletBounds b = r.asset.bounds[m];
            Vector3 c = r.transform.TransformPoint(b.center);
            Vector3 s = r.transform.lossyScale;
            float radius = b.radius * Mathf.Max(Mathf.Abs(s.x), Mathf.Max(Mathf.Abs(s.y), Mathf.Abs(s.z)));
            view.Frame(new Bounds(c, Vector3.one * radius * 2.5f), false);
        }

        // ------------------------------------------------------------------
        // Scene 뷰 피킹: 마우스 레이 → (구 테스트) → 삼각형 교차 → meshlet
        // ------------------------------------------------------------------

        void OnSceneGUI()
        {
            if (!s_PickMode)
                return;
            var r = (MeshletRenderer)target;
            if (r.asset == null || !r.asset.isValid)
                return;

            Event e = Event.current;
            int id = GUIUtility.GetControlID(FocusType.Passive);
            if (e.type == EventType.Layout)
                HandleUtility.AddDefaultControl(id);
            if (e.type != EventType.MouseDown || e.button != 0 || e.alt)
                return;

            Ray world = HandleUtility.GUIPointToWorldRay(e.mousePosition);
            Matrix4x4 w2o = r.transform.worldToLocalMatrix;
            Vector3 o = w2o.MultiplyPoint3x4(world.origin);
            Vector3 dir = w2o.MultiplyVector(world.direction).normalized;

            int hit = Pick(r, o, dir);
            if (hit >= 0)
            {
                Undo.RecordObject(r, "Pick Meshlet");
                r.selectedMeshlet = hit;
                Repaint();
                SceneView.RepaintAll();
            }
            e.Use();
        }

        static int Pick(MeshletRenderer r, Vector3 origin, Vector3 dir)
        {
            MeshletAsset a = r.asset;
            float best = float.MaxValue;
            int bestMeshlet = -1;
            for (int m = 0; m < a.meshletCount; m++)
            {
                if (!r.IsSubmeshVisible(a.SubmeshOf(m)))
                    continue; // 숨긴 서브메시는 피킹 대상에서 제외
                MeshletBounds b = a.bounds[m];
                Vector3 oc = b.center - origin;
                float tc = Vector3.Dot(oc, dir);
                if (tc + b.radius < 0f || (oc - dir * tc).sqrMagnitude > b.radius * b.radius || tc - b.radius > best)
                    continue;
                MeshletDesc d = a.meshlets[m];
                for (int t = 0; t < d.triangleCount; t++)
                {
                    a.GetTriangle(m, t, out int i0, out int i1, out int i2);
                    if (RayTriangle(origin, dir, a.vertices[i0].position, a.vertices[i1].position, a.vertices[i2].position, out float dist) && dist < best)
                    {
                        best = dist;
                        bestMeshlet = m;
                    }
                }
            }
            return bestMeshlet;
        }

        // Möller–Trumbore (양면)
        static bool RayTriangle(Vector3 o, Vector3 d, Vector3 a, Vector3 b, Vector3 c, out float t)
        {
            t = 0f;
            Vector3 e1 = b - a, e2 = c - a;
            Vector3 p = Vector3.Cross(d, e2);
            float det = Vector3.Dot(e1, p);
            if (Mathf.Abs(det) < 1e-12f) return false;
            float inv = 1f / det;
            Vector3 s = o - a;
            float u = Vector3.Dot(s, p) * inv;
            if (u < 0f || u > 1f) return false;
            Vector3 q = Vector3.Cross(s, e1);
            float v = Vector3.Dot(d, q) * inv;
            if (v < 0f || u + v > 1f) return false;
            t = Vector3.Dot(e2, q) * inv;
            return t > 0f;
        }
    }
}

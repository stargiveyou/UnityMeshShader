// 플레이어 빌드 테스트 전용 씬을 만든다 (unity script eval, EDIT mode, 2026-11-30).
// 작업용 씬 (Meshlet.unity) 은 내용이 계속 바뀌므로 (2026-11-30 에는 MeshletRenderer 가 하나도 없었다) 플레이어 테스트가 기대는 것들을
// 전용 씬에 둔다: Assets/_HuskyWork/MeshShader/PlayerTest/Scene/MeshletPlayerTest.unity (+ 지면 머티리얼 PlayerTestGround.mat).
//   - "Main Camera", "Directional Light" (작업용 씬의 라이트 방향 / 색을 복사, 소프트 섀도)
//   - "HMS Template Tree"  MeshletRenderer: CherryTree LOD 에셋 + VegetationSSS 머티리얼 (드라이버의 기본 에셋 / 머티리얼)
//   - "HMS Template Gate"  MeshletRenderer: Gate LOD 에셋 + URP Lit 머티리얼 (cm 단위 → 6 m 로 스케일)
//   - "HMS Ground" (URP 평면), "HMS Cube" (URP 큐브, 떠 있음) — 레이트레이싱 그림자의 URP 수신자 / 씬 가리개
// 씬은 Additive 로 만들어 저장하고 바로 닫는다 — 열려 있는 씬은 건드리지 않는다. EditorBuildSettings 에도 넣지 않는다
// (playerBuild.cs 가 scenes 로 직접 지정). 다시 실행하면 덮어쓴다.
using UnityEngine;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine.SceneManagement;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using HuskyLibs.Rendering.MeshShader;
using System.Linq;
using System.Collections.Generic;

const string kDir = "Assets/_HuskyWork/MeshShader/PlayerTest/Scene";
const string kScenePath = kDir + "/MeshletPlayerTest.unity";
const string kGroundPath = kDir + "/PlayerTestGround.mat";
if (EditorApplication.isPlaying || EditorApplication.isCompiling)
    return "abort: editor is playing or compiling";
if (!AssetDatabase.IsValidFolder(kDir))
    AssetDatabase.CreateFolder("Assets/_HuskyWork/MeshShader/PlayerTest", "Scene");

// 지면 / 큐브 머티리얼 (URP Lit — 빌드에 URP Lit 과 그 변형이 들어가게 에셋으로 둔다)
var ground = AssetDatabase.LoadAssetAtPath<Material>(kGroundPath);
if (ground == null)
{
    ground = new Material(Shader.Find("Universal Render Pipeline/Lit")) { name = "PlayerTestGround" };
    ground.SetColor("_BaseColor", new Color(0.55f, 0.54f, 0.5f));
    ground.SetFloat("_Smoothness", 0.1f);
    AssetDatabase.CreateAsset(ground, kGroundPath);
}

Light sourceSun = Object.FindObjectsByType<Light>().FirstOrDefault(l => l.type == LightType.Directional && l.isActiveAndEnabled);
Scene active = SceneManager.GetActiveScene();
Scene scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
string summary;
try
{
    GameObject New(string name)
    {
        var go = new GameObject(name);
        SceneManager.MoveGameObjectToScene(go, scene);
        return go;
    }
    List<Material> ModelMaterials(MeshletAsset a)
    {
        var model = AssetDatabase.LoadAssetAtPath<GameObject>(AssetDatabase.GetAssetPath(a.sourceMesh));
        foreach (var mf in model.GetComponentsInChildren<MeshFilter>(true))
            if (mf.sharedMesh == a.sourceMesh) return mf.GetComponent<MeshRenderer>().sharedMaterials.ToList();
        return new List<Material>();
    }
    MeshletRenderer Meshlet(string name, string assetName, Vector3 xz, float size, List<Material> materials)
    {
        var a = AssetDatabase.LoadAssetAtPath<MeshletAsset>($"Assets/_HuskyWork/MeshShader/Meshlets/LOD/{assetName}_LOD.asset");
        var go = New(name);
        go.SetActive(false);
        float scale = size > 0f ? size / a.localBounds.extents.magnitude : 1f;
        // 바운드 바닥이 y = 0 (지면) 에 오게
        go.transform.position = new Vector3(xz.x, -(a.localBounds.center.y - a.localBounds.extents.y) * scale, xz.z);
        go.transform.localScale = Vector3.one * scale;
        var r = go.AddComponent<MeshletRenderer>();
        r.asset = a;
        r.materials = materials ?? ModelMaterials(a);
        r.debugMode = MeshletDebugMode.Lit;
        r.SyncSubmeshVisibility();
        go.SetActive(true);
        return r;
    }

    var camGo = New("Main Camera");
    camGo.tag = "MainCamera";
    var cam = camGo.AddComponent<Camera>();
    cam.fieldOfView = 50f; cam.nearClipPlane = 0.1f; cam.farClipPlane = 1000f;
    camGo.AddComponent<AudioListener>();
    var acd = camGo.AddComponent<UniversalAdditionalCameraData>();
    acd.renderPostProcessing = true; acd.antialiasing = AntialiasingMode.None; acd.renderShadows = true;
    camGo.transform.position = new Vector3(5f, 8f, -24f);
    camGo.transform.LookAt(new Vector3(5f, 2.5f, 0f));

    var sunGo = New("Directional Light");
    var sun = sunGo.AddComponent<Light>();
    sun.type = LightType.Directional; sun.shadows = LightShadows.Soft; sun.shadowStrength = 1f;
    sun.intensity = sourceSun ? sourceSun.intensity : 1f;
    sun.color = sourceSun ? sourceSun.color : new Color(1f, 0.957f, 0.839f);
    sunGo.transform.rotation = sourceSun ? sourceSun.transform.rotation : Quaternion.Euler(50f, 330f, 0f);
    sunGo.AddComponent<UniversalAdditionalLightData>();

    string[] treeMats = { "CherryTreeBarkRough_Mat", "CherryTreeKnot_Mat", "CherryTreeBark_Mat", "CherryTree_Mat" };
    var vegetation = treeMats.Select(n => AssetDatabase.LoadAssetAtPath<Material>($"Assets/Scenes/Garden/Art/Vegetation/Materials/{n}.mat")).ToList();
    var tree = Meshlet("HMS Template Tree", "CherryTree_01_LOD0_Meshlets", new Vector3(0f, 0f, 0f), 0f, vegetation.All(m => m != null) ? vegetation : null);
    tree.transform.position = Vector3.zero; // 나무는 피벗이 지면이다 (바운드 바닥은 땅속 뿌리)
    var gate = Meshlet("HMS Template Gate", "Gate_400_01_LOD0_Meshlets", new Vector3(13f, 0f, 1f), 6f, null);
    // Gate 의 바운드 중심은 원점에서 떨어져 있다 → 중심이 (13, ·, 1) 에 오게
    Bounds gb = gate.asset.localBounds;
    float gs = gate.transform.localScale.x;
    gate.transform.position += new Vector3(-gb.center.x * gs, 0f, -gb.center.z * gs);

    var plane = GameObject.CreatePrimitive(PrimitiveType.Plane);
    plane.name = "HMS Ground";
    SceneManager.MoveGameObjectToScene(plane, scene);
    Object.DestroyImmediate(plane.GetComponent<Collider>());
    plane.transform.localScale = Vector3.one * 30f; // 300 m
    plane.GetComponent<MeshRenderer>().sharedMaterial = ground;

    var cube = GameObject.CreatePrimitive(PrimitiveType.Cube);
    cube.name = "HMS Cube";
    SceneManager.MoveGameObjectToScene(cube, scene);
    Object.DestroyImmediate(cube.GetComponent<Collider>());
    Vector3 lightBack = -sunGo.transform.forward;
    cube.transform.position = new Vector3(5f, 0f, -7f) + lightBack * 7f; // 그림자가 (5, 0, -7) 근처 지면에 떨어지게
    cube.transform.localScale = Vector3.one * 2f;
    cube.transform.rotation = Quaternion.Euler(20f, 35f, 10f);
    cube.GetComponent<MeshRenderer>().sharedMaterial = ground;

    bool saved = EditorSceneManager.SaveScene(scene, kScenePath);
    summary = $"saved={saved} {kScenePath}: tree mats [{string.Join(", ", tree.materials.Select(m => m ? m.shader.name : "null"))}], gate mats [{string.Join(", ", gate.materials.Select(m => m ? m.shader.name : "null"))}], " +
              $"gate scale {gs:0.####} pos {gate.transform.position}, tree pos {tree.transform.position}, sun {sunGo.transform.eulerAngles}";
}
finally
{
    EditorSceneManager.CloseScene(scene, true);
    if (active.IsValid())
        SceneManager.SetActiveScene(active);
}
return summary + $" | active scene {SceneManager.GetActiveScene().path} dirty={SceneManager.GetActiveScene().isDirty}";

// UnityMeshShader 모듈 폴더 경로. 문자열로 박아 두지 않고 이 에디터 어셈블리 (.asmdef) 가 놓인 위치에서 찾는다
// → 모듈 폴더를 옮기거나 이름을 바꿔도 (Assets 아래 다른 곳, Packages 아래) 코드를 고칠 필요가 없다.
// 모듈 안의 배치 (Editor / Runtime / Plugins / Meshlets / Source~) 는 그대로라고 가정한다.

using System.IO;
using UnityEditor;
using UnityEditor.Compilation;

namespace HuskyLibs.Rendering.MeshShader.Editor
{
    public static class MeshShaderPaths
    {
        static string s_Root;

        /// <summary>모듈 루트의 프로젝트 상대 경로 (예: "Assets/_HuskyWork/MeshShader"). '/' 구분, 끝에 '/' 없음.</summary>
        public static string Root => s_Root ??= FindRoot();

        /// <summary>네이티브 플러그인 (UnityMeshShader*.dll) 폴더.</summary>
        public static string Plugins => Root + "/Plugins";

        /// <summary>모듈 안의 MeshletAsset 폴더 (예제 에셋). 새 에셋은 MeshletEditorUtility.OutputFolder — 패키지로 설치되면 Assets/Meshlets.</summary>
        public static string Meshlets => Root + "/Meshlets";

        /// <summary>네이티브 소스 / 빌드 스크립트 / 테스트 폴더 ('~' = Unity 가 임포트하지 않음).</summary>
        public static string Source => Root + "/Source~";

        /// <summary>LOD 빌더용 HuskyMeshopt.dll (Unity 가 임포트하지 않는 Editor/Native~ 폴더).</summary>
        public static string MeshoptDll => Root + "/Editor/Native~/HuskyMeshopt.dll";

        /// <summary>프로젝트 상대 경로 → 디스크 절대 경로 (Packages/... 는 실제 패키지 폴더로 바꾼다).</summary>
        public static string ToFullPath(string projectPath)
        {
            string physical = Path.GetFullPath(FileUtil.GetPhysicalPath(projectPath));
            if (File.Exists(physical) || Directory.Exists(physical) || !projectPath.StartsWith("Packages/") || !projectPath.StartsWith(Root + "/"))
                return physical;
            // Native~ 처럼 에셋이 아닌 경로가 그대로 남은 경우: git / tarball 설치 패키지는 Library/PackageCache/<이름>@<해시> 에 있다.
            var package = UnityEditor.PackageManager.PackageInfo.FindForAssetPath(Root);
            return package != null && !string.IsNullOrEmpty(package.resolvedPath)
                ? Path.GetFullPath(Path.Combine(package.resolvedPath, projectPath.Substring(Root.Length + 1)))
                : physical;
        }

        static string FindRoot()
        {
            // <루트>/Editor/UnityMeshShader.Editor.asmdef — 폴더를 옮기면 스크립트가 다시 컴파일되어 이 캐시도 새로 채워진다.
            string anchor = CompilationPipeline.GetAssemblyDefinitionFilePathFromAssemblyName(
                typeof(MeshShaderPaths).Assembly.GetName().Name);
            if (string.IsNullOrEmpty(anchor))
            {
                // .asmdef 없이 컴파일된 경우: 이 스크립트 파일 (<루트>/Editor/MeshShaderPaths.cs) 의 위치로 찾는다.
                foreach (string guid in AssetDatabase.FindAssets($"{nameof(MeshShaderPaths)} t:MonoScript"))
                {
                    string path = AssetDatabase.GUIDToAssetPath(guid);
                    if (Path.GetFileName(path) == nameof(MeshShaderPaths) + ".cs")
                    {
                        anchor = path;
                        break;
                    }
                }
            }
            if (string.IsNullOrEmpty(anchor))
                throw new DirectoryNotFoundException("[UnityMeshShader] 모듈 폴더를 찾지 못했습니다 (UnityMeshShader.Editor.asmdef / MeshShaderPaths.cs 위치를 알 수 없음).");
            return Path.GetDirectoryName(Path.GetDirectoryName(anchor)).Replace('\\', '/');
        }
    }
}

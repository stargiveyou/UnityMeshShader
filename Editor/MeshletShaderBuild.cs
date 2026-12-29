// 에디터에서 네이티브 DLL 빌드 (2026-12-29): Source~/build.bat 을 뒤에서 돌리고 컴파일 오류를 콘솔에 옮긴다.
//
// DLL 이름: 에디터는 한 번 로드한 DLL 을 끝날 때까지 잠근다 → 잠겨 있으면 이름 뒤에 번호를 붙여 새 DLL 로 빌드한다 (켜 둔 채 바로 쓸 수 있다).
//   기본 이름 (UnityMeshShaderU7 등) 은 저장소에 올라가는 파일이라 쓰지 않고 _Project 를 붙인다. 이미 다른 이름을 쓰는 프로젝트는 그 이름을 이어 쓴다.
//   build.bat 의 예전 DLL 지우기는 끄고 (HMS_KEEP_DLLS), 여기서 번호가 붙은 것만 지운다.
// 상태는 SessionState 에 둔다 → 빌드 중에 스크립트가 다시 컴파일돼도 이어서 기다린다.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace HuskyLibs.Rendering.MeshShader.Editor
{
    [InitializeOnLoad]
    public static class MeshletShaderBuild
    {
        const string k_KeyDll = "HuskyLibs.MeshletShaderBuild.dll", k_KeyStart = "HuskyLibs.MeshletShaderBuild.start",
            k_KeyPid = "HuskyLibs.MeshletShaderBuild.pid", k_KeyResult = "HuskyLibs.MeshletShaderBuild.result";
        const string k_Wrapper = "editor_build.cmd", k_Log = "editor_build.log", k_Done = "editor_build.done";
        const int k_LogTail = 15, k_MaxMessages = 50;

#if UNITY_7000_0_OR_NEWER
        const string k_DefaultDll = "UnityMeshShaderU7";
#elif UNITY_6000_7_OR_NEWER
        const string k_DefaultDll = "UnityMeshShaderU67";
#else
        const string k_DefaultDll = "UnityMeshShader";
#endif

        static double s_NextPoll;

        static string BuildFolder => Path.Combine(MeshShaderPaths.ToFullPath(MeshShaderPaths.Source), "Build");
        static string BuildScript => Path.Combine(MeshShaderPaths.ToFullPath(MeshShaderPaths.Source), "build.bat");
        static string DllPath(string dll) => Path.Combine(MeshShaderPaths.ToFullPath(MeshShaderPaths.Plugins), "x86_64", dll + ".dll");

        static MeshletShaderBuild()
        {
            if (isRunning)
                EditorApplication.update += Poll;
        }

        public static bool isRunning => SessionState.GetString(k_KeyDll, "").Length > 0;

        /// <summary>마지막 빌드의 결과 한 줄 (이 에디터 세션).</summary>
        public static string lastResult => SessionState.GetString(k_KeyResult, "");

        static DateTime startTime => new DateTime(long.Parse(SessionState.GetString(k_KeyStart, "0"), CultureInfo.InvariantCulture), DateTimeKind.Utc);

        /// <summary>빌드할 수 없는 이유. 할 수 있으면 null.</summary>
        public static string unavailableReason =>
            Application.platform != RuntimePlatform.WindowsEditor ? "DLL 은 Windows 에서만 빌드할 수 있습니다."
            : !File.Exists(BuildScript) ? $"{MeshShaderPaths.Source}/build.bat 이 없습니다. 저장소를 프로젝트 폴더에 그대로 두고 쓰세요."
            : null;

        // ------------------------------------------------------------------
        // DLL 이름
        // ------------------------------------------------------------------

        /// <summary>번호를 뗀 이름. 저장소의 기본 DLL 을 쓰고 있으면 프로젝트용 이름.</summary>
        public static string BaseDllName(string current, string defaultDll)
        {
            string name = Regex.Replace(current, @"_\d+$", "");
            return name == defaultDll ? defaultDll + "_Project" : name;
        }

        /// <summary>다음에 빌드할 DLL 이름: 잠기지 않은 첫 이름.</summary>
        public static string NextDllName()
        {
            string name = BaseDllName(MeshShaderNative.dllName, k_DefaultDll);
            string candidate = name;
            for (int i = 2; IsLocked(DllPath(candidate)); i++)
                candidate = $"{name}_{i}";
            return candidate;
        }

        static bool IsLocked(string path)
        {
            if (!File.Exists(path))
                return false;
            try
            {
                using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                    return false;
            }
            catch (IOException) { return true; }
            catch (UnauthorizedAccessException) { return true; }
        }

        /// <summary>지금 쓰는 DLL 보다 새로운 셰이더 / 네이티브 소스가 있는가.</summary>
        public static bool NeedsBuild(IEnumerable<MeshletProjectShader> shaders)
        {
            string dll = DllPath(MeshShaderNative.dllName);
            if (!File.Exists(dll))
                return true;
            DateTime built = File.GetLastWriteTimeUtc(dll);
            string source = MeshShaderPaths.ToFullPath(MeshShaderPaths.Source);
            return shaders.Select(s => s.hlslPath)
                .Concat(Directory.GetFiles(Path.Combine(source, "Shaders"), "*.hlsl", SearchOption.AllDirectories))
                .Concat(Directory.GetFiles(Path.Combine(source, "Source"), "*.cpp"))
                .Any(f => File.GetLastWriteTimeUtc(f) > built);
        }

        // ------------------------------------------------------------------
        // 실행
        // ------------------------------------------------------------------

        public static void Start()
        {
            if (isRunning)
                return;
            if (unavailableReason != null)
                throw new InvalidOperationException(unavailableReason);
            string dll = NextDllName();
            Directory.CreateDirectory(BuildFolder);
            File.Delete(Path.Combine(BuildFolder, k_Done));
            // 경로는 %~dp0 로만 쓴다 (cmd 는 이 파일을 OEM 코드 페이지로 읽는다 → 한글 경로를 적으면 깨진다)
            File.WriteAllText(Path.Combine(BuildFolder, k_Wrapper),
                $"@echo off\r\ncall \"%~dp0..\\build.bat\" {dll} > \"%~dp0{k_Log}\" 2>&1\r\n> \"%~dp0{k_Done}\" echo %errorlevel%\r\n", Encoding.ASCII);
            var info = new ProcessStartInfo("cmd.exe", $"/d /c .\\{k_Wrapper}")
            {
                WorkingDirectory = BuildFolder,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            info.EnvironmentVariables["HMS_KEEP_DLLS"] = "1";
            info.EnvironmentVariables.Remove("HMS_BUILD_DIR");
            info.EnvironmentVariables.Remove("HMS_PROJECT_SHADERS");
            using (Process process = Process.Start(info))
                SessionState.SetInt(k_KeyPid, process.Id);
            SessionState.SetString(k_KeyStart, DateTime.UtcNow.Ticks.ToString(CultureInfo.InvariantCulture));
            SessionState.SetString(k_KeyDll, dll);
            SessionState.EraseString(k_KeyResult);
            EditorApplication.update += Poll;
        }

        /// <summary>진행 상황 한 줄. 셰이더는 성공하면 아무것도 출력하지 않으므로 만들어진 파일을 센다.</summary>
        public static string Progress()
        {
            DateTime start = startTime;
            int compiled = Directory.Exists(BuildFolder)
                ? Directory.GetFiles(BuildFolder, "*.cso").Count(f => File.GetLastWriteTimeUtc(f) >= start) : 0;
            return $"{SessionState.GetString(k_KeyDll, "")} 빌드 중: {(DateTime.UtcNow - start).TotalSeconds:0}초, 셰이더 {compiled}개 컴파일";
        }

        static void Poll()
        {
            if (EditorApplication.timeSinceStartup < s_NextPoll)
                return;
            s_NextPoll = EditorApplication.timeSinceStartup + 0.5;
            string done = Path.Combine(BuildFolder, k_Done);
            string exit = null;
            try
            {
                if (File.Exists(done))
                    exit = File.ReadAllText(done).Trim();
                else if (!IsAlive(SessionState.GetInt(k_KeyPid, 0)))
                    exit = File.Exists(done) ? File.ReadAllText(done).Trim() : "중단됨";
            }
            catch (IOException) { }   // cmd 가 쓰는 중
            if (string.IsNullOrEmpty(exit))
                return;
            EditorApplication.update -= Poll;
            string dll = SessionState.GetString(k_KeyDll, "");
            SessionState.EraseString(k_KeyDll);
            Finish(dll, exit);
        }

        static bool IsAlive(int pid)
        {
            try
            {
                using (Process p = Process.GetProcessById(pid))
                    return !p.HasExited;
            }
            catch (ArgumentException) { return false; }
            catch (InvalidOperationException) { return false; }
        }

        static void Finish(string dll, string exit)
        {
            string logPath = Path.Combine(BuildFolder, k_Log);
            string[] log = File.Exists(logPath) ? DecodeLines(File.ReadAllBytes(logPath)) : Array.Empty<string>();
            string projectRoot = Path.GetFullPath(".");
            List<Message> messages = ParseLog(log);
            bool ok = exit == "0";
            foreach (Message m in messages.Where(m => m.isError || IsProjectFile(m.file, projectRoot)).Take(k_MaxMessages))
                Report(m, projectRoot);
            string result;
            if (ok)
            {
                RemoveOldNumbered(dll);
                result = $"{dll}.dll 을 빌드했습니다 ({(DateTime.UtcNow - startTime).TotalSeconds:0}초).";
                Debug.Log("[Meshlet] " + result);
            }
            else
            {
                int errors = messages.Count(m => m.isError);
                result = errors > 0 ? $"빌드 실패: 오류 {errors}개. 콘솔을 확인하세요. 쓰던 DLL 은 그대로입니다."
                    : $"빌드 실패 ({exit}). 콘솔의 로그를 확인하세요. 쓰던 DLL 은 그대로입니다.";
                if (errors == 0)   // 도구를 찾지 못한 경우 등: 로그의 끝을 그대로 보여 준다
                    Debug.LogError($"[Meshlet] DLL 빌드 실패 ({exit}). 전체 로그: {logPath}\n" +
                                   string.Join("\n", log.Where(l => l.Trim().Length > 0).Reverse().Take(k_LogTail).Reverse()));
            }
            SessionState.SetString(k_KeyResult, result);
            if (ok)
                AssetDatabase.Refresh();   // 새 DLL 과 MeshShaderNativeName 임포트 → 스크립트가 다시 컴파일된다
        }

        /// <summary>번호가 붙은 예전 DLL 중 잠기지 않은 것을 지운다. 다른 이름의 DLL 은 건드리지 않는다.</summary>
        static void RemoveOldNumbered(string current)
        {
            string name = Regex.Replace(current, @"_\d+$", "");
            foreach (string path in Directory.GetFiles(Path.GetDirectoryName(DllPath(current)), name + "_*.dll"))
            {
                string file = Path.GetFileNameWithoutExtension(path);
                if (file == current || !Regex.IsMatch(file, "^" + Regex.Escape(name) + @"_\d+$") || IsLocked(path))
                    continue;
                File.Delete(path);
                File.Delete(path + ".meta");
            }
        }

        // ------------------------------------------------------------------
        // 로그
        // ------------------------------------------------------------------

        public struct Message
        {
            public string file;   // 없으면 빈 값
            public int line;
            public string text;
            public bool isError;
        }

        // DXC: 경로:줄:칸: error: 글   MSVC: 경로(줄): error C2065: 글
        static readonly Regex k_Dxc = new Regex(@"^(?:(?<file>.+?):(?<line>\d+):\d+: )?(?<kind>fatal error|error|warning): (?<text>.+)$");
        static readonly Regex k_Msvc = new Regex(@"^(?<file>.+?)\((?<line>\d+)(?:,\d+)?\)\s*: (?<kind>fatal error|error|warning) (?<text>.+)$");

        /// <summary>로그에서 컴파일 오류와 경고를 뽑는다. 같은 셰이더를 여러 변형으로 컴파일하므로 같은 메시지는 한 번만.</summary>
        public static List<Message> ParseLog(IEnumerable<string> lines)
        {
            var result = new List<Message>();
            var seen = new HashSet<string>();
            foreach (string raw in lines)
            {
                string line = raw.TrimEnd();
                Match m = k_Dxc.Match(line);
                if (!m.Success)
                    m = k_Msvc.Match(line);
                if (!m.Success || !seen.Add(line))
                    continue;
                result.Add(new Message
                {
                    file = m.Groups["file"].Value,
                    line = m.Groups["line"].Success ? int.Parse(m.Groups["line"].Value, CultureInfo.InvariantCulture) : 0,
                    text = m.Groups["text"].Value,
                    isError = m.Groups["kind"].Value != "warning",
                });
            }
            return result;
        }

        /// <summary>도구마다 출력 인코딩이 다르다 (DXC 는 UTF-8, cmd / MSVC / Python 은 시스템 코드 페이지) → 줄마다 정한다.</summary>
        public static string[] DecodeLines(byte[] bytes)
        {
            var utf8 = new UTF8Encoding(false, true);
            Encoding system;
            try { system = Encoding.GetEncoding(CultureInfo.CurrentCulture.TextInfo.OEMCodePage); }
            catch (Exception e) when (e is ArgumentException || e is NotSupportedException) { system = Encoding.UTF8; }
            var lines = new List<string>();
            for (int start = 0; start < bytes.Length;)
            {
                int end = Array.IndexOf(bytes, (byte)'\n', start);
                if (end < 0)
                    end = bytes.Length;
                string line;
                try { line = utf8.GetString(bytes, start, end - start); }
                catch (DecoderFallbackException) { line = system.GetString(bytes, start, end - start); }
                lines.Add(line.TrimEnd('\r'));
                start = end + 1;
            }
            return lines.ToArray();
        }

        /// <summary>절대 경로 → 프로젝트 상대 경로 ('/' 구분). 프로젝트 밖이면 그대로.</summary>
        public static string ToProjectPath(string file, string projectRoot)
        {
            string path = file.Replace('\\', '/'), root = projectRoot.Replace('\\', '/').TrimEnd('/') + "/";
            return path.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? path.Substring(root.Length) : path;
        }

        static bool IsProjectFile(string file, string projectRoot) =>
            file.Length > 0 && ToProjectPath(file, projectRoot).StartsWith(MeshletShaderGenerator.Folder + "/", StringComparison.OrdinalIgnoreCase);

        static void Report(Message m, string projectRoot)
        {
            string path = m.file.Length > 0 ? ToProjectPath(m.file, projectRoot) : "";
            string where = path.Length > 0 ? $"<a href=\"{path}\" line=\"{m.line}\">{path}:{m.line}</a>: " : "";
            UnityEngine.Object asset = path.StartsWith("Assets/", StringComparison.Ordinal) ? AssetDatabase.LoadMainAssetAtPath(path) : null;
            if (m.isError)
                Debug.LogError($"[Meshlet] {where}{m.text}", asset);
            else
                Debug.LogWarning($"[Meshlet] {where}{m.text}", asset);
        }
    }
}

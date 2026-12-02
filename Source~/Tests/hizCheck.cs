// HiZ 오클루전 (2026-11-27): DLL 로드 / 레이아웃 / HiZ 지원 확인
using UnityEngine;
using HuskyLibs.Rendering.MeshShader;
using System.Runtime.InteropServices;

bool ok = MeshShaderNative.TryInitialize(out string reason);
return $"init {ok} ({reason}) dll {MeshShaderNative.dllName} tier {MeshShaderNative.meshShaderTier} indirect {MeshShaderNative.supportsIndirect} hiz {MeshShaderNative.supportsHiZ} " +
       $"reversedZ {SystemInfo.usesReversedZBuffer} drawParams {Marshal.SizeOf<MeshletDrawParams>()} hizEvent {Marshal.SizeOf<MeshletHiZEvent>()} " +
       $"fails {MeshShaderNative.failCount} lastError '{MeshShaderNative.LastError}' info '{MeshShaderNative.Info}' playing {UnityEditor.EditorApplication.isPlaying} " +
       $"scene '{UnityEngine.SceneManagement.SceneManager.GetActiveScene().path}' dirty {UnityEngine.SceneManagement.SceneManager.GetActiveScene().isDirty}";

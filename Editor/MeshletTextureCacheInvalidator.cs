// 텍스처가 재임포트되면 GPU 리소스가 새로 만들어지므로 MeshletTextureCache 의 ID3D12Resource* 를 버린다.

using UnityEditor;
using UnityEngine;

namespace HuskyLibs.Rendering.MeshShader.Editor
{
    sealed class MeshletTextureCacheInvalidator : AssetPostprocessor
    {
        static void OnPostprocessAllAssets(string[] imported, string[] deleted, string[] moved, string[] movedFrom)
        {
            if (imported.Length > 0 || deleted.Length > 0)
                MeshletTextureCache.Invalidate();
        }

        // 텍스처 임포트 직전에도 비운다 (같은 프레임에 이전 포인터로 기록하지 않도록)
        void OnPreprocessTexture() => MeshletTextureCache.Invalidate();
    }
}

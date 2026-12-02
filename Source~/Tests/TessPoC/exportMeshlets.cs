// TessPoC: meshlet 에셋 (LOD 에셋의 레벨 0) 을 독립 실행 테스트 (tess_poc.exe) 가 읽는 바이너리로 내보낸다 (unity script eval, EDIT mode, 읽기 전용).
// 형식: uint32 magic 'HMSX', vertexCount, meshletCount, meshletVertices 길이, meshletTriangles 길이
//       → 정점 (float x 12: pos3 nrm3 tan4 uv2) → meshlet (uint x 4) → meshletVertices (uint) → meshletTriangles (uint, 8 비트 x 3)
// 출력: %TEMP%/hms-tess/<이름>.bin
using UnityEngine;
using UnityEditor;
using HuskyLibs.Rendering.MeshShader;
using System.IO;
using System.Text;

var sb = new StringBuilder();
string dir = Path.Combine(Path.GetTempPath(), "hms-tess");
Directory.CreateDirectory(dir);
foreach (string n in new[] { "Cliff_02_LOD0_Meshlets", "Gate_400_01_LOD0_Meshlets" })
{
    var a = AssetDatabase.LoadAssetAtPath<MeshletAsset>("Assets/_HuskyWork/MeshShader/Meshlets/LOD/" + n + "_LOD.asset");
    int baseCount = 0;
    for (int m = 0; m < a.meshletCount; m++) if (a.IsBaseMeshlet(m)) baseCount++;
    string path = Path.Combine(dir, n.Split('_')[0].ToLowerInvariant() + ".bin");
    using (var w = new BinaryWriter(File.Create(path)))
    {
        w.Write(0x58534D48u); w.Write((uint)a.vertices.Length); w.Write((uint)baseCount); w.Write((uint)a.meshletVertices.Length); w.Write((uint)a.meshletTriangles.Length);
        foreach (var v in a.vertices)
        {
            w.Write(v.position.x); w.Write(v.position.y); w.Write(v.position.z);
            w.Write(v.normal.x); w.Write(v.normal.y); w.Write(v.normal.z);
            w.Write(v.tangent.x); w.Write(v.tangent.y); w.Write(v.tangent.z); w.Write(v.tangent.w);
            w.Write(v.uv.x); w.Write(v.uv.y);
        }
        long tris = 0;
        for (int m = 0; m < a.meshletCount; m++)
        {
            if (!a.IsBaseMeshlet(m)) continue;
            var d = a.meshlets[m];
            w.Write(d.vertexOffset); w.Write(d.vertexCount); w.Write(d.triangleOffset); w.Write(d.triangleCount);
            tris += d.triangleCount;
        }
        foreach (uint x in a.meshletVertices) w.Write(x);
        foreach (uint x in a.meshletTriangles) w.Write(x);
        sb.AppendLine($"{path}: verts {a.vertices.Length}, L0 meshlets {baseCount}, tris {tris}, bounds center {a.localBounds.center} size {a.localBounds.size}");
    }
}
return sb.ToString();

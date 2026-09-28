using System.Runtime.InteropServices.JavaScript;
using System.Text.Json;
using CUE4Parse.UE4.Assets.Exports.StaticMesh;

internal static partial class BrowserMeshOutput
{
    [JSImport("render", "mesh-view")]
    private static partial void Render(string geometry);

    public static void Emit(UStaticMesh mesh, string path, CancellationToken token)
    {
        var lods = mesh.RenderData?.LODs ?? throw new InvalidDataException("Mesh has no render data");
        var lodIndex = Array.FindIndex(lods, lod => !lod.SkipLod && lod.PositionVertexBuffer!.Verts.Length > 0);
        if (lodIndex < 0) throw new InvalidDataException("Mesh has no resident geometry LOD");
        var lod = lods[lodIndex];
        var vertices = lod.PositionVertexBuffer!.Verts;
        var indices = lod.IndexBuffer!.Buffer!;
        if (vertices.Length > 250_000 || indices.Length > 1_500_000 || indices.Length < 3 || indices.Length % 3 != 0)
            throw new InvalidDataException("Mesh geometry budget exceeded");
        if (indices.Any(i => i >= vertices.Length)) throw new InvalidDataException("Invalid Mesh indices");
        var positions = vertices.SelectMany(v => new[] { (float)v.X, (float)v.Y, (float)v.Z }).ToArray();
        var uv0 = lod.VertexBuffer!.UV.SelectMany(v => v.UV.Length > 0 ? new[] { v.UV[0].U, v.UV[0].V } : new[] { 0f, 0f }).ToArray();
        if (uv0.Length != vertices.Length * 2 || positions.Any(v => !float.IsFinite(v)) || uv0.Any(v => !float.IsFinite(v)))
            throw new InvalidDataException("Invalid Mesh coordinates");
        var sections = lod.Sections.Select(s => new { materialIndex = s.MaterialIndex, firstIndex = s.FirstIndex, numTriangles = s.NumTriangles }).ToArray();
        if (sections.Any(s => s.materialIndex < 0 || (long)s.firstIndex + (long)s.numTriangles * 3 > indices.Length))
            throw new InvalidDataException("Invalid Mesh sections");
        token.ThrowIfCancellationRequested();
        Render(JsonSerializer.Serialize(new { path, lodIndex, positions, indices, uv0, sections, materialSlotCount = mesh.Materials.Length }));
        Console.WriteLine($"RUNTIME_MESH_BROWSER_OK|{path}|{vertices.Length}|{indices.Length}");
    }
}

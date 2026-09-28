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
        var materialPaths = mesh.Materials
            .Select(material => material?.ResolvedObject?.GetPathName() ?? string.Empty)
            .ToArray();
        if (materialPaths.Length != mesh.Materials.Length || materialPaths.Any(value => value.Length > 1024))
            throw new InvalidDataException("Invalid Mesh material paths");
        token.ThrowIfCancellationRequested();
        // Explicit streaming JSON avoids reflection, which is disabled in trimmed WASM.
        using var output = new MemoryStream();
        using (var writer = new Utf8JsonWriter(output))
        {
            writer.WriteStartObject();
            writer.WriteString("path", path);
            writer.WriteNumber("lodIndex", lodIndex);
            writer.WriteNumber("materialSlotCount", mesh.Materials.Length);
            writer.WriteStartArray("materialPaths");
            foreach (var value in materialPaths) writer.WriteStringValue(value);
            writer.WriteEndArray();
            writer.WriteStartArray("positions");
            foreach (var value in positions) writer.WriteNumberValue(value);
            writer.WriteEndArray();
            writer.WriteStartArray("indices");
            foreach (var value in indices) writer.WriteNumberValue(value);
            writer.WriteEndArray();
            writer.WriteStartArray("uv0");
            foreach (var value in uv0) writer.WriteNumberValue(value);
            writer.WriteEndArray();
            writer.WriteStartArray("sections");
            foreach (var section in sections)
            {
                writer.WriteStartObject();
                writer.WriteNumber("materialIndex", section.materialIndex);
                writer.WriteNumber("firstIndex", section.firstIndex);
                writer.WriteNumber("numTriangles", section.numTriangles);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        if (output.Length > 24 * 1024 * 1024) throw new InvalidDataException("Mesh JSON budget exceeded");
        token.ThrowIfCancellationRequested();
        Render(System.Text.Encoding.UTF8.GetString(output.GetBuffer(), 0, checked((int)output.Length)));
        Console.WriteLine($"RUNTIME_MESH_BROWSER_OK|{path}|{vertices.Length}|{indices.Length}");
    }
}

using System.Runtime.InteropServices.JavaScript;
using System.Text.Json;
using CUE4Parse.UE4.Assets.Exports.SkeletalMesh;
using CUE4Parse.UE4.Assets.Exports.StaticMesh;
using CUE4Parse.UE4.Assets.Exports.Material;
using CUE4Parse.UE4.Objects.UObject;

internal static partial class BrowserMeshOutput
{
    // View Image only needs enough geometry for a 512px preview. Keep the
    // emitted Mesh below the most conservative iPhone recovery budget and
    // fall back through resident LODs instead of failing on a heavy LOD0.
    private const int MaxPreviewVertices = 60_000;
    private const int MaxPreviewIndices = 180_000;
    private sealed record TextureParameterMetadata(
        string Name,
        string Path,
        string PackageId,
        int Index,
        bool IsImport);

    private sealed record VectorParameterMetadata(
        string Name,
        float R,
        float G,
        float B,
        float A);

    private sealed record ScalarParameterMetadata(
        string Name,
        float Value);

    private sealed record MaterialMetadata(
        string ExportType,
        TextureParameterMetadata[] TextureParameters,
        string[] VectorParameters,
        string[] ScalarParameters,
        VectorParameterMetadata[] VectorParameterValues,
        ScalarParameterMetadata[] ScalarParameterValues);

    private static MaterialMetadata EmptyMaterialMetadata(string exportType = "") =>
        new(
            exportType,
            Array.Empty<TextureParameterMetadata>(),
            Array.Empty<string>(),
            Array.Empty<string>(),
            Array.Empty<VectorParameterMetadata>(),
            Array.Empty<ScalarParameterMetadata>());

    [JSImport("render", "mesh-view")]
    private static partial void Render(string geometry);

    private sealed record Section(int materialIndex, int firstIndex, int numTriangles);

    private sealed record Geometry(
        int LodIndex,
        int LodCount,
        float[] Positions,
        uint[] Indices,
        float[] Uv0,
        Section[] Sections);

    public static void Emit(
        UStaticMesh mesh,
        string path,
        CancellationToken token,
        Func<FPackageIndex, string?>? resolveReferencePath = null,
        Func<FPackageIndex, string?>? resolveReferencePackageId = null)
    {
        var lods = mesh.RenderData?.LODs ?? throw new InvalidDataException("Mesh has no render data");

        var residentLods =
            lods
                .Select((lod, index) => new
                {
                    Lod = lod,
                    Index = index,
                    Vertices = lod.PositionVertexBuffer?.Verts?.Length ?? 0,
                    Indices = lod.IndexBuffer?.Buffer?.Length ?? 0
                })
                .Where(candidate =>
                    !candidate.Lod.SkipLod &&
                    candidate.Vertices > 0 &&
                    candidate.Indices >= 3 &&
                    candidate.Indices % 3 == 0)
                .ToArray();

        if (residentLods.Length == 0)
            throw new InvalidDataException("Mesh has no resident geometry LOD");

        // Prefer the highest-quality resident LOD that fits the browser preview
        // budget. Large Fortnite props/building pieces commonly have an LOD0
        // that is far larger than a phone needs for a 512px View Image.
        var selected =
            residentLods
                .FirstOrDefault(candidate =>
                    candidate.Vertices <= MaxPreviewVertices &&
                    candidate.Indices <= MaxPreviewIndices);

        if (selected is null)
        {
            var smallest =
                residentLods
                    .OrderBy(candidate => candidate.Vertices)
                    .ThenBy(candidate => candidate.Indices)
                    .First();

            throw new InvalidDataException(
                $"Mesh has no browser-preview LOD within budget. " +
                $"Smallest resident LOD is {smallest.Index} with " +
                $"{smallest.Vertices} vertices / {smallest.Indices} indices; " +
                $"limit is {MaxPreviewVertices} / {MaxPreviewIndices}.");
        }

        var lodIndex = selected.Index;
        var lod = selected.Lod;
        var vertices = lod.PositionVertexBuffer!.Verts;
        var indices = lod.IndexBuffer!.Buffer!;
        if (indices.Any(i => i >= vertices.Length)) throw new InvalidDataException("Invalid Mesh indices");
        var positions = vertices.SelectMany(v => new[] { (float)v.X, (float)v.Y, (float)v.Z }).ToArray();
        var uv0 = lod.VertexBuffer!.UV.SelectMany(v => v.UV.Length > 0 ? new[] { v.UV[0].U, v.UV[0].V } : new[] { 0f, 0f }).ToArray();
        if (uv0.Length != vertices.Length * 2 || positions.Any(v => !float.IsFinite(v)) || uv0.Any(v => !float.IsFinite(v)))
            throw new InvalidDataException("Invalid Mesh coordinates");
        var sections = lod.Sections.Select(s => new Section(s.MaterialIndex, (int)s.FirstIndex, (int)s.NumTriangles)).ToArray();
        EmitCore(
            new Geometry(lodIndex, lods.Length, positions, indices.Select(i => (uint)i).ToArray(), uv0, sections),
            mesh.Materials,
            path, token, resolveReferencePath, resolveReferencePackageId);
    }

    // Skins and characters are emitted in their bind pose: no bones or animation.
    public static void Emit(
        USkeletalMesh mesh,
        string path,
        CancellationToken token,
        Func<FPackageIndex, string?>? resolveReferencePath = null,
        Func<FPackageIndex, string?>? resolveReferencePackageId = null)
    {
        var lods = mesh.LODModels ?? throw new InvalidDataException("Mesh has no render data");

        var selected = lods
            .Select((lod, index) => (Lod: lod, Index: index))
            .FirstOrDefault(candidate =>
                !candidate.Lod.SkipLod &&
                candidate.Lod.NumVertices > 0 &&
                candidate.Lod.NumVertices <= MaxPreviewVertices &&
                candidate.Lod.Indices!.Buffer.Length <= MaxPreviewIndices);

        if (selected.Lod is null)
            throw new InvalidDataException("Mesh has no browser-preview LOD within budget.");

        var buffer = selected.Lod.VertexBufferGPUSkin;
        FSkelMeshVertexBase[] vertices =
            buffer.VertsHalf.Length > 0 ? buffer.VertsHalf :
            buffer.VertsFloat.Length > 0 ? buffer.VertsFloat :
            throw new InvalidDataException("SkeletalMesh vertex format is not supported.");

        var indices = selected.Lod.Indices!.Buffer.Select(i => (uint)i).ToArray();
        if (indices.Length < 3 || indices.Length % 3 != 0 || indices.Any(i => i >= vertices.Length))
            throw new InvalidDataException("Invalid Mesh indices");

        var positions = vertices.SelectMany(v => new[] { (float)v.Pos.X, (float)v.Pos.Y, (float)v.Pos.Z }).ToArray();
        var uv0 = vertices.SelectMany(v => v.UVs.Length > 0 ? new[] { v.UVs[0].U, v.UVs[0].V } : new[] { 0f, 0f }).ToArray();
        if (positions.Any(v => !float.IsFinite(v)) || uv0.Any(v => !float.IsFinite(v)))
            throw new InvalidDataException("Invalid Mesh coordinates");

        var sections = selected.Lod.Sections
            .Where(s => !s.bDisabled && s.NumTriangles > 0)
            .Select(s => new Section(s.MaterialIndex, s.BaseIndex, s.NumTriangles))
            .ToArray();

        EmitCore(
            new Geometry(selected.Index, lods.Length, positions, indices, uv0, sections),
            mesh.Materials,
            path, token, resolveReferencePath, resolveReferencePackageId);
    }

    private static void EmitCore(
        Geometry geometry,
        FPackageIndex?[] materials,
        string path,
        CancellationToken token,
        Func<FPackageIndex, string?>? resolveReferencePath = null,
        Func<FPackageIndex, string?>? resolveReferencePackageId = null)
    {
        var (lodIndex, _, positions, indices, uv0, sections) = geometry;
        var vertexCount = positions.Length / 3;
        if (sections.Any(s => s.materialIndex < 0 || (long)s.firstIndex + (long)s.numTriangles * 3 > indices.Length))
            throw new InvalidDataException("Invalid Mesh sections");

        var materialPaths = materials
            .Select(material =>
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    return material?.ResolvedObject?.GetPathName() ?? string.Empty;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    token.ThrowIfCancellationRequested();
                    return string.Empty;
                }
            })
            .ToArray();
        if (materialPaths.Length != materials.Length || materialPaths.Any(value => value.Length > 1024))
            throw new InvalidDataException("Invalid Mesh material paths");

        var materialMetadata = materials
            .Select(material =>
            {
                token.ThrowIfCancellationRequested();

                if (material is null)
                    return EmptyMaterialMetadata();

                UMaterialInterface? loadedMaterial;
                try
                {
                    loadedMaterial = material.Load<UMaterialInterface>();
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    token.ThrowIfCancellationRequested();
                    // Keep this slot's ordinal when its material lives in an
                    // unavailable IoStore container; geometry can still render.
                    return EmptyMaterialMetadata();
                }

                if (loadedMaterial is null)
                    return EmptyMaterialMetadata();

                // FModel accepts any UMaterialInterface here and asks CUE4Parse
                // for the effective material. Restricting browser previews to
                // MaterialInstanceConstant made otherwise-valid StaticMeshes fail.
                var effectiveParameters =
                    new CMaterialParams2();

                try
                {
                    loadedMaterial.GetParams(
                        effectiveParameters,
                        EMaterialDepth.AllLayers);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch when (
                    loadedMaterial is
                        UMaterialInstanceConstant)
                {
                    token.ThrowIfCancellationRequested();
                    // Some Fortnite material instances reference a parent in a
                    // third IoStore container. The direct overrides remain
                    // valid and are enough for the browser base-color preview,
                    // so do not discard the whole Mesh when inherited params
                    // are temporarily unavailable.
                }
                catch
                {
                    token.ThrowIfCancellationRequested();
                    return EmptyMaterialMetadata(loadedMaterial.ExportType);
                }

                TextureParameterMetadata DescribeTexture(
                    string name,
                    object reference)
                {
                    var resolvedPath = string.Empty;
                    var packageId = string.Empty;
                    var index = 0;
                    var isImport = false;

                    if (reference is UUnrealMaterial materialReference)
                    {
                        resolvedPath =
                            materialReference.GetPathName()
                            ?? string.Empty;
                    }
                    else if (reference is FPackageIndex packageReference)
                    {
                        index = packageReference.Index;
                        isImport = packageReference.IsImport;
                        resolvedPath =
                            packageReference.ResolvedObject?.GetPathName()
                            ?? string.Empty;

                        if (string.IsNullOrWhiteSpace(resolvedPath) &&
                            resolveReferencePath is not null)
                        {
                            resolvedPath =
                                resolveReferencePath(packageReference)
                                ?? string.Empty;
                        }

                        packageId =
                            resolveReferencePackageId?.Invoke(packageReference)
                            ?? string.Empty;
                    }
                    else if (reference is FSoftObjectPath softReference)
                    {
                        resolvedPath =
                            softReference.AssetPathName.Text
                            ?? string.Empty;
                    }

                    return new TextureParameterMetadata(
                        name,
                        resolvedPath,
                        packageId,
                        index,
                        isImport);
                }

                var effectiveTextureParameters = effectiveParameters.Textures
                    .Select(pair =>
                        DescribeTexture(
                            pair.Key,
                            pair.Value));

                var directTextureParameters =
                    loadedMaterial is UMaterialInstanceConstant directInstance
                        ? directInstance.TextureParameterValues
                            .Where(parameter => parameter.ParameterValue is not null)
                            .Select(parameter =>
                                DescribeTexture(
                                    parameter.Name,
                                    parameter.ParameterValue!))
                        : Enumerable.Empty<TextureParameterMetadata>();

                // CUE4Parse master resolves inherited material textures through
                // GetParams(AllLayers), while the pinned Fortnite release still
                // exposes some valid instance overrides only through
                // TextureParameterValues. Preserve both sources and dedupe.
                var textureParameters = effectiveTextureParameters
                    .Concat(directTextureParameters)
                    .Where(parameter =>
                        !string.IsNullOrWhiteSpace(parameter.Path) ||
                        !string.IsNullOrWhiteSpace(parameter.PackageId))
                    .GroupBy(
                        parameter =>
                            (
                                parameter.Name.ToLowerInvariant(),
                                parameter.Path.ToLowerInvariant(),
                                parameter.PackageId.ToLowerInvariant()
                            ))
                    .Select(group => group.First())
                    .OrderBy(parameter => parameter.Name, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(parameter => parameter.Path, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(parameter => parameter.Index)
                    .ToArray();

                var directVectorParameterValues =
                    loadedMaterial is UMaterialInstanceConstant vectorInstance
                        ? vectorInstance.VectorParameterValues
                            .Where(parameter => parameter.ParameterValue is not null)
                            .Select(parameter =>
                                new VectorParameterMetadata(
                                    parameter.Name,
                                    parameter.ParameterValue!.Value.R,
                                    parameter.ParameterValue!.Value.G,
                                    parameter.ParameterValue!.Value.B,
                                    parameter.ParameterValue!.Value.A))
                        : Enumerable.Empty<VectorParameterMetadata>();

                var effectiveVectorParameterValues =
                    effectiveParameters.Colors
                        .Select(pair =>
                            new VectorParameterMetadata(
                                pair.Key,
                                pair.Value.R,
                                pair.Value.G,
                                pair.Value.B,
                                pair.Value.A));

                // Direct instance values win when inherited and direct names
                // overlap. This also preserves useful values when a parent
                // material is temporarily unavailable across IoStore containers.
                var vectorParameterValues =
                    directVectorParameterValues
                        .Concat(effectiveVectorParameterValues)
                        .GroupBy(
                            parameter => parameter.Name,
                            StringComparer.OrdinalIgnoreCase)
                        .Select(group => group.First())
                        .OrderBy(
                            parameter => parameter.Name,
                            StringComparer.OrdinalIgnoreCase)
                        .ToArray();

                var directScalarParameterValues =
                    loadedMaterial is UMaterialInstanceConstant scalarInstance
                        ? scalarInstance.ScalarParameterValues
                            .Select(parameter =>
                                new ScalarParameterMetadata(
                                    parameter.Name,
                                    parameter.ParameterValue))
                        : Enumerable.Empty<ScalarParameterMetadata>();

                var effectiveScalarParameterValues =
                    effectiveParameters.Scalars
                        .Select(pair =>
                            new ScalarParameterMetadata(
                                pair.Key,
                                pair.Value));

                var scalarParameterValues =
                    directScalarParameterValues
                        .Concat(effectiveScalarParameterValues)
                        .GroupBy(
                            parameter => parameter.Name,
                            StringComparer.OrdinalIgnoreCase)
                        .Select(group => group.First())
                        .OrderBy(
                            parameter => parameter.Name,
                            StringComparer.OrdinalIgnoreCase)
                        .ToArray();

                var vectorParameters =
                    vectorParameterValues
                        .Select(parameter => parameter.Name)
                        .ToArray();

                var scalarParameters =
                    scalarParameterValues
                        .Select(parameter => parameter.Name)
                        .ToArray();

                if (textureParameters.Length > 128 ||
                    vectorParameters.Length > 128 ||
                    scalarParameters.Length > 256 ||
                    textureParameters.Any(parameter =>
                        parameter.Name.Length > 256 ||
                        parameter.Path.Length > 1024 ||
                        parameter.PackageId.Length > 16) ||
                    vectorParameterValues.Any(parameter =>
                        parameter.Name.Length > 256 ||
                        !float.IsFinite(parameter.R) ||
                        !float.IsFinite(parameter.G) ||
                        !float.IsFinite(parameter.B) ||
                        !float.IsFinite(parameter.A)) ||
                    scalarParameterValues.Any(parameter =>
                        parameter.Name.Length > 256 ||
                        !float.IsFinite(parameter.Value)))
                {
                    throw new InvalidDataException("Mesh material parameter metadata exceeds browser budget.");
                }

                return new MaterialMetadata(
                    loadedMaterial.ExportType,
                    textureParameters,
                    vectorParameters,
                    scalarParameters,
                    vectorParameterValues,
                    scalarParameterValues);
            })
            .ToArray();

        if (materialMetadata.Length != materials.Length)
            throw new InvalidDataException("Mesh material metadata count does not match material slots.");

        token.ThrowIfCancellationRequested();
        // Explicit streaming JSON avoids reflection, which is disabled in trimmed WASM.
        using var output = new MemoryStream();
        using (var writer = new Utf8JsonWriter(output))
        {
            writer.WriteStartObject();
            writer.WriteString("path", path);
            writer.WriteNumber("lodIndex", lodIndex);
            writer.WriteNumber("lodCount", geometry.LodCount);
            writer.WriteBoolean("lodFallback", lodIndex > 0);
            writer.WriteNumber("materialSlotCount", materials.Length);
            writer.WriteStartArray("materialPaths");
            foreach (var value in materialPaths) writer.WriteStringValue(value);
            writer.WriteEndArray();

            writer.WriteStartArray("materialMetadata");
            foreach (var material in materialMetadata)
            {
                writer.WriteStartObject();
                writer.WriteString("exportType", material.ExportType);

                writer.WriteStartArray("textureParameters");
                foreach (var parameter in material.TextureParameters)
                {
                    writer.WriteStartObject();
                    writer.WriteString("name", parameter.Name);
                    writer.WriteString("path", parameter.Path);
                    writer.WriteString("packageId", parameter.PackageId);
                    writer.WriteNumber("index", parameter.Index);
                    writer.WriteBoolean("isImport", parameter.IsImport);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();

                writer.WriteStartArray("vectorParameters");
                foreach (var name in material.VectorParameters) writer.WriteStringValue(name);
                writer.WriteEndArray();

                writer.WriteStartArray("scalarParameters");
                foreach (var name in material.ScalarParameters) writer.WriteStringValue(name);
                writer.WriteEndArray();

                writer.WriteStartArray("vectorParameterValues");
                foreach (var parameter in material.VectorParameterValues)
                {
                    writer.WriteStartObject();
                    writer.WriteString("name", parameter.Name);
                    writer.WriteNumber("r", parameter.R);
                    writer.WriteNumber("g", parameter.G);
                    writer.WriteNumber("b", parameter.B);
                    writer.WriteNumber("a", parameter.A);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();

                writer.WriteStartArray("scalarParameterValues");
                foreach (var parameter in material.ScalarParameterValues)
                {
                    writer.WriteStartObject();
                    writer.WriteString("name", parameter.Name);
                    writer.WriteNumber("value", parameter.Value);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();

                writer.WriteEndObject();
            }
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
        Console.WriteLine($"RUNTIME_MESH_BROWSER_OK|{path}|lod={lodIndex}|{vertexCount}|{indices.Length}");
    }
}

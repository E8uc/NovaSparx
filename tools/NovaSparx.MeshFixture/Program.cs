// Offline reference capture, never a hosted endpoint. No external rendered images.
using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using CUE4Parse.FileProvider;
using CUE4Parse.UE4.Assets.Exports.StaticMesh;
using CUE4Parse.UE4.Assets.Exports.Material;
using CUE4Parse.UE4.IO;
using CUE4Parse.UE4.IO.Objects;
using CUE4Parse.UE4.Objects.UObject;
using CUE4Parse.UE4.Readers;
using CUE4Parse.UE4.Versions;
using CUE4Parse_Conversion.Textures;
using Microsoft.Extensions.Logging.Abstractions;
using NovaSparx.Backend;

using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(45) };
var sources = new PublicFortniteSources(client, NullLogger<PublicFortniteSources>.Instance);

var scanStudioTocs =
    args.Length > 0 &&
    args[0].Equals(
        "--scan-large-tocs-studio",
        StringComparison.OrdinalIgnoreCase);

var live =
    await sources.GetLiveManifestAsync(
        timeout.Token);

var manifest =
    live.Manifest;

var build =
    live.Version;

if (scanStudioTocs)
{
    var studio =
        await sources.GetStudioManifestAsync(
            timeout.Token)
        ?? throw new InvalidDataException(
            "Fortnite_Studio manifest is unavailable.");

    manifest =
        studio.Manifest;

    build =
        studio.Version;
}
var keys = await sources.GetAesKeysAsync(timeout.Token);
// Verified on Release-42.20-CL-58011042: cooked desktop retains minMobileLODIdx.
// Without this field the LOD count is read as zero and Nanite starts 4100 bytes early.
var versions = new VersionContainer(EGame.GAME_UE6_0,
    optionOverrides: new Dictionary<string, bool> { ["StaticMesh.KeepMobileMinLODSettingOnDesktop"] = true });

if (
    args.Length > 0 &&
    (
        args[0].Equals(
            "--scan-large-tocs",
            StringComparison.OrdinalIgnoreCase) ||
        scanStudioTocs
    )
)
{
    const long sparseThreshold = 32L * 1024 * 1024;
    const long structuralLimit = 64L * 1024 * 1024;
    var rows = new List<object>();
    long maxRequired = 0;
    string maxName = string.Empty;

    foreach (var file in manifest.Files
        .Where(file =>
            file.FileName.EndsWith(".utoc", StringComparison.OrdinalIgnoreCase))
        .OrderByDescending(file => file.GetStream().Length))
    {
        await using var stream = file.GetStream();
        if (stream.Length <= sparseThreshold)
            continue;

        var headerBytes = new byte[FIoStoreTocHeader.SIZE];
        await stream.ReadExactlyAsync(headerBytes, timeout.Token);

        using var headerArchive = new FByteArchive(
            file.FileName,
            headerBytes,
            versions);

        var header = new FIoStoreTocHeader(headerArchive);

        long browserRequired = FIoStoreTocHeader.SIZE;
        long fullRequired;
        long signatureBytes = 0;

        checked
        {
            browserRequired += (long)header.TocEntryCount * 12;
            browserRequired += (long)header.TocEntryCount * 10;

            if (header.Version >= EIoStoreTocVersion.PerfectHashWithOverflow)
            {
                browserRequired += (long)header.TocChunkPerfectHashSeedsCount * sizeof(int);
                browserRequired += (long)header.TocChunksWithoutPerfectHashCount * sizeof(int);
            }
            else if (header.Version >= EIoStoreTocVersion.PerfectHash)
            {
                browserRequired += (long)header.TocChunkPerfectHashSeedsCount * sizeof(int);
            }

            browserRequired += (long)header.TocCompressedBlockEntryCount * FIoStoreTocCompressedBlockEntry.SIZE;
            browserRequired += (long)header.EncryptionIVCount * FIoStoreEncryptionIV.Size;
            browserRequired += (long)header.CompressionMethodNameCount * header.CompressionMethodNameLength;

            fullRequired = browserRequired;

            if (header.ContainerFlags.HasFlag(EIoContainerFlags.Signed))
            {
                stream.Position = browserRequired;
                var hashSizeBytes = new byte[sizeof(int)];
                await stream.ReadExactlyAsync(hashSizeBytes, timeout.Token);
                var hashSize = BinaryPrimitives.ReadInt32LittleEndian(hashSizeBytes);

                if (hashSize <= 0 || hashSize > 1024 * 1024)
                    throw new InvalidDataException($"{file.FileName} has invalid signed TOC hash size {hashSize}");

                signatureBytes =
                    sizeof(int) +
                    (long)hashSize * 2 +
                    (long)CUE4Parse.UE4.Objects.Core.Misc.FSHAHash.SIZE *
                        header.TocCompressedBlockEntryCount;

                fullRequired += signatureBytes;
            }
        }

        if (browserRequired > maxRequired)
        {
            maxRequired = browserRequired;
            maxName = file.FileName;
        }

        rows.Add(new
        {
            file = file.FileName,
            length = stream.Length,
            browserRequired,
            fullRequired,
            signatureBytes,
            entries = header.TocEntryCount,
            blocks = header.TocCompressedBlockEntryCount,
            flags = header.ContainerFlags.ToString(),
            version = header.Version.ToString()
        });

        Console.WriteLine(
            $"LARGE_TOC_PREFIX|{file.FileName}|file={stream.Length}|browserRequired={browserRequired}|fullRequired={fullRequired}|signatureBytes={signatureBytes}|entries={header.TocEntryCount}|blocks={header.TocCompressedBlockEntryCount}|flags={header.ContainerFlags}|version={header.Version}");
    }

    Console.WriteLine(
        $"{(scanStudioTocs ? "STUDIO_" : string.Empty)}LARGE_TOC_SCAN_OK|count={rows.Count}|maxBrowserRequired={maxRequired}|maxFile={maxName}|limit={structuralLimit}|build={build}");

    if (maxRequired > structuralLimit)
        throw new InvalidDataException(
            $"Largest compact browser TOC prefix exceeds browser limit: {maxRequired} > {structuralLimit} ({maxName})");

    return;
}

var requested =
    (
        Environment.GetEnvironmentVariable(
            "NOVASPARX_MESH_PATH")
        ??
        "fortnitegame/plugins/gamefeatures/juno/figurecosmetics/content/props/emote/callwaiting/mesh/sm_callwaiting.uasset"
    )
    .Replace('\\', '/')
    .Trim()
    .ToLowerInvariant();

static byte LocationShard(
    string value)
{
    uint hash = 2166136261;

    foreach (var item in System.Text.Encoding.UTF8.GetBytes(value.ToLowerInvariant()))
    {
        hash ^= item;
        hash = unchecked(hash * 16777619);
    }

    return (byte)(hash & 0xff);
}

static string? LookupContainerToc(
    string root,
    string assetPath)
{
    var shardPath =
        Path.Combine(
            root,
            $"{LocationShard(assetPath):x2}.json.gz");

    if (!File.Exists(shardPath))
        return null;

    using var file =
        File.OpenRead(shardPath);

    using var gzip =
        new GZipStream(
            file,
            CompressionMode.Decompress);

    using var doc =
        JsonDocument.Parse(gzip);

    if (!doc.RootElement.TryGetProperty("items", out var items) ||
        !items.TryGetProperty(assetPath, out var value) ||
        value.ValueKind != JsonValueKind.String)
    {
        return null;
    }

    var toc =
        value.GetString()
            ?.Replace('\\', '/')
            .Trim();

    return string.IsNullOrWhiteSpace(toc)
        ? null
        : toc;
}

var targetTocPath =
    LookupContainerToc(
        Path.Combine("web", "location-index"),
        requested)
    ??
    LookupContainerToc(
        Path.Combine("web", "studio-location-index"),
        requested)
    ??
    throw new InvalidDataException(
        $"Reported Mesh is absent from both browser location indices: {requested}");

using var provider = new StreamedFileProvider("Fortnite", versions, StringComparer.OrdinalIgnoreCase);
var files = manifest.Files.ToDictionary(f => f.FileName.Replace('\\', '/'), StringComparer.OrdinalIgnoreCase);
var tocs = new Dictionary<string, byte[]>();
var budget = new ReadBudget();
foreach (var name in new[] { "global.utoc", targetTocPath })
{
    var normalizedName =
        name.Replace('\\', '/');

    var file =
        manifest.Files.SingleOrDefault(
            f =>
                f.FileName
                    .Replace('\\', '/')
                    .Equals(
                        normalizedName,
                        StringComparison.OrdinalIgnoreCase))
        ??
        manifest.Files.Single(
            f =>
                f.FileName
                    .Replace('\\', '/')
                    .EndsWith(
                        "/" + Path.GetFileName(normalizedName),
                        StringComparison.OrdinalIgnoreCase));

    await using var stream =
        file.GetStream();

    var maxTocBytes =
        normalizedName.EndsWith(
            "global.utoc",
            StringComparison.OrdinalIgnoreCase)
            ? 2L * 1024 * 1024
            : 128L * 1024 * 1024;

    if (stream.Length > maxTocBytes)
        throw new InvalidDataException(
            $"TOC fixture exceeds bounded desktop reference budget: {file.FileName} ({stream.Length} > {maxTocBytes}).");

    var bytes =
        new byte[
            checked(
                (int)stream.Length)];

    await stream.ReadExactlyAsync(
        bytes,
        timeout.Token);

    tocs[Path.GetFileName(normalizedName)] =
        bytes;

    provider.RegisterVfs(
        new FByteArchive(
            file.FileName,
            bytes,
            versions),
        null,
        path =>
            new FStreamArchive(
                path,
                new BoundedReads(
                    files[path.Replace('\\', '/')].GetStream(),
                    budget,
                    timeout.Token),
                versions));
}
await provider.MountAsync();
await provider.SubmitKeysAsync(keys);
if (provider.GlobalData is null) throw new InvalidDataException("Global script data failed to mount");
var mappings = await sources.GetMappingsAsync(timeout.Token) ?? throw new InvalidDataException("No mappings");
provider.MappingsContainer = mappings;
var mappingBytes = await File.ReadAllBytesAsync(Path.Combine(sources.MappingsCache, mappings.FileName), timeout.Token);
if (mappingBytes.Length > 24 * 1024 * 1024) throw new InvalidDataException("Mappings exceed fixture budget");
var global = (IoStoreReader)provider.GetArchive("global.utoc");
var scripts = global.Read(new FIoChunkId(0, 0, EIoChunkType5.ScriptObjects));


var entry = provider.Files.Values.OfType<FIoStoreEntry>().Single(f =>
    f.IsPackageData && f.Path.Equals(requested, StringComparison.OrdinalIgnoreCase));
var targetReader = (IoStoreReader)entry.IoStoreReader;
var containerHeader = targetReader.ContainerHeader
    ?? throw new InvalidDataException("Target IoStore container header is unavailable.");

bool TryResolveImportedPackageId(
    FPackageIndex reference,
    out FPackageId importedPackageId)
{
    importedPackageId = default;

    if (!reference.IsImport || reference.Owner is not CUE4Parse.UE4.Assets.IoPackage ownerPackage)
        return false;

    var importMapIndex = -reference.Index - 1;
    if (importMapIndex < 0 || importMapIndex >= ownerPackage.ImportMap.Length)
        return false;

    var objectIndex = ownerPackage.ImportMap[importMapIndex];
    if (!objectIndex.IsPackageImport)
        return false;

    var ownerPackageId = FPackageId.FromName(ownerPackage.Name);

    CUE4Parse.UE4.IO.Objects.FFilePackageStoreEntry? ownerStoreEntry = null;

    var ownerStoreIndex = Array.IndexOf(containerHeader.PackageIds, ownerPackageId);
    if (ownerStoreIndex >= 0 && ownerStoreIndex < containerHeader.StoreEntries.Length)
    {
        ownerStoreEntry = containerHeader.StoreEntries[ownerStoreIndex];
    }
    else
    {
        var optionalStoreIndex = Array.IndexOf(containerHeader.OptionalSegmentPackageIds, ownerPackageId);
        if (optionalStoreIndex >= 0 && optionalStoreIndex < containerHeader.OptionalSegmentStoreEntries.Length)
            ownerStoreEntry = containerHeader.OptionalSegmentStoreEntries[optionalStoreIndex];
    }

    if (ownerStoreEntry is null)
        return false;

    var packageImport = objectIndex.AsPackageImportRef;
    var ownerImports = ownerStoreEntry.ImportedPackages;
    if (packageImport.ImportedPackageIndex >= ownerImports.Length)
        return false;

    importedPackageId = ownerImports[packageImport.ImportedPackageIndex];
    return true;
}

string? ResolveReferencePackageId(FPackageIndex reference) =>
    TryResolveImportedPackageId(reference, out var packageId)
        ? packageId.id.ToString("x16")
        : null;

static string? LookupPackageLocation(
    string packageId)
{
    if (
        packageId.Length != 16 ||
        !byte.TryParse(
            packageId[^2..],
            System.Globalization.NumberStyles.HexNumber,
            System.Globalization.CultureInfo.InvariantCulture,
            out var shard)
    ) {
        return null;
    }

    var shardPath =
        Path.Combine(
            "web",
            "package-id-index",
            $"{shard:x2}.json.gz");

    if (!File.Exists(shardPath))
        return null;

    using var file =
        File.OpenRead(shardPath);

    using var gzip =
        new GZipStream(
            file,
            CompressionMode.Decompress);

    using var doc =
        JsonDocument.Parse(gzip);

    return
        doc.RootElement.TryGetProperty(
            "items",
            out var items) &&
        items.TryGetProperty(
            packageId,
            out var value) &&
        value.ValueKind ==
            JsonValueKind.String
            ? value.GetString()
            : null;
}

string? ResolveReferencePath(FPackageIndex reference)
{
    var direct = reference.ResolvedObject?.GetPathName() ?? string.Empty;
    if (!string.IsNullOrWhiteSpace(direct))
        return direct;

    if (!TryResolveImportedPackageId(reference, out var importedPackageId))
        return null;

    if (!targetReader.PackageIdIndex.TryGetValue(importedPackageId, out var importedFile) ||
        importedFile is not FIoStoreEntry importedEntry)
        return null;

    if (!ReferenceEquals(importedEntry.IoStoreReader, targetReader))
        return null;

    var resolved = importedEntry.Path.Replace('\\', '/');
    return string.IsNullOrWhiteSpace(resolved) ? null : resolved;
}

CUE4Parse.Globals.FatalObjectSerializationErrors = true;
var rootObject = provider.LoadPackage(entry).GetExport(Path.GetFileNameWithoutExtension(entry.Path));
if (rootObject is not UStaticMesh mesh) throw new InvalidDataException($"Expected StaticMesh, received {rootObject.ExportType}");
var lods = mesh.RenderData?.LODs ?? throw new InvalidDataException("StaticMesh has no render data");
var lodIndex = Array.FindIndex(lods, lod => !lod.SkipLod && lod.PositionVertexBuffer!.Verts.Length > 0);
if (lodIndex < 0) throw new InvalidDataException("StaticMesh has no resident geometry LOD");
var lod = lods[lodIndex];
var vertices = lod.PositionVertexBuffer!.Verts;
var indices = lod.IndexBuffer!.Buffer!;
if (vertices.Length > 250_000 || indices.Length > 1_500_000 || indices.Length < 3)
    throw new InvalidDataException("Mesh exceeds bounded preview budget");
if (indices.Any(i => i >= vertices.Length)) throw new InvalidDataException("Invalid vertex index");
var positions = vertices.SelectMany(v => new[] { (float)v.X, (float)v.Y, (float)v.Z }).ToArray();
var uv0 = lod.VertexBuffer!.UV.SelectMany(v => v.UV.Length > 0 ? new[] { v.UV[0].U, v.UV[0].V } : new[] { 0f, 0f }).ToArray();
if (positions.Any(v => !float.IsFinite(v)) || uv0.Any(v => !float.IsFinite(v)))
    throw new InvalidDataException("Mesh contains non-finite geometry or UVs");
if (uv0.Length != vertices.Length * 2 || indices.Length % 3 != 0 ||
    lod.Sections.Any(s => (long)s.FirstIndex + (long)s.NumTriangles * 3 > indices.Length))
    throw new InvalidDataException("Mesh UV or section bounds are invalid");
var sections = lod.Sections.Select(s => new { s.MaterialIndex, s.FirstIndex, s.NumTriangles }).ToArray();
var materialPaths = mesh.Materials
    .Select(material => material?.ResolvedObject?.GetPathName() ?? string.Empty)
    .ToArray();
if (materialPaths.Length != mesh.Materials.Length || materialPaths.Any(value => value.Length > 1024))
    throw new InvalidDataException("StaticMesh material paths are invalid");

var materialMetadata = mesh.Materials
    .Select((material, slotIndex) =>
    {
        var materialPackageId =
            material is not null &&
            TryResolveImportedPackageId(
                material,
                out var importedMaterialPackageId)
                ? importedMaterialPackageId
                    .id
                    .ToString("x16")
                : string.Empty;

        var materialLocation =
            string.IsNullOrWhiteSpace(
                materialPackageId)
                ? null
                : LookupPackageLocation(
                    materialPackageId);

        Console.WriteLine(
            $"REPORTED_MATERIAL_SLOT|path={requested}|slot={slotIndex}|packageId={materialPackageId}|location={materialLocation ?? ""}");

        if (material?.TryLoad<UMaterialInterface>(out var loadedMaterial) != true)
            throw new InvalidDataException($"StaticMesh material slot {slotIndex} could not be loaded.");

        if (loadedMaterial is not UMaterialInstanceConstant instance)
            throw new InvalidDataException(
                $"StaticMesh material slot {slotIndex} resolved to {loadedMaterial.ExportType}; expected MaterialInstanceConstant.");

        var effectiveParameters = new CMaterialParams2();
        instance.GetParams(
            effectiveParameters,
            EMaterialDepth.AllLayers);

        TextureParameterReference DescribeTexture(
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
                resolvedPath =
                    ResolveReferencePath(packageReference)
                    ?? string.Empty;
                packageId =
                    ResolveReferencePackageId(packageReference)
                    ?? string.Empty;
                index = packageReference.Index;
                isImport = packageReference.IsImport;
            }
            else if (reference is FSoftObjectPath softReference)
            {
                resolvedPath =
                    softReference.AssetPathName.Text
                    ?? string.Empty;
            }

            return new TextureParameterReference(
                name,
                resolvedPath,
                packageId,
                index,
                isImport
            );
        }

        var effectiveTextureParameters = effectiveParameters.Textures
            .Select(pair =>
                DescribeTexture(
                    pair.Key,
                    pair.Value));

        var directTextureParameters = instance.TextureParameterValues
            .Where(parameter => parameter.ParameterValue is not null)
            .Select(parameter =>
                DescribeTexture(
                    parameter.Name,
                    parameter.ParameterValue!));

        var textureParameters = effectiveTextureParameters
            .Concat(directTextureParameters)
            .Where(parameter =>
                !string.IsNullOrWhiteSpace(parameter.path) ||
                !string.IsNullOrWhiteSpace(parameter.packageId))
            .GroupBy(parameter =>
                (
                    parameter.name.ToLowerInvariant(),
                    parameter.path.ToLowerInvariant(),
                    parameter.packageId.ToLowerInvariant()
                ))
            .Select(group => group.First())
            .OrderBy(parameter => parameter.name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(parameter => parameter.path, StringComparer.OrdinalIgnoreCase)
            .ThenBy(parameter => parameter.index)
            .ToArray();

        return new
        {
            exportType = loadedMaterial.ExportType,
            textureParameters,
            vectorParameters = effectiveParameters.Colors.Keys
                .Concat(instance.VectorParameterValues.Select(parameter => parameter.Name))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                .ToArray(),
            scalarParameters = effectiveParameters.Scalars.Keys
                .Concat(instance.ScalarParameterValues.Select(parameter => parameter.Name))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                .ToArray(),
            vectorParameterValues = instance.VectorParameterValues
                .Where(parameter => parameter.ParameterValue is not null)
                .Select(parameter => new
                {
                    name = parameter.Name,
                    r = parameter.ParameterValue!.Value.R,
                    g = parameter.ParameterValue!.Value.G,
                    b = parameter.ParameterValue!.Value.B,
                    a = parameter.ParameterValue!.Value.A
                })
                .Concat(effectiveParameters.Colors.Select(pair => new
                {
                    name = pair.Key,
                    r = pair.Value.R,
                    g = pair.Value.G,
                    b = pair.Value.B,
                    a = pair.Value.A
                }))
                .GroupBy(parameter => parameter.name, StringComparer.OrdinalIgnoreCase)
                .Select(group => group.First())
                .OrderBy(parameter => parameter.name, StringComparer.OrdinalIgnoreCase)
                .ToArray(),
            scalarParameterValues = instance.ScalarParameterValues
                .Select(parameter => new
                {
                    name = parameter.Name,
                    value = parameter.ParameterValue
                })
                .Concat(effectiveParameters.Scalars.Select(pair => new
                {
                    name = pair.Key,
                    value = pair.Value
                }))
                .GroupBy(parameter => parameter.name, StringComparer.OrdinalIgnoreCase)
                .Select(group => group.First())
                .OrderBy(parameter => parameter.name, StringComparer.OrdinalIgnoreCase)
                .ToArray()
        };
    })
    .ToArray();

string HashFloat(float[] values) { var bytes = new byte[values.Length * 4]; Buffer.BlockCopy(values, 0, bytes, 0, bytes.Length); return Hash(bytes); }
var indexBytes = new byte[indices.Length * 4]; Buffer.BlockCopy(indices, 0, indexBytes, 0, indexBytes.Length);
var output = new { build, path = entry.Path, containerToc = entry.IoStoreReader.Path,
    rootType = rootObject.ExportType, lodIndex, vertexCount = vertices.Length, indexCount = indices.Length,
    positionsSha256 = HashFloat(positions), indicesSha256 = Hash(indexBytes), uv0Sha256 = HashFloat(uv0), sections,
    materialSlots = mesh.Materials.Length, materialPaths, materialMetadata, logicalCasBytesRead = budget.Bytes,
    browserMeshParsingProven = false };
await File.WriteAllTextAsync(args[0], JsonSerializer.Serialize(output), timeout.Token);
Console.WriteLine("REAL_MESH_REFERENCE " + JsonSerializer.Serialize(output));
static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
sealed class ReadBudget { public long Bytes; }
sealed class BoundedReads(Stream inner, ReadBudget budget, CancellationToken token) : Stream
{
    public override int Read(byte[] buffer, int offset, int count)
    {
        token.ThrowIfCancellationRequested();
        if (count > 4 * 1024 * 1024 || Interlocked.Add(ref budget.Bytes, count) > 64 * 1024 * 1024)
            throw new InvalidDataException("Reference capture exceeds bounded read budget");
        return inner.Read(buffer, offset, count);
    }
    public override bool CanRead => true;
    public override bool CanSeek => inner.CanSeek;
    public override bool CanWrite => false;
    public override long Length => inner.Length;
    public override long Position { get => inner.Position; set => inner.Position = value; }
    public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); base.Dispose(disposing); }
}


sealed record TextureParameterReference(
    string name,
    string path,
    string packageId,
    int index,
    bool isImport);

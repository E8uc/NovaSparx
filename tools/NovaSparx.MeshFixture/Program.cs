// Offline reference capture, never a hosted endpoint. No external rendered images.
using System.Security.Cryptography;
using System.Text.Json;
using CUE4Parse.FileProvider;
using CUE4Parse.UE4.Assets.Exports.StaticMesh;
using CUE4Parse.UE4.Assets.Exports.Material;
using CUE4Parse.UE4.IO;
using CUE4Parse.UE4.IO.Objects;
using CUE4Parse.UE4.Objects.UObject;
using CUE4Parse.UE4.Objects.Core.Misc;
using CUE4Parse.UE4.Readers;
using CUE4Parse.UE4.Versions;
using CUE4Parse_Conversion.Textures;
using Microsoft.Extensions.Logging.Abstractions;
using NovaSparx.Backend;

using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(45) };
var sources = new PublicFortniteSources(client, NullLogger<PublicFortniteSources>.Instance);
var (manifest, build) = await sources.GetLiveManifestAsync(timeout.Token);
var keys = await sources.GetAesKeysAsync(timeout.Token);
// Verified on Release-42.20-CL-58011042: cooked desktop retains minMobileLODIdx.
// Without this field the LOD count is read as zero and Nanite starts 4100 bytes early.
var versions = new VersionContainer(EGame.GAME_UE6_0,
    optionOverrides: new Dictionary<string, bool> { ["StaticMesh.KeepMobileMinLODSettingOnDesktop"] = true });
using var provider = new StreamedFileProvider("Fortnite", versions, StringComparer.OrdinalIgnoreCase);
var files = manifest.Files.ToDictionary(f => f.FileName.Replace('\\', '/'), StringComparer.OrdinalIgnoreCase);
var tocs = new Dictionary<string, byte[]>();
var budget = new ReadBudget();

async Task ProbeTocLayoutAsync(string tocName)
{
    var file = manifest.Files.Single(
        f => f.FileName.EndsWith("/" + tocName, StringComparison.OrdinalIgnoreCase));

    await using var stream = file.GetStream();

    var headerBytes = new byte[FIoStoreTocHeader.SIZE];
    var headerRead = await stream.ReadAtAsync(
        0,
        headerBytes,
        0,
        headerBytes.Length,
        timeout.Token);

    if (headerRead != headerBytes.Length)
        throw new EndOfStreamException(
            $"TOC layout probe read {headerRead} of {headerBytes.Length} header bytes.");

    using var headerAr = new FByteArchive(
        tocName + ":header",
        headerBytes,
        versions);

    var header = new FIoStoreTocHeader(headerAr);

    if (header.TocHeaderSize != FIoStoreTocHeader.SIZE)
        throw new InvalidDataException(
            $"Unexpected TOC header size {header.TocHeaderSize}; expected {FIoStoreTocHeader.SIZE}.");

    if (header.TocCompressedBlockEntrySize != FIoStoreTocCompressedBlockEntry.SIZE)
        throw new InvalidDataException(
            $"Unexpected compressed-block entry size {header.TocCompressedBlockEntrySize}; expected {FIoStoreTocCompressedBlockEntry.SIZE}.");

    checked
    {
        long offset = FIoStoreTocHeader.SIZE;
        offset += (long) header.TocEntryCount * 12L; // FIoChunkId
        offset += (long) header.TocEntryCount * 10L; // FIoOffsetAndLength

        if (header.Version >= EIoStoreTocVersion.PerfectHash)
            offset += (long) header.TocChunkPerfectHashSeedsCount * sizeof(int);

        if (header.Version >= EIoStoreTocVersion.PerfectHashWithOverflow)
            offset += (long) header.TocChunksWithoutPerfectHashCount * sizeof(int);

        offset +=
            (long) header.TocCompressedBlockEntryCount *
            header.TocCompressedBlockEntrySize;

        offset +=
            (long) header.EncryptionIVCount *
            FIoStoreEncryptionIV.Size;

        offset +=
            (long) header.CompressionMethodNameCount *
            header.CompressionMethodNameLength;

        var signedBytes = 0L;

        if (header.ContainerFlags.HasFlag(EIoContainerFlags.Signed))
        {
            var hashSizeBytes = new byte[sizeof(int)];

            var hashSizeRead = await stream.ReadAtAsync(
                offset,
                hashSizeBytes,
                0,
                hashSizeBytes.Length,
                timeout.Token);

            if (hashSizeRead != hashSizeBytes.Length)
                throw new EndOfStreamException(
                    $"TOC layout probe could not read signed hash size at {offset}.");

            var hashSize = BitConverter.ToInt32(hashSizeBytes, 0);

            if (hashSize < 0 || hashSize > 1024)
                throw new InvalidDataException(
                    $"Invalid TOC signature hash size {hashSize}.");

            signedBytes =
                sizeof(int) +
                (long) hashSize * 2L +
                (long) FSHAHash.SIZE *
                header.TocCompressedBlockEntryCount;

            offset += signedBytes;
        }

        var beforeDirectoryIndex = offset;

        if (
            header.Version >= EIoStoreTocVersion.DirectoryIndex &&
            header.ContainerFlags.HasFlag(EIoContainerFlags.Indexed) &&
            header.DirectoryIndexSize > 0)
        {
            offset += header.DirectoryIndexSize;
        }

        var mountPrefixBytes = offset;

        Console.WriteLine(
            "REAL_TOC_LAYOUT " +
            JsonSerializer.Serialize(
                new
                {
                    toc = file.FileName,
                    fullBytes = stream.Length,
                    tocHeaderSize = header.TocHeaderSize,
                    tocEntryCount = header.TocEntryCount,
                    compressionBlockCount = header.TocCompressedBlockEntryCount,
                    encryptionIvCount = header.EncryptionIVCount,
                    signedBytes,
                    directoryIndexBytes = header.DirectoryIndexSize,
                    beforeDirectoryIndexBytes = beforeDirectoryIndex,
                    mountPrefixBytes,
                    bytesAvoided = stream.Length - mountPrefixBytes,
                    mountPrefixPercent = stream.Length > 0
                        ? Math.Round(
                            (double) mountPrefixBytes /
                            stream.Length *
                            100.0,
                            2)
                        : 0
                }));
    }
}

await ProbeTocLayoutAsync("pakchunk11-WindowsClient.utoc");
foreach (var name in new[] { "global.utoc", "pakchunk1009-WindowsClient.utoc" })
{
    var file = manifest.Files.Single(f => f.FileName.EndsWith("/" + name, StringComparison.OrdinalIgnoreCase));
    await using var stream = file.GetStream();
    if (stream.Length > 2 * 1024 * 1024) throw new InvalidDataException("TOC fixture exceeds 2 MiB");
    var bytes = new byte[checked((int)stream.Length)];
    await stream.ReadExactlyAsync(bytes, timeout.Token);
    tocs[name] = bytes;
    provider.RegisterVfs(new FByteArchive(file.FileName, bytes, versions), null,
        path => new FStreamArchive(path, new BoundedReads(files[path.Replace('\\', '/')].GetStream(), budget, timeout.Token), versions));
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


var requested = "fortnitegame/plugins/gamefeatures/juno/figurecosmetics/content/props/emote/callwaiting/mesh/sm_callwaiting.uasset";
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
        if (material?.TryLoad<UMaterialInterface>(out var loadedMaterial) != true)
            throw new InvalidDataException($"StaticMesh material slot {slotIndex} could not be loaded.");

        if (loadedMaterial is not UMaterialInstanceConstant instance)
            throw new InvalidDataException(
                $"StaticMesh material slot {slotIndex} resolved to {loadedMaterial.ExportType}; expected MaterialInstanceConstant.");

        return new
        {
            exportType = loadedMaterial.ExportType,
            textureParameters = instance.TextureParameterValues
                .Where(parameter => parameter.ParameterValue is not null)
                .Select(parameter => new
                {
                    name = parameter.Name,
                    path = ResolveReferencePath(parameter.ParameterValue!) ?? string.Empty,
                    packageId = ResolveReferencePackageId(parameter.ParameterValue!) ?? string.Empty,
                    index = parameter.ParameterValue.Index,
                    isImport = parameter.ParameterValue.IsImport
                })
                .OrderBy(parameter => parameter.name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(parameter => parameter.index)
                .ToArray(),
            vectorParameters = instance.VectorParameterValues
                .Select(parameter => parameter.Name)
                .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                .ToArray(),
            scalarParameters = instance.ScalarParameterValues
                .Select(parameter => parameter.Name)
                .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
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

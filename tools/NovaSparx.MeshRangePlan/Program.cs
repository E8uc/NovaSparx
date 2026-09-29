using System.Security.Cryptography;
using System.Text.Json;
using CUE4Parse.FileProvider;
using CUE4Parse.UE4.Assets;
using CUE4Parse.UE4.Assets.Exports.StaticMesh;
using CUE4Parse.UE4.IO;
using CUE4Parse.UE4.IO.Objects;
using CUE4Parse.UE4.Versions;
using CUE4Parse.UE4.Readers;
using Microsoft.Extensions.Logging.Abstractions;
using NovaSparx.Backend;

const long MinLargeTocBytes = 16L * 1024 * 1024;
const int MaxPackageBytes = 32 * 1024 * 1024;
const long MaxPlannedRawBytes = 64L * 1024 * 1024;
const int MaxCandidateAttempts = 320;

var outputPath =
    Path.GetFullPath(
        args.FirstOrDefault(argument => !argument.StartsWith("--", StringComparison.Ordinal))
        ?? "mesh-range-plan.json");

Environment.SetEnvironmentVariable(
    "NOVASPARX_CACHE_DIR",
    Path.Combine(
        Path.GetTempPath(),
        "novasparx-mesh-range-plan"));

using var timeout =
    new CancellationTokenSource(
        TimeSpan.FromMinutes(25));

using var http =
    new HttpClient
    {
        Timeout = TimeSpan.FromMinutes(15)
    };

var sources =
    new PublicFortniteSources(
        http,
        NullLogger<PublicFortniteSources>.Instance);

var (manifest, build) =
    await sources.GetLiveManifestAsync(
        timeout.Token);

var versions =
    new VersionContainer(
        EGame.GAME_UE6_0,
        optionOverrides:
            new Dictionary<string, bool>
            {
                ["StaticMesh.KeepMobileMinLODSettingOnDesktop"] = true
            });

using var provider =
    new NovaHybridFileProvider(
        new DirectoryInfo(
            sources.TocCache),
        versions)
    {
        LoadOnDemandTocs = true,
        ReadNaniteData = false,
        ReadShaderMaps = false,
        ReadScriptData = false,
        UseLazyPackageSerialization = true
    };

provider.OnDemandOptions =
    new IoStoreOnDemandOptions
    {
        ChunkHostUri =
            sources.GetOnDemandHostUri(),
        ChunkCacheDirectory =
            new DirectoryInfo(
                sources.ChunkCache),
        Timeout =
            TimeSpan.FromSeconds(120)
    };

Console.WriteLine(
    $"MESH_RANGE_PLAN_REGISTER|{build}");

await provider.RegisterManifestAsync(
    manifest,
    "Fortnite",
    timeout.Token);

provider.Initialize();

foreach (var pair in
         await sources.GetAesKeysAsync(
             timeout.Token))
{
    await provider.SubmitKeyAsync(
        pair.Key,
        pair.Value);
}

await provider.MountAsync();

if (provider.GlobalData is null)
    throw new InvalidDataException(
        "Global script data did not mount.");

var mappings =
    await sources.GetMappingsAsync(
        timeout.Token)
    ?? throw new InvalidDataException(
        "No Fortnite mappings are available.");

provider.MappingsContainer =
    mappings;

CUE4Parse.Globals
    .FatalObjectSerializationErrors =
    true;

var tocFilesByName =
    manifest.Files
        .Where(file =>
            file.FileName.EndsWith(
                ".utoc",
                StringComparison.OrdinalIgnoreCase))
        .GroupBy(
            file =>
                Path.GetFileName(
                    Normalize(
                        file.FileName)),
            StringComparer.OrdinalIgnoreCase)
        .Where(group =>
            group.Count() == 1)
        .ToDictionary(
            group => group.Key,
            group => group.Single(),
            StringComparer.OrdinalIgnoreCase);

var tocLengthCache =
    new Dictionary<string, long>(
        StringComparer.OrdinalIgnoreCase);

long TocLength(string tocName)
{
    if (tocLengthCache.TryGetValue(
            tocName,
            out var cached))
    {
        return cached;
    }

    if (!tocFilesByName.TryGetValue(
            tocName,
            out var file))
    {
        return -1;
    }

    using var stream =
        file.GetStream();

    var length =
        stream.Length;

    tocLengthCache[tocName] =
        length;

    return length;
}

static int CandidateScore(
    FIoStoreEntry entry)
{
    var path =
        Normalize(
            entry.Path)
            .ToLowerInvariant();

    if (
        path.Contains("/textures/") ||
        path.Contains("/materials/") ||
        path.Contains("/curves/") ||
        path.Contains("/audio/") ||
        path.Contains("/soundclasses/") ||
        path.Contains("/vfx/") ||
        path.Contains("physicsasset") ||
        path.Contains("foliagetype"))
    {
        return -10_000;
    }

    var score = 0;

    if (path.Contains("/meshes/"))
        score += 200;

    if (path.Contains("/props/"))
        score += 120;

    if (path.Contains("/environments/"))
        score += 60;

    if (path.Contains("/weapons/"))
        score += 50;

    if (path.Contains("/vehicles/"))
        score += 40;

    var size =
        checked((long)
            entry.Size);

    if (size >= 2 * 1024)
        score += 40;

    if (size >= 8 * 1024)
        score += 40;

    if (size > MaxPackageBytes)
        score -= 500;

    return score;
}

var candidates =
    provider.Files.Values
        .OfType<FIoStoreEntry>()
        .Where(entry =>
            entry.IsPackageData &&
            entry.Path.EndsWith(
                ".uasset",
                StringComparison.OrdinalIgnoreCase) &&
            Path.GetFileNameWithoutExtension(
                    entry.Path)
                .StartsWith(
                    "SM_",
                    StringComparison.OrdinalIgnoreCase))
        .Select(entry =>
        {
            var tocName =
                Path.GetFileName(
                    Normalize(
                        entry.IoStoreReader.Path));

            return new
            {
                Entry = entry,
                TocName = tocName,
                TocBytes =
                    TocLength(
                        tocName),
                Score =
                    CandidateScore(
                        entry)
            };
        })
        .Where(candidate =>
            candidate.TocBytes >
                MinLargeTocBytes &&
            candidate.Score >
                -10_000)
        .OrderByDescending(candidate =>
            candidate.Score)
        .ThenBy(candidate =>
            Math.Abs(
                checked((long)
                    candidate.Entry.Size) -
                64 * 1024))
        .ThenByDescending(candidate =>
            candidate.TocBytes)
        .Take(
            MaxCandidateAttempts)
        .ToArray();

if (candidates.Length == 0)
    throw new InvalidDataException(
        "No StaticMesh package was found inside a UTOC larger than the browser TOC budget.");

object? selectedPlan =
    null;

var rejectCounts =
    new Dictionary<string, int>(
        StringComparer.OrdinalIgnoreCase);

var rejectTraceCount =
    0;

void Reject(
    string reason,
    FIoStoreEntry entry,
    string detail = "")
{
    rejectCounts[reason] =
        rejectCounts.TryGetValue(
            reason,
            out var count)
            ? count + 1
            : 1;

    if (rejectTraceCount++ < 24)
    {
        Console.WriteLine(
            $"MESH_RANGE_PLAN_REJECT|{reason}|{entry.Path}|toc={Path.GetFileName(entry.IoStoreReader.Path)}|entrySize={entry.Size}|{detail}");
    }
}

foreach (var candidate in
         candidates)
{
    timeout.Token
        .ThrowIfCancellationRequested();

    var entry =
        candidate.Entry;

    var packageSize =
        checked((long)
            entry.Size);

    if (packageSize <= 0 ||
        packageSize >
            MaxPackageBytes)
    {
        Reject(
            "package-size",
            entry,
            $"package={packageSize};toc={candidate.TocBytes}");
        continue;
    }

    try
    {
        var packageBytes =
            entry.Read();

        if (packageBytes.Length <= 0 ||
            packageBytes.Length >
                MaxPackageBytes)
        {
            Reject(
                "package-read-size",
                entry,
                $"read={packageBytes.Length};declared={packageSize}");
            continue;
        }

        using var archive =
            new FByteArchive(
                entry.Path,
                packageBytes,
                versions);

        var directPackage =
            new IoPackage(
                archive,
                null,
                (FArchive?) null,
                (FArchive?) null,
                provider);

        var objectName =
            Path.GetFileNameWithoutExtension(
                entry.Path);

        var exportIndex =
            directPackage.GetExportIndex(
                objectName);

        if (exportIndex < 0 ||
            exportIndex >=
                directPackage
                    .ExportsLazy
                    .Length)
        {
            continue;
        }

        var root =
            directPackage
                .ExportsLazy[
                    exportIndex]
                .Value;

        if (root is not UStaticMesh mesh)
        {
            Reject(
                "root-not-staticmesh",
                entry,
                $"root={root?.GetType().Name ?? "null"}");
            continue;
        }

        var lods =
            mesh.RenderData?.LODs;

        if (lods is null)
        {
            Reject(
                "no-render-data",
                entry);
            continue;
        }

        var lodIndex =
            Array.FindIndex(
                lods,
                lod =>
                    !lod.SkipLod &&
                    lod.PositionVertexBuffer is not null &&
                    lod.PositionVertexBuffer.Verts.Length > 0);

        if (lodIndex < 0)
        {
            Reject(
                "no-resident-lod",
                entry,
                $"lods={lods.Length}");
            continue;
        }

        var lod =
            lods[lodIndex];

        var vertices =
            lod.PositionVertexBuffer!.Verts;

        var indices =
            lod.IndexBuffer!.Buffer!;

        if (vertices.Length == 0 ||
            vertices.Length >
                250_000 ||
            indices.Length < 3 ||
            indices.Length >
                1_500_000 ||
            indices.Length % 3 != 0 ||
            indices.Any(index =>
                index >=
                vertices.Length))
        {
            Reject(
                "geometry-budget",
                entry,
                $"vertices={vertices.Length};indices={indices.Length}");
            continue;
        }

        var uv0 =
            lod.VertexBuffer!.UV
                .SelectMany(value =>
                    value.UV.Length > 0
                        ? new[]
                        {
                            value.UV[0].U,
                            value.UV[0].V
                        }
                        : new[]
                        {
                            0f,
                            0f
                        })
                .ToArray();

        if (uv0.Length !=
            vertices.Length * 2)
        {
            Reject(
                "uv-count",
                entry,
                $"uv={uv0.Length};vertices={vertices.Length}");
            continue;
        }

        var positions =
            vertices
                .SelectMany(vertex =>
                    new[]
                    {
                        (float) vertex.X,
                        (float) vertex.Y,
                        (float) vertex.Z
                    })
                .ToArray();

        var reader =
            (IoStoreReader)
            entry.IoStoreReader;

        if (!reader.TryResolve(
                entry.ChunkId,
                out var offsetLength))
        {
            Reject(
                "chunk-unresolved",
                entry);
            continue;
        }

        var blockSize =
            (ulong)
            reader.TocResource
                .Header
                .CompressionBlockSize;

        if (blockSize == 0)
        {
            Reject(
                "zero-block-size",
                entry);
            continue;
        }

        var logicalOffset =
            (ulong)
            offsetLength.Offset;

        var logicalLength =
            (ulong)
            offsetLength.Length;

        if (logicalLength == 0 ||
            logicalLength !=
                (ulong)
                packageBytes.Length)
        {
            Reject(
                "logical-length",
                entry,
                $"logical={logicalLength};package={packageBytes.Length}");
            continue;
        }

        var firstBlock =
            checked((int)
                (logicalOffset /
                 blockSize));

        var lastBlock =
            checked((int)
                ((logicalOffset +
                  logicalLength -
                  1) /
                 blockSize));

        var tocName =
            candidate.TocName;

        if (!tocFilesByName.TryGetValue(
                tocName,
                out var tocManifestFile))
        {
            Reject(
                "toc-manifest-missing",
                entry,
                $"toc={tocName}");
            continue;
        }

        var tocPath =
            Normalize(
                tocManifestFile
                    .FileName)
                .TrimStart('/');

        var blocks =
            new List<object>();

        long totalRawBytes =
            0;

        var valid =
            true;

        for (var blockIndex =
                 firstBlock;
             blockIndex <=
                 lastBlock;
             blockIndex++)
        {
            if (blockIndex < 0 ||
                blockIndex >=
                    reader.TocResource
                        .CompressionBlocks
                        .Length)
            {
                valid =
                    false;
                break;
            }

            ref var block =
                ref reader
                    .TocResource
                    .CompressionBlocks[
                        blockIndex];

            var compressedSize =
                checked((int)
                    block.CompressedSize);

            var rawSize =
                Align16(
                    compressedSize);

            if (rawSize <= 0 ||
                rawSize >
                    4 * 1024 * 1024)
            {
                valid =
                    false;
                break;
            }

            totalRawBytes +=
                rawSize;

            if (totalRawBytes >
                MaxPlannedRawBytes)
            {
                valid =
                    false;
                break;
            }

            var partitionSize =
                (ulong)
                reader.TocResource
                    .Header
                    .PartitionSize;

            if (partitionSize == 0)
            {
                valid =
                    false;
                break;
            }

            var absoluteOffset =
                (ulong)
                block.Offset;

            var partitionIndex =
                checked((int)
                    (absoluteOffset /
                     partitionSize));

            var partitionOffset =
                checked((long)
                    (absoluteOffset %
                     partitionSize));

            var partitionPath =
                PartitionPath(
                    tocPath,
                    partitionIndex);

            if (!manifest.Files.Any(file =>
                    Normalize(file.FileName)
                        .TrimStart('/')
                        .Equals(
                            partitionPath,
                            StringComparison.OrdinalIgnoreCase)))
            {
                valid =
                    false;
                break;
            }

            var method =
                reader.TocResource
                    .CompressionMethods[
                        block.CompressionMethodIndex];

            var iv =
                reader.TocResource
                    .EncryptionMethod ==
                    EIoEncryptionMethod.AES_CTR
                    ? Convert.ToHexString(
                        reader.TocResource
                            .EncryptionIVs[
                                blockIndex]
                            .Bytes)
                    : string.Empty;

            blocks.Add(
                new
                {
                    blockIndex,
                    partitionPath,
                    partitionOffset,
                    compressedSize,
                    rawSize,
                    uncompressedSize =
                        checked((int)
                            block.UncompressedSize),
                    compressionMethod =
                        method.ToString(),
                    iv
                });
        }

        if (!valid ||
            blocks.Count == 0)
        {
            Reject(
                "block-plan-invalid",
                entry,
                $"blocks={blocks.Count};raw={totalRawBytes}");
            continue;
        }

        var indexBytes =
            new byte[
                indices.Length *
                sizeof(uint)];

        Buffer.BlockCopy(
            indices,
            0,
            indexBytes,
            0,
            indexBytes.Length);

        selectedPlan =
            new
            {
                schema =
                    "novasparx.mesh-range-plan.v1",
                build,
                path =
                    Normalize(
                        entry.Path),
                targetToc =
                    tocPath,
                targetTocBytes =
                    candidate.TocBytes,
                targetTocWasTooLarge =
                    candidate.TocBytes >
                    16L * 1024 * 1024,
                packageId =
                    entry.ChunkId
                        .AsPackageId()
                        .id
                        .ToString(
                            "x16"),
                logicalOffset,
                logicalLength,
                compressionBlockSize =
                    blockSize,
                encryptionMethod =
                    reader.TocResource
                        .EncryptionMethod
                        .ToString(),
                encryptionKeyGuid =
                    reader.EncryptionKeyGuid
                        .ToString(),
                packageSha256 =
                    Convert.ToHexString(
                        SHA256.HashData(
                            packageBytes)),
                geometry =
                    new
                    {
                        lodIndex,
                        vertexCount =
                            vertices.Length,
                        indexCount =
                            indices.Length,
                        positionsSha256 =
                            HashFloat(
                                positions),
                        indicesSha256 =
                            Convert.ToHexString(
                                SHA256.HashData(
                                    indexBytes)),
                        uv0Sha256 =
                            HashFloat(
                                uv0)
                    },
                plannedRawBytes =
                    totalRawBytes,
                blocks
            };

        Console.WriteLine(
            $"MESH_RANGE_PLAN_SELECTED|{entry.Path}|{tocPath}|toc={candidate.TocBytes}|package={packageBytes.Length}|blocks={blocks.Count}|raw={totalRawBytes}");

        break;
    }
    catch (Exception error)
    {
        Console.WriteLine(
            $"MESH_RANGE_PLAN_SKIP|{entry.Path}|{error.GetType().Name}|{error.Message}");
    }
}

if (selectedPlan is null)
{
    Console.WriteLine(
        "MESH_RANGE_PLAN_REJECT_SUMMARY|" +
        string.Join(
            ",",
            rejectCounts
                .OrderByDescending(pair => pair.Value)
                .ThenBy(pair => pair.Key)
                .Select(pair => $"{pair.Key}={pair.Value}")));

    throw new InvalidDataException(
        $"No browser-safe StaticMesh package in a UTOC larger than {MinLargeTocBytes} bytes produced a valid range plan.");
}

await File.WriteAllTextAsync(
    outputPath,
    JsonSerializer.Serialize(
        selectedPlan,
        new JsonSerializerOptions
        {
            WriteIndented =
                true
        }),
    timeout.Token);

Console.WriteLine(
    $"MESH_RANGE_PLAN_WRITTEN|{outputPath}");

static int Align16(
    int value) =>
    checked(
        (value + 15) &
        ~15);

static string Normalize(
    string value) =>
    value
        .Replace(
            '\\',
            '/');

static string PartitionPath(
    string tocPath,
    int partition)
{
    if (!tocPath.EndsWith(
            ".utoc",
            StringComparison.OrdinalIgnoreCase))
    {
        throw new InvalidDataException(
            $"IoStore TOC path is invalid: {tocPath}");
    }

    var prefix =
        tocPath[
            ..^".utoc".Length];

    return partition == 0
        ? prefix + ".ucas"
        : prefix +
          "_s" +
          partition +
          ".ucas";
}

static string HashFloat(
    float[] values)
{
    var bytes =
        new byte[
            values.Length *
            sizeof(float)];

    Buffer.BlockCopy(
        values,
        0,
        bytes,
        0,
        bytes.Length);

    return Convert.ToHexString(
        SHA256.HashData(
            bytes));
}

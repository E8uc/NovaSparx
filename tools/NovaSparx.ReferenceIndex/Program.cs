using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CUE4Parse.UE4.AssetRegistry;
using CUE4Parse.UE4.AssetRegistry.Objects;
using CUE4Parse.UE4.IO;
using CUE4Parse.UE4.IO.Objects;
using CUE4Parse.UE4.Versions;
using Microsoft.Extensions.Logging.Abstractions;
using NovaSparx.Backend;

var versionOnly =
    args.Any(
        argument =>
            argument.Equals(
                "--version-only",
                StringComparison.OrdinalIgnoreCase));

var outputArgument =
    args.FirstOrDefault(
        argument =>
            !argument.StartsWith(
                "--",
                StringComparison.Ordinal));

var outputDirectory =
    !string.IsNullOrWhiteSpace(
        outputArgument)
        ? Path.GetFullPath(
            outputArgument)
        : Path.GetFullPath(
            Path.Combine(
                AppContext.BaseDirectory,
                "../../../../web/reference-index"));

Directory.CreateDirectory(outputDirectory);

Environment.SetEnvironmentVariable(
    "NOVASPARX_CACHE_DIR",
    Path.Combine(
        Path.GetTempPath(),
        "novasparx-reference-index"));

using var http =
    new HttpClient
    {
        Timeout =
            TimeSpan.FromMinutes(15)
    };

var sources =
    new PublicFortniteSources(
        http,
        NullLogger<PublicFortniteSources>.Instance);

using var timeout =
    new CancellationTokenSource(
        TimeSpan.FromMinutes(25));

Console.WriteLine(
    "Downloading current Fortnite manifest metadata...");

var (
    manifest,
    version) =
    await sources.GetLiveManifestAsync(
        timeout.Token);

if (versionOnly)
{
    Console.WriteLine(
        $"LIVE_FORTNITE_VERSION={version}");

    return;
}

var versions =
    new VersionContainer(
        EGame.GAME_UE6_0);

using var provider =
    new NovaHybridFileProvider(
        new DirectoryInfo(
            sources.TocCache),
        versions)
    {
        LoadOnDemandTocs =
            true,

        ReadNaniteData =
            false,

        ReadShaderMaps =
            false,

        ReadScriptData =
            false,

        UseLazyPackageSerialization =
            true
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
            TimeSpan.FromSeconds(
                120)
    };

Console.WriteLine(
    $"Registering live Fortnite archives for {version}...");

await provider.RegisterManifestAsync(
    manifest,
    "Fortnite",
    timeout.Token);

try
{
    var studio =
        await sources.GetStudioManifestAsync(
            timeout.Token);

    if (studio is not null)
    {
        var (
            studioManifest,
            studioVersion) =
            studio.Value;

        Console.WriteLine(
            $"Registering Fortnite_Studio archives for {studioVersion}...");

        await provider.RegisterManifestAsync(
            studioManifest,
            "Fortnite_Studio",
            timeout.Token);
    }
}
catch (Exception ex)
{
    Console.WriteLine(
        $"Fortnite_Studio manifest warning: {ex.Message}");
}

provider.Initialize();

try
{
    var keys =
        await sources.GetAesKeysAsync(
            timeout.Token);

    foreach (
        var pair in keys)
    {
        await provider.SubmitKeyAsync(
            pair.Key,
            pair.Value);
    }
}
catch (Exception ex)
{
    Console.WriteLine(
        $"AES key source warning: {ex.Message}");
}

Console.WriteLine(
    "Mounting Fortnite archives to locate AssetRegistry.bin...");

await provider.MountAsync();

try
{
    provider.LoadVirtualPaths();
}
catch (Exception ex)
{
    Console.WriteLine(
        $"Virtual path warning: {ex.Message}");
}

try
{
    provider.PostMount();
}
catch (Exception ex)
{
    Console.WriteLine(
        $"Post-mount warning: {ex.Message}");
}

var generatedRoot =
    Directory.GetParent(
        outputDirectory)
        ?.FullName
    ?? outputDirectory;

var locationOutputDirectory =
    Path.Combine(
        generatedRoot,
        "location-index");

var packageIdOutputDirectory =
    Path.Combine(
        generatedRoot,
        "package-id-index");

var assetListOutputDirectory =
    Path.Combine(
        generatedRoot,
        "asset-list");

var visualOutputDirectory =
    Path.Combine(
        generatedRoot,
        "visual-index");

var canonicalAssetPaths =
    new SortedSet<string>(
        StringComparer.OrdinalIgnoreCase);

var packageLocations =
    new SortedDictionary<
        string,
        string>(
            StringComparer.Ordinal);

var packageIdLocations =
    new SortedDictionary<
        string,
        string[]>(
            StringComparer.Ordinal);

var locationContainers =
    new HashSet<string>(
        StringComparer.OrdinalIgnoreCase);

static string PreferredContainer(
    string current,
    string candidate)
{
    var currentOnDemand =
        current.Contains(
            "_OnDemand",
            StringComparison.OrdinalIgnoreCase);

    var candidateOnDemand =
        candidate.Contains(
            "_OnDemand",
            StringComparison.OrdinalIgnoreCase);

    if (
        currentOnDemand !=
        candidateOnDemand)
    {
        return currentOnDemand
            ? candidate
            : current;
    }

    return string.Compare(
            current,
            candidate,
            StringComparison.OrdinalIgnoreCase) <= 0
        ? current
        : candidate;
}

foreach (
    var entry in provider.Files
        .Values
        .OfType<FIoStoreEntry>())
{
    if (
        !entry.IsPackageData ||
        entry.IsOptionalPackage ||
        !(
            entry.Path.EndsWith(
                ".uasset",
                StringComparison.OrdinalIgnoreCase) ||
            entry.Path.EndsWith(
                ".umap",
                StringComparison.OrdinalIgnoreCase)
        )
    )
    {
        continue;
    }

    var canonicalPath =
        entry.Path
            .Replace('\\', '/')
            .TrimStart('/');

    var path =
        canonicalPath
            .ToLowerInvariant();

    var tocPath =
        Path.GetFileName(
            entry.IoStoreReader.Path
                .Replace('\\', '/')
                .TrimStart('/'));

    if (
        string.IsNullOrWhiteSpace(path) ||
        string.IsNullOrWhiteSpace(tocPath))
    {
        continue;
    }

    if (
        packageLocations.TryGetValue(
            path,
            out var existingTocPath))
    {
        packageLocations[path] =
            PreferredContainer(
                existingTocPath,
                tocPath);
    }
    else
    {
        packageLocations[path] =
            tocPath;
    }

    var packageId =
        entry.ChunkId
            .AsPackageId()
            .id
            .ToString(
                "x16");

    if (
        packageIdLocations.TryGetValue(
            packageId,
            out var existingPackageLocation))
    {
        if (
            !string.Equals(
                existingPackageLocation[0],
                canonicalPath,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(
                $"PackageId {packageId} maps to multiple package paths: " +
                $"{existingPackageLocation[0]} and {canonicalPath}.");
        }

        existingPackageLocation[1] =
            PreferredContainer(
                existingPackageLocation[1],
                tocPath);
    }
    else
    {
        packageIdLocations[
            packageId] =
            [
                canonicalPath,
                tocPath
            ];
    }

    canonicalAssetPaths.Add(
        canonicalPath);

    locationContainers.Add(
        tocPath);
}

static byte LocationShard(
    string value)
{
    uint hash =
        2166136261;

    foreach (
        var item in Encoding.UTF8
            .GetBytes(
                value
                    .ToLowerInvariant()))
    {
        hash ^=
            item;

        hash =
            unchecked(
                hash *
                16777619);
    }

    return (byte)(
        hash &
        0xff);
}

static async Task<(
    int Entries,
    int Shards,
    long Bytes)>
WriteLocationIndexAsync(
    string root,
    IReadOnlyDictionary<
        string,
        string> source,
    string version,
    int containerCount,
    CancellationToken cancellationToken)
{
    var temporary =
        root +
        ".tmp";

    if (
        Directory.Exists(
            temporary))
    {
        Directory.Delete(
            temporary,
            recursive: true);
    }

    Directory.CreateDirectory(
        temporary);

    var buckets =
        new Dictionary<
            byte,
            SortedDictionary<
                string,
                string>>();

    foreach (
        var pair in source)
    {
        var shard =
            LocationShard(
                pair.Key);

        if (
            !buckets.TryGetValue(
                shard,
                out var values))
        {
            values =
                new SortedDictionary<
                    string,
                    string>(
                        StringComparer.Ordinal);

            buckets[
                shard] =
                values;
        }

        values[
            pair.Key] =
            pair.Value;
    }

    var options =
        new JsonSerializerOptions
        {
            PropertyNamingPolicy =
                JsonNamingPolicy.CamelCase,
            WriteIndented =
                false
        };

    long totalBytes = 0;

    foreach (
        var pair in buckets)
    {
        var path =
            Path.Combine(
                temporary,
                $"{pair.Key:x2}.json.gz");

        await using var file =
            new FileStream(
                path,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None);

        await using var gzip =
            new GZipStream(
                file,
                CompressionLevel.SmallestSize);

        var payload =
            new Dictionary<
                string,
                object?>
            {
                ["schema"] =
                    "novasparx.asset-locations.v1",

                ["valueProperty"] =
                    "toc",

                ["items"] =
                    pair.Value
            };

        await JsonSerializer
            .SerializeAsync(
                gzip,
                payload,
                options,
                cancellationToken);

        await gzip.FlushAsync(
            cancellationToken);

        totalBytes +=
            file.Length;
    }

    var manifest =
        new
        {
            schema =
                "novasparx.asset-locations.v1",

            builtAt =
                DateTimeOffset.UtcNow,

            fortniteVersion =
                version,

            hash =
                "fnv1a32-low-byte",

            entries =
                source.Count,

            containers =
                containerCount,

            shards =
                buckets.Count,

            bytes =
                totalBytes,

            path =
                "{shard}.json.gz"
        };

    await File.WriteAllTextAsync(
        Path.Combine(
            temporary,
            "manifest.json"),
        JsonSerializer.Serialize(
            manifest,
            new JsonSerializerOptions
            {
                PropertyNamingPolicy =
                    JsonNamingPolicy.CamelCase,
                WriteIndented =
                    true
            }),
        cancellationToken);

    if (
        Directory.Exists(
            root))
    {
        Directory.Delete(
            root,
            recursive: true);
    }

    Directory.Move(
        temporary,
        root);

    return (
        source.Count,
        buckets.Count,
        totalBytes);
}

static async Task<(
    int Entries,
    int Shards,
    long Bytes)>
WritePackageIdIndexAsync(
    string root,
    IReadOnlyDictionary<
        string,
        string[]> source,
    string version,
    int containerCount,
    CancellationToken cancellationToken)
{
    var temporary =
        root +
        ".tmp";

    if (
        Directory.Exists(
            temporary))
    {
        Directory.Delete(
            temporary,
            recursive: true);
    }

    Directory.CreateDirectory(
        temporary);

    var buckets =
        new Dictionary<
            byte,
            SortedDictionary<
                string,
                string[]>>();

    foreach (
        var pair in source)
    {
        var shard =
            LocationShard(
                pair.Key);

        if (
            !buckets.TryGetValue(
                shard,
                out var values))
        {
            values =
                new SortedDictionary<
                    string,
                    string[]>(
                        StringComparer.Ordinal);

            buckets[
                shard] =
                values;
        }

        values[
            pair.Key] =
            pair.Value;
    }

    var options =
        new JsonSerializerOptions
        {
            PropertyNamingPolicy =
                JsonNamingPolicy.CamelCase,
            WriteIndented =
                false
        };

    long totalBytes = 0;

    foreach (
        var pair in buckets)
    {
        var path =
            Path.Combine(
                temporary,
                $"{pair.Key:x2}.json.gz");

        await using var file =
            new FileStream(
                path,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None);

        await using var gzip =
            new GZipStream(
                file,
                CompressionLevel.SmallestSize);

        var payload =
            new Dictionary<
                string,
                object?>
            {
                ["schema"] =
                    "novasparx.package-id-locations.v1",

                ["valueProperties"] =
                    new[]
                    {
                        "path",
                        "toc"
                    },

                ["items"] =
                    pair.Value
            };

        await JsonSerializer
            .SerializeAsync(
                gzip,
                payload,
                options,
                cancellationToken);

        await gzip.FlushAsync(
            cancellationToken);

        totalBytes +=
            file.Length;
    }

    var manifest =
        new
        {
            schema =
                "novasparx.package-id-locations.v1",

            builtAt =
                DateTimeOffset.UtcNow,

            fortniteVersion =
                version,

            hash =
                "fnv1a32-low-byte",

            entries =
                source.Count,

            containers =
                containerCount,

            shards =
                buckets.Count,

            bytes =
                totalBytes,

            path =
                "{shard}.json.gz",

            valueProperties =
                new[]
                {
                    "path",
                    "toc"
                }
        };

    await File.WriteAllTextAsync(
        Path.Combine(
            temporary,
            "manifest.json"),
        JsonSerializer.Serialize(
            manifest,
            new JsonSerializerOptions
            {
                PropertyNamingPolicy =
                    JsonNamingPolicy.CamelCase,
                WriteIndented =
                    true
            }),
        cancellationToken);

    if (
        Directory.Exists(
            root))
    {
        Directory.Delete(
            root,
            recursive: true);
    }

    Directory.Move(
        temporary,
        root);

    return (
        source.Count,
        buckets.Count,
        totalBytes);
}

static async Task<(
    int Entries,
    long Bytes,
    string Sha256)>
WriteAssetListAsync(
    string root,
    IEnumerable<string> source,
    string version,
    CancellationToken cancellationToken)
{
    var temporary =
        root +
        ".tmp";

    if (
        Directory.Exists(
            temporary))
    {
        Directory.Delete(
            temporary,
            recursive: true);
    }

    Directory.CreateDirectory(
        temporary);

    var outputPath =
        Path.Combine(
            temporary,
            "fortnite_assets.gz");

    var entries =
        0;

    await using (
        var file =
            new FileStream(
                outputPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None))
    await using (
        var gzip =
            new GZipStream(
                file,
                CompressionLevel.SmallestSize))
    await using (
        var writer =
            new StreamWriter(
                gzip,
                new UTF8Encoding(
                    encoderShouldEmitUTF8Identifier:
                        false),
                bufferSize:
                    64 * 1024,
                leaveOpen:
                    false))
    {
        foreach (
            var path in source)
        {
            cancellationToken
                .ThrowIfCancellationRequested();

            if (
                string.IsNullOrWhiteSpace(
                    path))
            {
                continue;
            }

            await writer.WriteLineAsync(
                path.AsMemory(),
                cancellationToken);

            entries++;
        }

        await writer.FlushAsync(
            cancellationToken);
    }

    if (entries < 1)
    {
        throw new InvalidDataException(
            "NovaSparx generated an empty canonical Fortnite asset list.");
    }

    var info =
        new FileInfo(
            outputPath);

    string sha256;

    using (
        var hashInput =
            File.OpenRead(
                outputPath))
    {
        sha256 =
            Convert.ToHexString(
                    SHA256.HashData(
                        hashInput))
                .ToLowerInvariant();
    }

    var manifest =
        new
        {
            schema =
                "novasparx.asset-list.v1",

            builtAt =
                DateTimeOffset.UtcNow,

            fortniteVersion =
                version,

            entries,

            bytes =
                info.Length,

            sha256,

            path =
                "fortnite_assets.gz"
        };

    await File.WriteAllTextAsync(
        Path.Combine(
            temporary,
            "manifest.json"),
        JsonSerializer.Serialize(
            manifest,
            new JsonSerializerOptions
            {
                PropertyNamingPolicy =
                    JsonNamingPolicy.CamelCase,
                WriteIndented =
                    true
            }) +
        "\n",
        cancellationToken);

    if (
        Directory.Exists(
            root))
    {
        Directory.Delete(
            root,
            recursive: true);
    }

    Directory.Move(
        temporary,
        root);

    return (
        entries,
        info.Length,
        sha256);
}

if (
    packageLocations.Count <
        1)
{
    throw new InvalidDataException(
        "Mounted Fortnite IoStore indexes exposed no package locations.");
}

var locationStats =
    await WriteLocationIndexAsync(
        locationOutputDirectory,
        packageLocations,
        version,
        locationContainers.Count,
        timeout.Token);

Console.WriteLine(
    $"ASSET_LOCATION_INDEX|packages={locationStats.Entries}|containers={locationContainers.Count}|shards={locationStats.Shards}|bytes={locationStats.Bytes}");

var packageIdStats =
    await WritePackageIdIndexAsync(
        packageIdOutputDirectory,
        packageIdLocations,
        version,
        locationContainers.Count,
        timeout.Token);

Console.WriteLine(
    $"PACKAGE_ID_LOCATION_INDEX|packages={packageIdStats.Entries}|containers={locationContainers.Count}|shards={packageIdStats.Shards}|bytes={packageIdStats.Bytes}");

if (
    packageIdStats.Entries !=
        locationStats.Entries)
{
    throw new InvalidDataException(
        $"PackageId index count {packageIdStats.Entries} does not match location index count {locationStats.Entries}.");
}

var assetListStats =
    await WriteAssetListAsync(
        assetListOutputDirectory,
        canonicalAssetPaths,
        version,
        timeout.Token);

Console.WriteLine(
    $"CANONICAL_ASSET_LIST|assets={assetListStats.Entries}|bytes={assetListStats.Bytes}|sha256={assetListStats.Sha256}");

if (
    assetListStats.Entries !=
        locationStats.Entries)
{
    throw new InvalidDataException(
        $"Canonical asset list count {assetListStats.Entries} does not match location index count {locationStats.Entries}.");
}

var registryEntry =
    provider.Files
        .Where(
            pair =>
                pair.Key
                    .Replace('\\', '/')
                    .EndsWith(
                        "AssetRegistry.bin",
                        StringComparison.OrdinalIgnoreCase))
        .OrderBy(
            pair =>
                string.Equals(
                    pair.Key
                        .Replace('\\', '/'),
                    "FortniteGame/AssetRegistry.bin",
                    StringComparison.OrdinalIgnoreCase)
                    ? 0
                    : 1)
        .ThenBy(
            pair =>
                pair.Key.Length)
        .Select(
            pair =>
                pair.Value)
        .FirstOrDefault();

if (registryEntry is null)
{
    Console.WriteLine(
        "Current live Fortnite delivery does not expose AssetRegistry.bin through the mounted provider. " +
        "Writing an unavailable manifest; runtime JSON verification remains the fallback.");

    if (Directory.Exists(outputDirectory))
    {
        Directory.Delete(
            outputDirectory,
            recursive: true);
    }

    Directory.CreateDirectory(
        outputDirectory);

    var unavailable =
        new
        {
            schema =
                "novasparx.asset-references.v1",

            builtAt =
                DateTimeOffset.UtcNow,

            fortniteVersion =
                version,

            available =
                false,

            reason =
                "AssetRegistry.bin is not exposed by the current live manifest/provider.",

            hash =
                "fnv1a32-low-byte",

            meshToBlueprints =
                new
                {
                    entries = 0,
                    bytes = 0L,
                    path =
                        "mesh/{shard}.json.gz"
                },

            blueprintToMeshes =
                new
                {
                    entries = 0,
                    bytes = 0L,
                    path =
                        "blueprint/{shard}.json.gz"
                }
        };

    await File.WriteAllTextAsync(
        Path.Combine(
            outputDirectory,
            "manifest.json"),
        JsonSerializer.Serialize(
            unavailable,
            new JsonSerializerOptions
            {
                PropertyNamingPolicy =
                    JsonNamingPolicy.CamelCase,
                WriteIndented =
                    true
            }),
        timeout.Token);

    return;
}

Console.WriteLine(
    $"Parsing {registryEntry.Path}...");

using var archive =
    registryEntry.CreateReader();

var registry =
    new FAssetRegistryState(
        archive);

var classByPackage =
    registry
        .PreallocatedAssetDataBuffers
        .GroupBy(
            asset =>
                asset.PackageName.Text,
            StringComparer.OrdinalIgnoreCase)
        .ToDictionary(
            group =>
                group.Key,
            group =>
                group
                    .Select(
                        asset =>
                            asset.AssetClass.Text)
                    .Where(
                        value =>
                            !string.IsNullOrWhiteSpace(
                                value))
                    .ToHashSet(
                        StringComparer.OrdinalIgnoreCase),
            StringComparer.OrdinalIgnoreCase);

static string ClassLeaf(
    string value)
{
    value =
        (value ?? string.Empty)
            .Trim()
            .Trim('\'', '"');

    var separator =
        Math.Max(
            value.LastIndexOf('/'),
            value.LastIndexOf('.'));

    if (
        separator >= 0 &&
        separator + 1 <
            value.Length)
    {
        value =
            value[
                (separator + 1)..];
    }

    if (
        value.Length > 1 &&
        value[0] == 'U' &&
        char.IsUpper(value[1]))
    {
        value =
            value[1..];
    }

    return value;
}

static bool IsMeshClass(
    IReadOnlyCollection<string>? classes) =>
    classes is not null &&
    classes.Any(
        value =>
        {
            var type =
                ClassLeaf(value);

            return
                type.Equals(
                    "StaticMesh",
                    StringComparison.OrdinalIgnoreCase) ||
                type.Equals(
                    "SkeletalMesh",
                    StringComparison.OrdinalIgnoreCase);
        });

static bool IsBlueprintClass(
    IReadOnlyCollection<string>? classes) =>
    classes is not null &&
    classes.Any(
        value =>
        {
            var type =
                ClassLeaf(value);

            return type.Equals(
                       "Blueprint",
                       StringComparison.OrdinalIgnoreCase) ||
                   type.Equals(
                       "WidgetBlueprint",
                       StringComparison.OrdinalIgnoreCase) ||
                   type.Equals(
                       "AnimBlueprint",
                       StringComparison.OrdinalIgnoreCase) ||
                   type.Equals(
                       "ControlRigBlueprint",
                       StringComparison.OrdinalIgnoreCase) ||
                   type.Equals(
                       "BlueprintGeneratedClass",
                       StringComparison.OrdinalIgnoreCase) ||
                   type.Equals(
                       "WidgetBlueprintGeneratedClass",
                       StringComparison.OrdinalIgnoreCase) ||
                   type.Equals(
                       "AnimBlueprintGeneratedClass",
                       StringComparison.OrdinalIgnoreCase) ||
                   type.Equals(
                       "ControlRigBlueprintGeneratedClass",
                       StringComparison.OrdinalIgnoreCase);
        });

static bool IsMaterialClass(
    IReadOnlyCollection<string>? classes) =>
    classes is not null &&
    classes.Any(
        value =>
            ClassLeaf(value)
                .StartsWith(
                    "Material",
                    StringComparison.OrdinalIgnoreCase));

static bool IsTexture2DClass(
    IReadOnlyCollection<string>? classes) =>
    classes is not null &&
    classes.Any(
        value =>
            ClassLeaf(value)
                .Equals(
                    "Texture2D",
                    StringComparison.OrdinalIgnoreCase));

var nodes =
    registry
        .PreallocatedDependsNodeDataBuffers;

var classCounts =
    new Dictionary<
        string,
        int>(
            StringComparer.OrdinalIgnoreCase);

foreach (
    var pair
    in classByPackage)
{
    foreach (
        var className
        in pair.Value)
    {
        var leaf =
            ClassLeaf(
                className);

        if (
            classCounts.TryGetValue(
                leaf,
                out var existing))
        {
            classCounts[
                leaf] =
                existing +
                1;
        }
        else
        {
            classCounts[
                leaf] =
                1;
        }
    }
}

var meshClassPackages =
    0;

var materialClassPackages =
    0;

var textureClassPackages =
    0;

foreach (
    var pair
    in classByPackage)
{
    if (
        IsMeshClass(
            pair.Value))
    {
        meshClassPackages++;
    }

    if (
        IsMaterialClass(
            pair.Value))
    {
        materialClassPackages++;
    }

    if (
        IsTexture2DClass(
            pair.Value))
    {
        textureClassPackages++;
    }
}

var nodesWithPackageDependencies =
    0;

long totalPackageDependencies =
    0;

foreach (
    var node
    in nodes)
{
    if (
        node.PackageDependencies is not null &&
        node.PackageDependencies.Length >
        0)
    {
        nodesWithPackageDependencies++;
        totalPackageDependencies +=
            node.PackageDependencies
                .Length;
    }
}

var topClassesText =
    string.Join(
        ",",
        classCounts
            .OrderByDescending(
                pair =>
                    pair.Value)
            .ThenBy(
                pair =>
                    pair.Key,
                StringComparer.OrdinalIgnoreCase)
            .Take(
                24)
            .Select(
                pair =>
                    pair.Key +
                    ":" +
                    pair.Value));

Console.WriteLine(
    "ASSET_REGISTRY_VISUAL_DIAGNOSTIC|" +
    "assets=" +
    registry.PreallocatedAssetDataBuffers.Length +
    "|classPackages=" +
    classByPackage.Count +
    "|meshClassPackages=" +
    meshClassPackages +
    "|materialClassPackages=" +
    materialClassPackages +
    "|textureClassPackages=" +
    textureClassPackages +
    "|nodes=" +
    nodes.Length +
    "|nodesWithPackageDependencies=" +
    nodesWithPackageDependencies +
    "|packageDependencies=" +
    totalPackageDependencies +
    "|topClasses=" +
    topClassesText);

var sampleCount =
    0;

foreach (
    var sample
    in nodes)
{
    var packageName =
        sample.Identifier
            ?.PackageName
            .Text;

    if (
        string.IsNullOrWhiteSpace(
            packageName))
    {
        continue;
    }

    classByPackage.TryGetValue(
        packageName,
        out var sampleClasses);

    var sampleClassText =
        sampleClasses is null
            ? string.Empty
            : string.Join(
                ",",
                sampleClasses);

    var dependencyCount =
        sample.PackageDependencies
            is null
            ? 0
            : sample.PackageDependencies
                .Length;

    var referencerCount =
        sample.Referencers
            is null
            ? 0
            : sample.Referencers
                .Length;

    Console.WriteLine(
        "ASSET_REGISTRY_NODE_SAMPLE|" +
        "package=" +
        packageName +
        "|classes=" +
        sampleClassText +
        "|packageDeps=" +
        dependencyCount +
        "|referencers=" +
        referencerCount);

    sampleCount++;

    if (
        sampleCount >=
        12)
    {
        break;
    }
}

var nodeIndexByPackage =
    new Dictionary<
        string,
        int>(
            StringComparer.OrdinalIgnoreCase);

for (
    var index = 0;
    index < nodes.Length;
    index++)
{
    var packageName =
        nodes[index]
            .Identifier
            ?.PackageName
            .Text;

    if (
        !string.IsNullOrWhiteSpace(
            packageName) &&
        !nodeIndexByPackage.ContainsKey(
            packageName))
    {
        nodeIndexByPackage[
            packageName] =
            index;
    }
}

string? CanonicalPathForPackage(
    string packageName)
{
    if (
        string.IsNullOrWhiteSpace(
            packageName) ||
        !provider.TryGetGameFile(
            packageName,
            out var gameFile) ||
        gameFile is not
            FIoStoreEntry ioEntry ||
        !ioEntry.IsPackageData ||
        ioEntry.IsOptionalPackage)
    {
        return null;
    }

    var canonicalPath =
        ioEntry.Path
            .Replace('\\', '/')
            .TrimStart('/');

    return
        canonicalPath.EndsWith(
                ".uasset",
                StringComparison.OrdinalIgnoreCase) ||
        canonicalPath.EndsWith(
                ".umap",
                StringComparison.OrdinalIgnoreCase)
            ? canonicalPath
            : null;
}

var materialTextureCache =
    new Dictionary<
        string,
        string[]>(
            StringComparer.OrdinalIgnoreCase);

string[] ResolveMaterialTextures(
    string materialPackage,
    HashSet<string> visiting,
    int depth = 0)
{
    if (
        materialTextureCache
            .TryGetValue(
                materialPackage,
                out var cached))
    {
        return cached;
    }

    if (
        depth >= 8 ||
        !visiting.Add(
            materialPackage) ||
        !nodeIndexByPackage.TryGetValue(
            materialPackage,
            out var materialIndex))
    {
        return [];
    }

    var textures =
        new SortedSet<string>(
            StringComparer.OrdinalIgnoreCase);

    foreach (
        var dependencyIndex
        in nodes[
                materialIndex]
            .PackageDependencies)
    {
        if (
            dependencyIndex < 0 ||
            dependencyIndex >=
                nodes.Length)
        {
            continue;
        }

        var dependencyPackage =
            nodes[
                dependencyIndex]
                .Identifier
                ?.PackageName
                .Text;

        if (
            string.IsNullOrWhiteSpace(
                dependencyPackage) ||
            !classByPackage.TryGetValue(
                dependencyPackage,
                out var dependencyClasses))
        {
            continue;
        }

        if (
            IsTexture2DClass(
                dependencyClasses))
        {
            var texturePath =
                CanonicalPathForPackage(
                    dependencyPackage);

            if (
                !string.IsNullOrWhiteSpace(
                    texturePath))
            {
                textures.Add(
                    texturePath);
            }

            continue;
        }

        if (
            IsMaterialClass(
                dependencyClasses))
        {
            foreach (
                var texturePath
                in ResolveMaterialTextures(
                    dependencyPackage,
                    visiting,
                    depth + 1))
            {
                textures.Add(
                    texturePath);

                if (
                    textures.Count >=
                    64)
                {
                    break;
                }
            }
        }

        if (
            textures.Count >=
            64)
        {
            break;
        }
    }

    visiting.Remove(
        materialPackage);

    var result =
        textures
            .Take(
                64)
            .ToArray();

    materialTextureCache[
        materialPackage] =
        result;

    return result;
}

var meshToTextures =
    new Dictionary<
        string,
        SortedSet<string>>(
            StringComparer.OrdinalIgnoreCase);

var visualMaterialLinks =
    0;

var visualMeshClassPackages =
    0;

var visualMeshLocations =
    0;

var visualMeshDependencies =
    0;

var visualMeshDependencyClasses =
    new Dictionary<
        string,
        int>(
            StringComparer.OrdinalIgnoreCase);

var visualLocationMisses =
    new List<string>();

for (
    var index = 0;
    index < nodes.Length;
    index++)
{
    var node =
        nodes[index];

    var meshPackage =
        node.Identifier
            ?.PackageName
            .Text;

    if (
        string.IsNullOrWhiteSpace(
            meshPackage) ||
        !classByPackage.TryGetValue(
            meshPackage,
            out var meshClasses) ||
        !IsMeshClass(
            meshClasses))
    {
        continue;
    }

    visualMeshClassPackages++;

    var meshPath =
        CanonicalPathForPackage(
            meshPackage);

    if (
        string.IsNullOrWhiteSpace(
            meshPath))
    {
        if (
            visualLocationMisses.Count <
            12)
        {
            visualLocationMisses.Add(
                meshPackage);
        }

        continue;
    }

    visualMeshLocations++;

    var textures =
        new SortedSet<string>(
            StringComparer.OrdinalIgnoreCase);

    foreach (
        var dependencyIndex
        in node.PackageDependencies)
    {
        if (
            dependencyIndex < 0 ||
            dependencyIndex >=
                nodes.Length)
        {
            continue;
        }

        var dependencyPackage =
            nodes[
                dependencyIndex]
                .Identifier
                ?.PackageName
                .Text;

        if (
            string.IsNullOrWhiteSpace(
                dependencyPackage) ||
            !classByPackage.TryGetValue(
                dependencyPackage,
                out var dependencyClasses))
        {
            continue;
        }

        visualMeshDependencies++;

        foreach (
            var dependencyClass
            in dependencyClasses)
        {
            var leaf =
                ClassLeaf(
                    dependencyClass);

            visualMeshDependencyClasses[
                leaf] =
                visualMeshDependencyClasses
                    .TryGetValue(
                        leaf,
                        out var count)
                    ? count + 1
                    : 1;
        }

        if (
            IsTexture2DClass(
                dependencyClasses))
        {
            var texturePath =
                CanonicalPathForPackage(
                    dependencyPackage);

            if (
                !string.IsNullOrWhiteSpace(
                    texturePath))
            {
                textures.Add(
                    texturePath);
            }

            continue;
        }

        if (
            !IsMaterialClass(
                dependencyClasses))
        {
            continue;
        }

        visualMaterialLinks++;

        foreach (
            var texturePath
            in ResolveMaterialTextures(
                dependencyPackage,
                new HashSet<string>(
                    StringComparer.OrdinalIgnoreCase)))
        {
            textures.Add(
                texturePath);

            if (
                textures.Count >=
                64)
            {
                break;
            }
        }

        if (
            textures.Count >=
            64)
        {
            break;
        }
    }

    if (
        textures.Count > 0)
    {
        meshToTextures[
            meshPath] =
            textures;
    }
}

Console.WriteLine(
    $"VISUAL_DEPENDENCY_GRAPH|meshes={meshToTextures.Count}|meshClasses={visualMeshClassPackages}|meshLocations={visualMeshLocations}|dependencies={visualMeshDependencies}|materials={materialTextureCache.Count}|materialLinks={visualMaterialLinks}");

Console.WriteLine(
    "VISUAL_DEPENDENCY_CLASSES|" +
    string.Join(
        ",",
        visualMeshDependencyClasses
            .OrderByDescending(
                pair =>
                    pair.Value)
            .ThenBy(
                pair =>
                    pair.Key,
                StringComparer.OrdinalIgnoreCase)
            .Take(
                30)
            .Select(
                pair =>
                    $"{pair.Key}:{pair.Value}")));

if (
    visualLocationMisses.Count >
    0)
{
    Console.WriteLine(
        "VISUAL_LOCATION_MISSES|" +
        string.Join(
            "|",
            visualLocationMisses));
}

var meshToBlueprints =
    new Dictionary<
        string,
        SortedSet<string>>(
            StringComparer.OrdinalIgnoreCase);

var blueprintToMeshes =
    new Dictionary<
        string,
        SortedSet<string>>(
            StringComparer.OrdinalIgnoreCase);

for (
    var index = 0;
    index < nodes.Length;
    index++)
{
    var node =
        nodes[index];

    var meshPackage =
        node.Identifier
            ?.PackageName
            .Text;

    if (
        string.IsNullOrWhiteSpace(
            meshPackage) ||
        !classByPackage.TryGetValue(
            meshPackage,
            out var meshClasses) ||
        !IsMeshClass(
            meshClasses))
    {
        continue;
    }

    foreach (
        var referencerIndex
        in node.Referencers)
    {
        if (
            referencerIndex < 0 ||
            referencerIndex >=
                nodes.Length)
        {
            continue;
        }

        var blueprintPackage =
            nodes[
                referencerIndex]
                .Identifier
                ?.PackageName
                .Text;

        if (
            string.IsNullOrWhiteSpace(
                blueprintPackage) ||
            !classByPackage.TryGetValue(
                blueprintPackage,
                out var blueprintClasses) ||
            !IsBlueprintClass(
                blueprintClasses))
        {
            continue;
        }

        if (
            !meshToBlueprints.TryGetValue(
                meshPackage,
                out var blueprintSet))
        {
            blueprintSet =
                new SortedSet<string>(
                    StringComparer.OrdinalIgnoreCase);

            meshToBlueprints[
                meshPackage] =
                blueprintSet;
        }

        blueprintSet.Add(
            blueprintPackage);

        if (
            !blueprintToMeshes.TryGetValue(
                blueprintPackage,
                out var meshSet))
        {
            meshSet =
                new SortedSet<string>(
                    StringComparer.OrdinalIgnoreCase);

            blueprintToMeshes[
                blueprintPackage] =
                meshSet;
        }

        meshSet.Add(
            meshPackage);
    }
}

Console.WriteLine(
    $"Verified {meshToBlueprints.Count:N0} mesh packages with Blueprint referencers.");

var temporary =
    outputDirectory +
    ".tmp";

if (Directory.Exists(temporary))
    Directory.Delete(
        temporary,
        recursive: true);

Directory.CreateDirectory(
    temporary);

var meshShardDirectory =
    Path.Combine(
        temporary,
        "mesh");

var blueprintShardDirectory =
    Path.Combine(
        temporary,
        "blueprint");

Directory.CreateDirectory(
    meshShardDirectory);

Directory.CreateDirectory(
    blueprintShardDirectory);

var jsonOptions =
    new JsonSerializerOptions
    {
        PropertyNamingPolicy =
            JsonNamingPolicy.CamelCase,
        WriteIndented =
            false
    };

static byte FnvShard(
    string value)
{
    uint hash =
        2166136261;

    foreach (
        var item
        in Encoding.UTF8.GetBytes(
            value.ToLowerInvariant()))
    {
        hash ^=
            item;

        hash =
            unchecked(
                hash *
                16777619);
    }

    return (byte)(
        hash &
        0xff);
}

static async Task<(
    int Entries,
    long Bytes)>
WriteShardsAsync(
    string root,
    IReadOnlyDictionary<
        string,
        SortedSet<string>> source,
    string schema,
    string valueProperty,
    JsonSerializerOptions options,
    CancellationToken cancellationToken)
{
    var buckets =
        new Dictionary<
            byte,
            SortedDictionary<
                string,
                string[]>>();

    foreach (
        var pair in source)
    {
        var key =
            pair.Key
                .ToLowerInvariant();

        var shard =
            FnvShard(
                key);

        if (
            !buckets.TryGetValue(
                shard,
                out var values))
        {
            values =
                new SortedDictionary<
                    string,
                    string[]>(
                        StringComparer.Ordinal);

            buckets[
                shard] =
                values;
        }

        values[key] =
            pair.Value
                .ToArray();
    }

    long totalBytes = 0;

    foreach (
        var pair in buckets)
    {
        var path =
            Path.Combine(
                root,
                $"{pair.Key:x2}.json.gz");

        await using var file =
            new FileStream(
                path,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None);

        await using var gzip =
            new GZipStream(
                file,
                CompressionLevel.SmallestSize);

        var payload =
            new Dictionary<
                string,
                object?>
            {
                ["schema"] =
                    schema,

                ["valueProperty"] =
                    valueProperty,

                ["items"] =
                    pair.Value
            };

        await JsonSerializer
            .SerializeAsync(
                gzip,
                payload,
                options,
                cancellationToken);

        await gzip.FlushAsync(
            cancellationToken);

        totalBytes +=
            file.Length;
    }

    return (
        source.Count,
        totalBytes);
}

var meshStats =
    await WriteShardsAsync(
        meshShardDirectory,
        meshToBlueprints,
        "novasparx.asset-references.v1",
        "blueprints",
        jsonOptions,
        timeout.Token);

var blueprintStats =
    await WriteShardsAsync(
        blueprintShardDirectory,
        blueprintToMeshes,
        "novasparx.asset-references.v1",
        "meshes",
        jsonOptions,
        timeout.Token);

var manifestOutput =
    new
    {
        schema =
            "novasparx.asset-references.v1",

        builtAt =
            DateTimeOffset.UtcNow,

        fortniteVersion =
            version,

        hash =
            "fnv1a32-low-byte",

        meshToBlueprints =
            new
            {
                entries =
                    meshStats.Entries,

                bytes =
                    meshStats.Bytes,

                path =
                    "mesh/{shard}.json.gz"
            },

        blueprintToMeshes =
            new
            {
                entries =
                    blueprintStats.Entries,

                bytes =
                    blueprintStats.Bytes,

                path =
                    "blueprint/{shard}.json.gz"
            }
    };

await File.WriteAllTextAsync(
    Path.Combine(
        temporary,
        "manifest.json"),
    JsonSerializer.Serialize(
        manifestOutput,
        new JsonSerializerOptions
        {
            PropertyNamingPolicy =
                JsonNamingPolicy.CamelCase,
            WriteIndented =
                true
        }),
    timeout.Token);

if (Directory.Exists(outputDirectory))
{
    Directory.Delete(
        outputDirectory,
        recursive: true);
}

Directory.Move(
    temporary,
    outputDirectory);

Console.WriteLine(
    $"Reference index written to {outputDirectory}.");

var visualTemporary =
    visualOutputDirectory +
    ".tmp";

if (
    Directory.Exists(
        visualTemporary))
{
    Directory.Delete(
        visualTemporary,
        recursive: true);
}

Directory.CreateDirectory(
    visualTemporary);

var visualStats =
    await WriteShardsAsync(
        visualTemporary,
        meshToTextures,
        "novasparx.visual-textures.v1",
        "textures",
        jsonOptions,
        timeout.Token);

var visualManifest =
    new
    {
        schema =
            "novasparx.visual-textures.v1",

        builtAt =
            DateTimeOffset.UtcNow,

        fortniteVersion =
            version,

        hash =
            "fnv1a32-low-byte",

        entries =
            visualStats.Entries,

        bytes =
            visualStats.Bytes,

        path =
            "{shard}.json.gz",

        valueProperty =
            "textures"
    };

await File.WriteAllTextAsync(
    Path.Combine(
        visualTemporary,
        "manifest.json"),
    JsonSerializer.Serialize(
        visualManifest,
        new JsonSerializerOptions
        {
            PropertyNamingPolicy =
                JsonNamingPolicy.CamelCase,
            WriteIndented =
                true
        }),
    timeout.Token);

if (
    Directory.Exists(
        visualOutputDirectory))
{
    Directory.Delete(
        visualOutputDirectory,
        recursive: true);
}

Directory.Move(
    visualTemporary,
    visualOutputDirectory);

Console.WriteLine(
    $"VISUAL_TEXTURE_INDEX|meshes={visualStats.Entries}|bytes={visualStats.Bytes}|path={visualOutputDirectory}");

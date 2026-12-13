using System.Diagnostics.CodeAnalysis;
using System.IO.Compression;
using System.Text.Json;
using CUE4Parse.Encryption.Aes;
using CUE4Parse.FileProvider;
using CUE4Parse.UE4.Assets;
using CUE4Parse.UE4.Assets.Exports.Texture;
using CUE4Parse.UE4.Assets.Exports.SkeletalMesh;
using CUE4Parse.UE4.Assets.Exports.StaticMesh;
using CUE4Parse.UE4.Assets.Exports.Sound;
using CUE4Parse.UE4.Assets.Exports.Material;
using CUE4Parse.UE4.Assets.Exports.Material.Parameters;
using CUE4Parse.UE4.IO;
using CUE4Parse.UE4.IO.Objects;
using CUE4Parse.UE4.Objects.Core.Misc;
using CUE4Parse.UE4.Readers;
using CUE4Parse.UE4.Versions;
using CUE4Parse.UE4.VirtualFileSystem;
using CUE4Parse_Conversion.Textures;
using EpicManifestParser;
using EpicManifestParser.UE;

internal static class BrowserTextureRuntime
{
    private const int MaxManifestBytes = 64 * 1024 * 1024;
    private const int MaxMetadataBytes = 4 * 1024 * 1024;
    private const int MaxPackageIndexShardBytes = 4 * 1024 * 1024;
    private const int MaxPackageIndexExpandedBytes = 16 * 1024 * 1024;
    private const int MaxAesBytes = 2 * 1024 * 1024;
    private const int MaxMappingsBytes = 32 * 1024 * 1024;
    private const int MaxMappingsExpandedBytes = 48 * 1024 * 1024;
    private const int MaxTocBytes = 32 * 1024 * 1024;
    private const int MaxTocStructureBytes = 64 * 1024 * 1024;
    private const int MaxBlockBytes = 4 * 1024 * 1024;
    private const long MaxSparseBytes = 64L * 1024 * 1024;
    private const int DefaultPreviewSize = 1024;
    private const int MaxPreviewSize = 2048;

    [DynamicDependency(
        DynamicallyAccessedMemberTypes.PublicParameterlessConstructor,
        typeof(UTexture2D))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor, typeof(UStaticMesh))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor, typeof(USkeletalMesh))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor, typeof(USoundWave))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor, typeof(UMaterial))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor, typeof(UMaterialInstanceConstant))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor, typeof(UMaterialInstanceDynamic))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor, typeof(UMaterialInstanceTimeVarying))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor, typeof(ULandscapeMaterialInstanceConstant))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicConstructors, typeof(FMaterialInstanceBasePropertyOverrides))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicConstructors, typeof(FStaticParameterSet))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicConstructors, typeof(FStaticParameterBase))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicConstructors, typeof(FStaticSwitchParameter))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicConstructors, typeof(FStaticComponentMaskParameter))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicConstructors, typeof(FNormalParameter))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicConstructors, typeof(FStaticTerrainLayerWeightParameter))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicConstructors, typeof(FStaticMaterialLayersParameter))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicConstructors, typeof(FMaterialParameterInfo))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicConstructors, typeof(FTextureParameterValue))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicConstructors, typeof(FScalarParameterValue))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicConstructors, typeof(FVectorParameterValue))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicConstructors, typeof(FMaterialTextureInfo))]
    public static async Task RunAsync(
        string assetPath,
        string containerToc,
        string manifestUrl,
        string chunkBaseUrl,
        string mappingsApiUrl,
        string aesApiUrl,
        string packageIndexBaseUrl,
        int maxPreviewSize,
        CancellationToken cancellationToken,
        bool resolveMesh = false,
        bool resolveAudio = false,
        string? globalManifestUrl = null)
    {
        if (!OperatingSystem.IsBrowser())
            throw new PlatformNotSupportedException(
                "NovaSparx browser asset runtime requires browser-wasm.");

        var cleanPath =
            NormalizeAssetPath(
                assetPath);

        var cleanToc =
            Normalize(
                containerToc)
                .TrimStart('/');

        if (string.IsNullOrWhiteSpace(cleanPath))
            throw new ArgumentException(
                "NovaSparx browser asset runtime requires an exact asset path.",
                nameof(assetPath));

        if (!cleanPath.EndsWith(
                ".uasset",
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(
                "NovaSparx browser asset runtime accepts exact .uasset asset paths only.");
        }

        if (string.IsNullOrWhiteSpace(cleanToc) ||
            !cleanToc.EndsWith(
                ".utoc",
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(
                "NovaSparx browser asset runtime requires an exact IoStore .utoc path.");
        }

        maxPreviewSize =
            Math.Clamp(
                maxPreviewSize <= 0
                    ? DefaultPreviewSize
                    : maxPreviewSize,
                64,
                MaxPreviewSize);

        var manifestSource =
            RequireHttpUri(
                manifestUrl,
                "Fortnite manifest");

        var chunkSource =
            RequireHttpUri(
                chunkBaseUrl,
                "Fortnite BuildPatch chunk base",
                ensureTrailingSlash: true)
                .ToString();

        var mappingsSource =
            RequireHttpUri(
                mappingsApiUrl,
                "Fortnite mappings metadata");

        var aesSource =
            RequireHttpUri(
                aesApiUrl,
                "Fortnite AES metadata");

        var packageIndexSource =
            RequireHttpUri(
                packageIndexBaseUrl,
                "NovaSparx package ID index",
                ensureTrailingSlash: true);

        using var http =
            new HttpClient
            {
                Timeout =
                    TimeSpan.FromSeconds(
                        120)
            };

        var keys =
            await GetAesKeysAsync(
                http,
                aesSource,
                cancellationToken);

        if (keys.Count == 0)
            throw new InvalidDataException(
                "The live AES source returned no usable Fortnite keys.");

        var manifestBytes =
            await GetBytesAsync(
                http,
                manifestSource,
                MaxManifestBytes,
                "Fortnite BuildPatch manifest",
                cancellationToken);

        var cacheRoot =
            Path.Combine(
                Path.GetTempPath(),
                "novasparx-browser-texture-runtime");

        Directory.CreateDirectory(
            cacheRoot);

        var chunkCache =
            Path.Combine(
                cacheRoot,
                "chunks");

        var manifestCache =
            Path.Combine(
                cacheRoot,
                "manifests");

        Directory.CreateDirectory(
            chunkCache);

        Directory.CreateDirectory(
            manifestCache);

        var options =
            new ManifestParseOptions
            {
                ChunkCacheDirectory =
                    chunkCache,

                ManifestCacheDirectory =
                    manifestCache,

                ChunkBaseUrl =
                    chunkSource,

                Client =
                    http,

                CacheChunksAsIs =
                    false,

                Decompressor =
                    CUE4Parse.Compression
                        .Compression
                        .Decompressor
            };

        var manifest =
            FBuildPatchAppManifest
                .Deserialize(
                    manifestBytes,
                    options);

        var files =
            manifest.Files
                .GroupBy(
                    file =>
                        Normalize(
                            file.FileName)
                            .TrimStart('/'),
                    StringComparer.OrdinalIgnoreCase)
                .ToDictionary(
                    group =>
                        group.Key,
                    group =>
                        group.First(),
                    StringComparer.OrdinalIgnoreCase);

        FFileManifest globalTocFile;

        try
        {
            globalTocFile =
                FindToc(
                    manifest,
                    "global.utoc");
        }
        catch (InvalidDataException)
            when (!string.IsNullOrWhiteSpace(globalManifestUrl))
        {
            // Studio builds ship without global.utoc; the Live manifest of the
            // same build has it.
            var globalBytes =
                await GetBytesAsync(
                    http,
                    RequireHttpUri(
                        globalManifestUrl!,
                        "Fortnite global manifest"),
                    MaxManifestBytes,
                    "Fortnite global BuildPatch manifest",
                    cancellationToken);

            var globalManifest =
                FBuildPatchAppManifest
                    .Deserialize(
                        globalBytes,
                        options);

            globalTocFile =
                FindToc(
                    globalManifest,
                    "global.utoc");

            // global.ucas is read from the same Live manifest, so its
            // partitions have to be reachable by name as well.
            foreach (var extra in globalManifest.Files)
            {
                files.TryAdd(
                    Normalize(
                        extra.FileName)
                        .TrimStart('/'),
                    extra);
            }
        }

        var targetTocFile =
            FindToc(
                manifest,
                cleanToc);

        var versions =
            new VersionContainer(
                EGame.GAME_UE6_0,
                optionOverrides: resolveMesh
                    ? new Dictionary<string, bool> { ["StaticMesh.KeepMobileMinLODSettingOnDesktop"] = true }
                    : null);

        var targetTocStream =
            targetTocFile
                .GetStream();

        var sparseTargetToc =
            targetTocStream.Length >
            MaxTocBytes;

        var targetToc =
            sparseTargetToc
                ? await ReadTocStructureAsync(
                    targetTocStream,
                    targetTocFile.FileName,
                    versions,
                    cancellationToken)
                : await ReadFileAsync(
                    targetTocStream,
                    MaxTocBytes,
                    targetTocFile.FileName,
                    cancellationToken);

        var sparse =
            new Dictionary<
                string,
                SparseBacking>(
                    StringComparer.OrdinalIgnoreCase);

        SparseBacking BackingFor(
            string requestedPath)
        {
            var normalized =
                Normalize(
                    requestedPath)
                    .TrimStart('/');

            if (sparse.TryGetValue(
                    normalized,
                    out var existing))
            {
                return existing;
            }

            if (!files.TryGetValue(
                    normalized,
                    out var file))
            {
                throw new FileNotFoundException(
                    "The live Fortnite manifest does not contain the requested IoStore partition.",
                    normalized);
            }

            using var stream =
                file.GetStream();

            var created =
                new SparseBacking(
                    stream.Length);

            sparse.Add(
                normalized,
                created);

            return created;
        }

        FArchive OpenSparse(
            string requestedPath)
        {
            return new FStreamArchive(
                requestedPath,
                new SparseReadStream(
                    BackingFor(
                        requestedPath)),
                versions);
        }

        using var provider =
            new StreamedFileProvider(
                "Fortnite",
                versions,
                StringComparer.OrdinalIgnoreCase);

        var packageIndexShardCache =
            new Dictionary<
                string,
                Dictionary<string, string>>(
                    StringComparer.OrdinalIgnoreCase);

        async Task<(string Path, string Toc)?>
            LookupPackageLocationAsync(
                FPackageId packageId)
        {
            var key =
                packageId.id
                    .ToString("x16");

            var shard =
                key[^2..];

            if (!packageIndexShardCache.TryGetValue(
                    shard,
                    out var items))
            {
                var shardUrl =
                    new Uri(
                        packageIndexSource,
                        shard +
                        ".json.gz");

                var compressed =
                    await GetBytesAsync(
                        http,
                        shardUrl,
                        MaxPackageIndexShardBytes,
                        "NovaSparx package ID shard",
                        cancellationToken);

                var expanded =
                    await DecompressGzipBoundedAsync(
                        compressed,
                        MaxPackageIndexExpandedBytes,
                        cancellationToken);

                using var document =
                    JsonDocument.Parse(
                        expanded);

                var root =
                    document.RootElement;

                if (
                    !root.TryGetProperty(
                        "schema",
                        out var schema) ||
                    schema.GetString() !=
                        "novasparx.package-locations.v1" ||
                    !root.TryGetProperty(
                        "valueProperty",
                        out var valueProperty) ||
                    valueProperty.GetString() !=
                        "path-tab-toc" ||
                    !root.TryGetProperty(
                        "items",
                        out var values) ||
                    values.ValueKind !=
                        JsonValueKind.Object)
                {
                    throw new InvalidDataException(
                        "NovaSparx package ID shard is incompatible with this runtime.");
                }

                items =
                    new Dictionary<
                        string,
                        string>(
                            StringComparer.OrdinalIgnoreCase);

                foreach (
                    var property in
                    values.EnumerateObject())
                {
                    if (
                        property.Value.ValueKind ==
                        JsonValueKind.String)
                    {
                        var value =
                            property.Value.GetString();

                        if (!string.IsNullOrWhiteSpace(
                                value))
                        {
                            items[
                                property.Name] =
                                    value!;
                        }
                    }
                }

                packageIndexShardCache[
                    shard] =
                        items;
            }

            if (!items.TryGetValue(
                    key,
                    out var location))
            {
                return null;
            }

            var parts =
                location.Split(
                    '\t');

            if (
                parts.Length != 2)
            {
                throw new InvalidDataException(
                    $"NovaSparx package ID {key} has an invalid location record.");
            }

            var path =
                NormalizeAssetPath(
                    parts[0]);

            var toc =
                Normalize(
                    parts[1])
                    .TrimStart('/');

            if (
                path.Contains(
                    "..",
                    StringComparison.Ordinal) ||
                toc.Contains(
                    "..",
                    StringComparison.Ordinal) ||
                !path.EndsWith(
                    ".uasset",
                    StringComparison.OrdinalIgnoreCase) ||
                !toc.EndsWith(
                    ".utoc",
                    StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(
                    $"NovaSparx package ID {key} has an unsafe location.");
            }

            return (
                path,
                toc);
        }

        var externalReaders =
            new Dictionary<
                string,
                (
                    BrowserSparseIoStoreReader Reader,
                    FFileManifest TocFile,
                    FAesKey? Key
                )>(
                    StringComparer.OrdinalIgnoreCase);

        IoStoreReader targetReader;

        if (sparseTargetToc)
        {
            targetReader =
                new BrowserSparseIoStoreReader(
                    new FByteArchive(
                        targetTocFile.FileName,
                        targetToc,
                        versions),
                    OpenSparse,
                    EIoStoreTocReadOptions.Default);
        }
        else
        {
            provider.RegisterVfs(
                new FByteArchive(
                    targetTocFile.FileName,
                    targetToc,
                    versions),
                null,
                OpenSparse);

            targetReader =
                provider.GetArchive(
                    Path.GetFileName(
                        targetTocFile.FileName),
                    StringComparison.OrdinalIgnoreCase)
                as IoStoreReader
                ?? throw new InvalidDataException(
                    "The target IoStore reader was not registered.");
        }

        targetReader.CustomEncryption =
            BrowserIoStoreDecrypt;

        var targetKey =
            FindKey(
                targetReader,
                keys);

        if (targetReader.IsEncrypted &&
            targetKey is null)
        {
            throw new InvalidDataException(
                $"No live AES key matched target container GUID {targetReader.EncryptionKeyGuid}.");
        }

        async Task<FIoStoreEntry?>
            EnsurePackageEntryAsync(
                FPackageId packageId)
        {
            if (
                provider.Files.ById.TryGetValue(
                    packageId,
                    out var existing) &&
                existing is FIoStoreEntry
                    existingEntry)
            {
                return existingEntry;
            }

            var targetCandidate =
                ResolvePackageEntryById(
                    provider,
                    targetReader,
                    packageId);

            if (targetCandidate is not null)
            {
                return targetCandidate;
            }

            var location =
                await LookupPackageLocationAsync(
                    packageId);

            if (location is null)
            {
                return null;
            }

            var cleanDependencyToc =
                Normalize(
                    location.Value.Toc)
                    .TrimStart('/');

            if (
                cleanDependencyToc.Equals(
                    Normalize(
                        targetTocFile.FileName)
                        .TrimStart('/'),
                    StringComparison.OrdinalIgnoreCase))
            {
                return ResolvePackageEntryById(
                    provider,
                    targetReader,
                    packageId);
            }

            if (!externalReaders.TryGetValue(
                    cleanDependencyToc,
                    out var external))
            {
                // Studio meshes can depend on Live containers (and the reverse).
                // This manifest does not have those, so the import stays
                // unresolved instead of failing the whole preview.
                FFileManifest tocFile;
                try
                {
                    tocFile =
                        FindToc(
                            manifest,
                            cleanDependencyToc);
                }
                catch (InvalidDataException)
                {
                    return null;
                }

                var tocStream =
                    tocFile.GetStream();

                // External dependency containers are always opened in sparse
                // mode. We only need exact package chunks + ContainerHeader;
                // copying directory indexes or signatures wastes tens of MiB
                // on physical mobile browsers.
                var tocBytes =
                    await ReadTocStructureAsync(
                        tocStream,
                        tocFile.FileName,
                        versions,
                        cancellationToken);

                var reader =
                    new BrowserSparseIoStoreReader(
                        new FByteArchive(
                            tocFile.FileName,
                            tocBytes,
                            versions),
                        OpenSparse,
                        EIoStoreTocReadOptions.Default);

                reader.CustomEncryption =
                    BrowserIoStoreDecrypt;

                var key =
                    FindKey(
                        reader,
                        keys);

                if (
                    reader.IsEncrypted &&
                    key is null)
                {
                    throw new InvalidDataException(
                        $"No live AES key matched dependency container GUID {reader.EncryptionKeyGuid} ({tocFile.FileName}).");
                }

                reader.AesKey =
                    key;

                external = (
                    reader,
                    tocFile,
                    key);

                externalReaders[
                    cleanDependencyToc] =
                        external;
            }

            var entryIndex =
                FindPackageEntryIndex(
                    external.Reader,
                    packageId);

            if (entryIndex < 0)
            {
                throw new InvalidDataException(
                    $"Package {packageId.id:x16} is indexed in {cleanDependencyToc} but its export chunk is absent from that TOC.");
            }

            var entry =
                new FIoStoreEntry(
                    external.Reader,
                    location.Value.Path,
                    checked(
                        (uint)entryIndex));

            var chunks =
                new List<FIoChunkId>
                {
                    entry.ChunkId,
                    new FIoChunkId(
                        external.Reader
                            .TocResource
                            .Header
                            .ContainerId
                            .Id,
                        0,
                        EIoChunkType5
                            .ContainerHeader)
                };

            await WarmChunksAsync(
                external.Reader,
                external.TocFile.FileName,
                chunks,
                files,
                BackingFor,
                external.Key,
                cancellationToken);

            external.Reader
                .InitializePreparedContainerHeader();

            provider.Files.AddFiles(
                new Dictionary<
                    string,
                    CUE4Parse.FileProvider.Objects.GameFile>(
                        StringComparer.OrdinalIgnoreCase)
                {
                    [location.Value.Path] =
                        entry
                });

            return entry;
        }

        FIoStoreEntry targetEntry;
        string canonicalPath;

        if (sparseTargetToc)
        {
            targetReader.AesKey =
                targetKey;

            targetEntry =
                ResolvePackageEntry(
                    targetReader,
                    cleanPath);

            canonicalPath =
                cleanPath;

            provider.Files.AddFiles(
                new Dictionary<
                    string,
                    CUE4Parse.FileProvider.Objects.GameFile>(
                        StringComparer.OrdinalIgnoreCase)
                {
                    [canonicalPath] =
                        targetEntry
                });
        }
        else
        {
            if (targetReader.IsEncrypted)
            {
                var mounted =
                    await provider
                        .SubmitKeyAsync(
                            targetReader
                                .EncryptionKeyGuid,
                            targetKey!);

                if (mounted < 1)
                {
                    throw new InvalidDataException(
                        "The target IoStore directory index did not mount.");
                }
            }
            else
            {
                var mounted =
                    await provider
                        .MountAsync();

                if (mounted < 1)
                {
                    throw new InvalidDataException(
                        "The target IoStore directory index did not mount.");
                }
            }

            cancellationToken
                .ThrowIfCancellationRequested();

            var targetMatches =
                provider.Files.Values
                    .OfType<FIoStoreEntry>()
                    .Where(
                        file =>
                            file.IsPackageData &&
                            ReferenceEquals(
                                file.IoStoreReader,
                                targetReader) &&
                            NormalizeAssetPath(
                                    file.Path)
                                .Equals(
                                    cleanPath,
                                    StringComparison.OrdinalIgnoreCase))
                    .ToArray();

            if (targetMatches.Length != 1)
            {
                throw new InvalidDataException(
                    $"Expected exactly one package-data IoStore entry for {cleanPath} in {targetReader.Name}; found {targetMatches.Length}.");
            }

            targetEntry =
                targetMatches[0];

            canonicalPath =
                NormalizeAssetPath(
                    targetEntry.Path);

            var deterministicEntry =
                ResolvePackageEntry(
                    targetReader,
                    cleanPath);

            if (deterministicEntry.ChunkId !=
                targetEntry.ChunkId)
            {
                throw new InvalidDataException(
                    "Deterministic package-ID resolution disagrees with the mounted IoStore directory.");
            }
        }

        var targetChunkIds =
            targetReader.TocResource
                .ChunkIds
                .Where(
                    chunk =>
                        chunk.ChunkId ==
                        targetEntry
                            .ChunkId
                            .ChunkId)
                .ToList();

        if (resolveAudio)
        {
            var payloadFiles =
                new Dictionary<
                    string,
                    CUE4Parse.FileProvider.Objects.GameFile>(
                        StringComparer.OrdinalIgnoreCase);

            var packageStem =
                Path.ChangeExtension(
                    canonicalPath,
                    null) ??
                canonicalPath;

            for (
                var chunkIndex = 0;
                chunkIndex <
                    targetReader
                        .TocResource
                        .ChunkIds
                        .Length;
                chunkIndex++)
            {
                var chunk =
                    targetReader
                        .TocResource
                        .ChunkIds[
                            chunkIndex];

                if (
                    chunk.ChunkId !=
                        targetEntry
                            .ChunkId
                            .ChunkId)
                {
                    continue;
                }

                var chunkType =
                    (EIoChunkType5)
                        chunk.ChunkType;

                if (
                    chunkType is not
                        EIoChunkType5.BulkData and not
                        EIoChunkType5.OptionalBulkData and not
                        EIoChunkType5.MemoryMappedBulkData)
                {
                    continue;
                }

                // FIoChunkId stores the 16-bit chunk index in network order.
                // Bulk-data cooked indices are serialized in host order and
                // use .NNN payload suffixes when non-default.
                var cookedIndex =
                    (ushort)(
                        (
                            chunk._chunkIndex >>
                            8
                        ) |
                        (
                            chunk._chunkIndex <<
                            8
                        ));

                string payloadPath;

                if (
                    chunkType ==
                    EIoChunkType5
                        .BulkData)
                {
                    payloadPath =
                        cookedIndex == 0
                            ? packageStem +
                              ".ubulk"
                            : packageStem +
                              "." +
                              cookedIndex
                                  .ToString(
                                      "D3") +
                              ".ubulk";
                }
                else if (
                    chunkType ==
                    EIoChunkType5
                        .OptionalBulkData)
                {
                    payloadPath =
                        cookedIndex == 0
                            ? packageStem +
                              ".uptnl"
                            : packageStem +
                              "." +
                              cookedIndex
                                  .ToString(
                                      "D3") +
                              ".uptnl";
                }
                else
                {
                    payloadPath =
                        cookedIndex == 0
                            ? packageStem +
                              ".m.ubulk"
                            : packageStem +
                              "." +
                              cookedIndex
                                  .ToString(
                                      "D3") +
                              ".mubulk";
                }

                if (
                    provider.Files
                        .ContainsKey(
                            payloadPath))
                {
                    continue;
                }

                payloadFiles[
                    payloadPath] =
                        new FIoStoreEntry(
                            targetReader,
                            payloadPath,
                            checked(
                                (uint)
                                chunkIndex));
            }

            if (
                payloadFiles.Count >
                0)
            {
                provider.Files
                    .AddFiles(
                        payloadFiles);
            }
        }

        targetChunkIds.Add(
            new FIoChunkId(
                targetReader
                    .TocResource
                    .Header
                    .ContainerId
                    .Id,
                0,
                EIoChunkType5
                    .ContainerHeader));

        await WarmChunksAsync(
            targetReader,
            targetTocFile.FileName,
            targetChunkIds,
            files,
            BackingFor,
            targetKey,
            cancellationToken);

        if (
            targetReader is
                BrowserSparseIoStoreReader
                    sparseReader)
        {
            sparseReader
                .InitializePreparedContainerHeader();
        }

        // The global TOC is unrelated to target-container structure. Keep it
        // out of memory until the potentially-large target TOC has already
        // been parsed into its reader.
        var globalToc =
            await ReadFileAsync(
                globalTocFile
                    .GetStream(),
                MaxTocBytes,
                "global.utoc",
                cancellationToken);

        provider.RegisterVfs(
            new FByteArchive(
                globalTocFile.FileName,
                globalToc,
                versions),
            null,
            OpenSparse);

        var globalReader =
            provider.GetArchive(
                Path.GetFileName(
                    globalTocFile.FileName),
                StringComparison.OrdinalIgnoreCase)
            as IoStoreReader
            ?? throw new InvalidDataException(
                "The global IoStore reader was not registered.");

        globalReader.CustomEncryption =
            BrowserIoStoreDecrypt;

        var globalKey =
            FindKey(
                globalReader,
                keys);

        await WarmChunksAsync(
            globalReader,
            globalTocFile.FileName,
            [
                new FIoChunkId(
                    0,
                    0,
                    EIoChunkType5
                        .ScriptObjects)
            ],
            files,
            BackingFor,
            globalKey,
            cancellationToken);

        if (globalReader.IsEncrypted &&
            globalKey is not null)
        {
            await provider
                .SubmitKeyAsync(
                    globalReader
                        .EncryptionKeyGuid,
                    globalKey);
        }

        await provider
            .MountAsync();

        if (provider.GlobalData is null)
            throw new InvalidDataException(
                "The live global ScriptObjects chunk did not mount.");

        // Mappings are large (tens of MiB) and are not needed while the
        // IoStore TOC is being parsed or its sparse chunks are being warmed.
        // Loading them before ReadTocStructureAsync caused physical mobile
        // browsers to hit their WASM memory ceiling on large containers.
        var mappingBytes =
            await GetMappingsBytesAsync(
                http,
                mappingsSource,
                cancellationToken);

        provider.MappingsContainer =
            new BrowserMemoryMappings(
                mappingBytes);

        if (resolveAudio)
        {
            ObjectTypeRegistry.RegisterClass(
                "SoundWave",
                typeof(USoundWave));

            if (Activator.CreateInstance(
                    typeof(USoundWave))
                is not USoundWave)
            {
                throw new InvalidOperationException(
                    "SoundWave constructor is unavailable after browser trimming.");
            }
        }

        if (resolveMesh)
        {
            ObjectTypeRegistry.RegisterClass(
                "StaticMesh",
                typeof(UStaticMesh));

            ObjectTypeRegistry.RegisterClass(
                "SkeletalMesh",
                typeof(USkeletalMesh));

            ObjectTypeRegistry.RegisterClass(
                "MaterialInstanceConstant",
                typeof(UMaterialInstanceConstant));

            if (Activator.CreateInstance(
                    typeof(UMaterialInstanceConstant))
                is not UMaterialInstanceConstant)
            {
                throw new InvalidOperationException(
                    "MaterialInstanceConstant constructor is unavailable after browser trimming.");
            }
        }

        ObjectTypeRegistry.RegisterClass(
            "Texture2D",
            typeof(UTexture2D));

        if (Activator.CreateInstance(
                typeof(UTexture2D))
            is not UTexture2D)
        {
            throw new InvalidOperationException(
                "Texture2D constructor is unavailable after browser trimming.");
        }

        CUE4Parse.Globals
            .FatalObjectSerializationErrors =
            true;

        TextureDecoder
            .UseAssetRipperTextureDecoder =
            true;

        cancellationToken
            .ThrowIfCancellationRequested();

        var objectName =
            Path.GetFileNameWithoutExtension(
                canonicalPath);

        var rootObject =
            provider
                .LoadPackage(
                    targetEntry)
                .GetExport(
                    objectName,
                    StringComparison.OrdinalIgnoreCase);

        if (resolveAudio)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (rootObject is not USoundWave sound)
            {
                throw new InvalidDataException(
                    $"Expected SoundWave, received {rootObject.ExportType}.");
            }

            if (
                String.Equals(
                    rootObject.ExportType,
                    "MetaSoundSource",
                    StringComparison.OrdinalIgnoreCase) ||
                rootObject.GetType().Name.Contains(
                    "MetaSoundSource",
                    StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(
                    "MetaSoundSource is a procedural template and does not contain a directly playable encoded SoundWave. Resolve a linked WaveAsset/SoundWave instead.");
            }

            BrowserAudioOutput.Emit(
                sound,
                canonicalPath,
                cancellationToken);

            return;
        }

        if (resolveMesh)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var meshMaterials = rootObject switch
            {
                UStaticMesh staticMesh => staticMesh.Materials,
                USkeletalMesh skeletalMesh => skeletalMesh.Materials,
                _ => throw new InvalidDataException($"Expected a mesh, received {rootObject.ExportType}")
            };

            if (rootObject.Owner is not IoPackage meshPackage)
                throw new InvalidDataException("StaticMesh owner is not an IoStore package.");

            var containerHeader =
                targetReader.ContainerHeader
                ?? throw new InvalidDataException("Target IoStore container header is unavailable.");

            var targetPackageId =
                targetEntry
                    .ChunkId
                    .AsPackageId();

            var storeEntryIndex =
                Array.IndexOf(
                    containerHeader.PackageIds,
                    targetPackageId);

            if (storeEntryIndex < 0 ||
                storeEntryIndex >= containerHeader.StoreEntries.Length)
            {
                throw new InvalidDataException(
                    "StaticMesh package store entry is unavailable.");
            }

            var importedPackageIds =
                containerHeader
                    .StoreEntries[storeEntryIndex]
                    .ImportedPackages;

            var materialChunkIds =
                new HashSet<FIoChunkId>();

            foreach (var material in meshMaterials)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (material is null ||
                    material.IsNull ||
                    !material.IsImport)
                {
                    continue;
                }

                if (!ReferenceEquals(
                        material.Owner,
                        meshPackage))
                {
                    throw new InvalidDataException(
                        "StaticMesh material reference owner does not match the Mesh package.");
                }

                var importMapIndex =
                    -material.Index - 1;

                if (importMapIndex < 0 ||
                    importMapIndex >= meshPackage.ImportMap.Length)
                {
                    throw new InvalidDataException(
                        "StaticMesh material import index is outside the package import map.");
                }

                var objectIndex =
                    meshPackage
                        .ImportMap[importMapIndex];

                if (!objectIndex.IsPackageImport)
                {
                    continue;
                }

                var packageImport =
                    objectIndex
                        .AsPackageImportRef;

                if (packageImport.ImportedPackageIndex >=
                    importedPackageIds.Length)
                {
                    throw new InvalidDataException(
                        "StaticMesh material imported-package index is outside the package store entry.");
                }

                var importedPackageId =
                    importedPackageIds[
                        packageImport
                            .ImportedPackageIndex];

                var importedEntry =
                    await EnsurePackageEntryAsync(
                        importedPackageId)
                    ?? throw new InvalidDataException(
                        $"StaticMesh material package {importedPackageId.id:x16} is absent from the NovaSparx package index.");

                if (
                    ReferenceEquals(
                        importedEntry.IoStoreReader,
                        targetReader))
                {
                    materialChunkIds.Add(
                        importedEntry.ChunkId);
                }
            }

            if (materialChunkIds.Count > 0)
            {
                await WarmChunksAsync(
                    targetReader,
                    targetTocFile.FileName,
                    materialChunkIds,
                    files,
                    BackingFor,
                    targetKey,
                    cancellationToken);
            }

            bool TryResolveImportedPackageId(
                CUE4Parse.UE4.Objects.UObject.FPackageIndex reference,
                out FPackageId importedPackageId)
            {
                importedPackageId = default;

                if (
                    !reference.IsImport ||
                    reference.Owner is not IoPackage ownerPackage)
                {
                    return false;
                }

                var importMapIndex =
                    -reference.Index -
                    1;

                if (
                    importMapIndex < 0 ||
                    importMapIndex >=
                        ownerPackage.ImportMap.Length)
                {
                    return false;
                }

                var objectIndex =
                    ownerPackage.ImportMap[
                        importMapIndex];

                if (!objectIndex.IsPackageImport)
                    return false;

                var ownerPackageId =
                    FPackageId.FromName(
                        ownerPackage.Name);

                if (
                    !provider.Files.ById.TryGetValue(
                        ownerPackageId,
                        out var ownerFile) ||
                    ownerFile is not
                        FIoStoreEntry ownerEntry)
                {
                    return false;
                }

                var ownerReader =
                    ownerEntry.IoStoreReader;

                var ownerContainerHeader =
                    ownerReader.ContainerHeader;

                if (ownerContainerHeader is null)
                    return false;

                CUE4Parse.UE4.IO.Objects.FFilePackageStoreEntry?
                    ownerStoreEntry =
                        null;

                var ownerStoreIndex =
                    Array.IndexOf(
                        ownerContainerHeader.PackageIds,
                        ownerPackageId);

                if (
                    ownerStoreIndex >= 0 &&
                    ownerStoreIndex <
                        ownerContainerHeader.StoreEntries.Length)
                {
                    ownerStoreEntry =
                        ownerContainerHeader.StoreEntries[
                            ownerStoreIndex];
                }
                else
                {
                    var optionalStoreIndex =
                        Array.IndexOf(
                            ownerContainerHeader.OptionalSegmentPackageIds,
                            ownerPackageId);

                    if (
                        optionalStoreIndex >= 0 &&
                        optionalStoreIndex <
                            ownerContainerHeader.OptionalSegmentStoreEntries.Length)
                    {
                        ownerStoreEntry =
                            ownerContainerHeader.OptionalSegmentStoreEntries[
                                optionalStoreIndex];
                    }
                }

                if (ownerStoreEntry is null)
                    return false;

                var packageImport =
                    objectIndex
                        .AsPackageImportRef;

                var ownerImports =
                    ownerStoreEntry
                        .ImportedPackages;

                if (
                    packageImport.ImportedPackageIndex >=
                    ownerImports.Length)
                {
                    return false;
                }

                importedPackageId =
                    ownerImports[
                        packageImport
                            .ImportedPackageIndex];

                return true;
            }

            string? ResolveReferencePackageId(
                CUE4Parse.UE4.Objects.UObject.FPackageIndex reference)
            {
                return TryResolveImportedPackageId(
                    reference,
                    out var importedPackageId)
                    ? importedPackageId.id.ToString("x16")
                    : null;
            }

            string? ResolveReferencePath(
                CUE4Parse.UE4.Objects.UObject.FPackageIndex reference)
            {
                var direct =
                    reference.ResolvedObject
                        ?.GetPathName() ??
                    string.Empty;

                if (!string.IsNullOrWhiteSpace(
                        direct))
                {
                    return direct;
                }

                if (
                    !TryResolveImportedPackageId(
                        reference,
                        out var importedPackageId))
                {
                    return null;
                }

                if (
                    !provider.Files.ById.TryGetValue(
                        importedPackageId,
                        out var importedFile) ||
                    importedFile is not
                        FIoStoreEntry importedEntry ||
                    importedEntry.Path.StartsWith(
                        "NonIndexed/",
                        StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }

                var resolved =
                    NormalizeAssetPath(
                        importedEntry.Path);

                return string.IsNullOrWhiteSpace(
                    resolved)
                    ? null
                    : resolved;
            }

            if (rootObject is USkeletalMesh skinned)
            {
                BrowserMeshOutput.Emit(
                    skinned,
                    canonicalPath,
                    cancellationToken,
                    ResolveReferencePath,
                    ResolveReferencePackageId);
            }
            else
            {
                BrowserMeshOutput.Emit(
                    (UStaticMesh)rootObject,
                    canonicalPath,
                    cancellationToken,
                    ResolveReferencePath,
                    ResolveReferencePackageId);
            }
            return;
        }

        if (rootObject is not UTexture2D texture)
        {
            throw new InvalidDataException(
                $"The exact package root is {rootObject.GetType().Name}, export type {rootObject.ExportType}; expected UTexture2D for texture mode.");
        }

        var mipIndex =
            SelectPreviewMip(
                texture,
                maxPreviewSize);

        if (mipIndex < 0)
            throw new InvalidDataException(
                "The Texture has no browser-safe mip payload.");

        var mip =
            texture.GetMip(
                mipIndex)
            ?? throw new InvalidDataException(
                "The selected Texture mip payload is unavailable.");

        var pixelCount =
            (long)mip.SizeX *
            mip.SizeY;

        if (mip.SizeX <= 0 ||
            mip.SizeY <= 0 ||
            pixelCount <= 0 ||
            pixelCount >
                (long)MaxPreviewSize *
                MaxPreviewSize)
        {
            throw new InvalidDataException(
                "The selected Texture mip exceeds the browser pixel budget.");
        }

        var decoded =
            texture.DecodeMip(mipIndex, new CUE4Parse_Conversion.Options.ExportOptions())
            ?? throw new InvalidDataException(
                "The browser Texture decoder produced no pixels.");

        cancellationToken
            .ThrowIfCancellationRequested();

        var rgba =
            ToRgba(
                decoded.PixelFormat,
                decoded.Data,
                decoded.Width,
                decoded.Height);

        if (rgba.Length !=
            checked(
                decoded.Width *
                decoded.Height *
                4))
        {
            throw new InvalidDataException(
                "The decoded Texture does not contain a complete RGBA frame.");
        }

        var sparseBytes =
            sparse.Values
                .Sum(
                    backing =>
                        backing.StoredBytes);

        if (sparseBytes <= 0 ||
            sparseBytes >
                MaxSparseBytes)
        {
            throw new InvalidDataException(
                $"The sparse IoStore working set is outside the browser memory budget: {sparseBytes} bytes.");
        }

        Console.WriteLine(
            $"RUNTIME_TEXTURE_BROWSER_OK|{canonicalPath}|{targetReader.Name}|{texture.Format}|{mipIndex}|{decoded.Width}x{decoded.Height}|sparse={sparseBytes}");

        TexturePackageProbe.Render(
            decoded.Width,
            decoded.Height,
            Convert.ToBase64String(
                rgba),
            canonicalPath);
    }

    private static int SelectPreviewMip(
        UTexture2D texture,
        int maxPreviewSize)
    {
        for (
            var index = 0;
            index <
                texture.PlatformData
                    .Mips
                    .Length;
            index++)
        {
            var raw =
                texture.PlatformData
                    .Mips[
                        index];

            if (raw.SizeX <= 0 ||
                raw.SizeY <= 0 ||
                raw.SizeX >
                    maxPreviewSize ||
                raw.SizeY >
                    maxPreviewSize)
            {
                continue;
            }

            var mip =
                texture.GetMip(
                    index);

            if (mip is not null)
                return index;
        }

        return -1;
    }

    private static byte[] ToRgba(
        EPixelFormat pixelFormat,
        byte[] data,
        int width,
        int height)
    {
        var expected =
            checked(
                width *
                height *
                4);

        if (data.Length != expected)
        {
            throw new NotSupportedException(
                $"Decoded pixel format {pixelFormat} is not a 4-byte browser frame.");
        }

        if (pixelFormat ==
            EPixelFormat
                .PF_R8G8B8A8)
        {
            return data;
        }

        if (pixelFormat ==
            EPixelFormat
                .PF_B8G8R8A8)
        {
            var rgba =
                data.ToArray();

            for (
                var offset = 0;
                offset <
                    rgba.Length;
                offset += 4)
            {
                (
                    rgba[offset],
                    rgba[
                        offset +
                        2]
                ) =
                (
                    rgba[
                        offset +
                        2],
                    rgba[offset]
                );
            }

            return rgba;
        }

        throw new NotSupportedException(
            $"Decoded browser Texture format {pixelFormat} is not supported yet.");
    }

    private static async Task WarmChunksAsync(
        IoStoreReader reader,
        string tocPath,
        IEnumerable<FIoChunkId> chunkIds,
        IReadOnlyDictionary<
            string,
            FFileManifest> files,
        Func<
            string,
            SparseBacking> backingFor,
        FAesKey? key,
        CancellationToken cancellationToken)
    {
        var blockSize =
            reader.TocResource
                .Header
                .CompressionBlockSize;

        if (blockSize == 0)
            throw new InvalidDataException(
                "IoStore compression block size is zero.");

        var warmed =
            new HashSet<int>();

        foreach (
            var chunkId in
                chunkIds
                    .GroupBy(
                        chunk => (
                            chunk.ChunkId,
                            chunk._chunkIndex,
                            chunk.ChunkType))
                    .Select(
                        group =>
                            group.First()))
        {
            cancellationToken
                .ThrowIfCancellationRequested();

            if (!reader.TryResolve(
                    chunkId,
                    out var offsetLength))
            {
                throw new KeyNotFoundException(
                    $"IoStore chunk {chunkId} was not found in {reader.Name}.");
            }

            var offset =
                (ulong)
                offsetLength.Offset;

            var length =
                (ulong)
                offsetLength.Length;

            if (length == 0)
                continue;

            var firstBlock =
                checked(
                    (int)(
                        offset /
                        blockSize));

            var lastBlock =
                checked(
                    (int)(
                        (
                            offset +
                            length -
                            1
                        ) /
                        blockSize));

            for (
                var blockIndex =
                    firstBlock;
                blockIndex <=
                    lastBlock;
                blockIndex++)
            {
                if (!warmed.Add(
                        blockIndex))
                {
                    continue;
                }

                ref var block =
                    ref reader
                        .TocResource
                        .CompressionBlocks[
                            blockIndex];

                var compressedSize =
                    checked(
                        (int)
                        block
                            .CompressedSize);

                var rawSize =
                    Align16(
                        compressedSize);

                if (rawSize <= 0 ||
                    rawSize >
                        MaxBlockBytes)
                {
                    throw new InvalidDataException(
                        $"IoStore block {blockIndex} exceeds the browser block budget.");
                }

                var partitionSize =
                    reader.TocResource
                        .Header
                        .PartitionSize;

                if (partitionSize == 0)
                    throw new InvalidDataException(
                        "IoStore partition size is zero.");

                var absoluteOffset =
                    (ulong)
                    block.Offset;

                var partitionIndex =
                    checked(
                        (int)(
                            absoluteOffset /
                            partitionSize));

                var partitionOffset =
                    checked(
                        (long)(
                            absoluteOffset %
                            partitionSize));

                var partitionPath =
                    PartitionPath(
                        tocPath,
                        partitionIndex);

                var normalized =
                    Normalize(
                        partitionPath)
                        .TrimStart('/');

                if (!files.TryGetValue(
                        normalized,
                        out var partition))
                {
                    throw new FileNotFoundException(
                        "The live manifest does not contain the required IoStore UCAS partition.",
                        normalized);
                }

                var backing =
                    backingFor(
                        normalized);

                if (backing.Contains(
                        partitionOffset,
                        rawSize))
                {
                    continue;
                }

                await using var source =
                    partition
                        .GetStream();

                var encrypted =
                    new byte[
                        rawSize];

                var read =
                    await source
                        .ReadAtAsync(
                            partitionOffset,
                            encrypted,
                            0,
                            encrypted.Length,
                            cancellationToken);

                if (read !=
                    encrypted.Length)
                {
                    throw new EndOfStreamException(
                        $"Live UCAS block read {read} of {encrypted.Length} bytes.");
                }

                byte[] plain;

                if (reader.IsEncrypted)
                {
                    if (
                        reader.TocResource
                            .EncryptionMethod !=
                        EIoEncryptionMethod
                            .AES_CTR)
                    {
                        throw new NotSupportedException(
                            $"Browser IoStore supports AES-CTR only; got {reader.TocResource.EncryptionMethod}.");
                    }

                    if (key is null)
                    {
                        throw new InvalidDataException(
                            $"No live AES key matched encrypted reader {reader.Name}.");
                    }

                    plain =
                        BrowserAesCtr
                            .Transform(
                                encrypted,
                                key.Key,
                                reader.TocResource
                                    .EncryptionIVs[
                                        blockIndex]
                                    .Bytes,
                                cancellationToken);
                }
                else
                {
                    plain =
                        encrypted;
                }

                backing.Add(
                    partitionOffset,
                    plain);

                if (
                    backing.StoredBytes >
                    MaxSparseBytes)
                {
                    throw new InvalidDataException(
                        "The browser sparse UCAS budget was exceeded.");
                }
            }
        }
    }

    private static byte[] BrowserIoStoreDecrypt(
        byte[] bytes,
        int beginOffset,
        int count,
        bool isIndex,
        IAesVfsReader reader)
    {
        return BrowserIoStoreDecrypt(
            bytes,
            beginOffset,
            count,
            isIndex,
            reader,
            null);
    }

    private static byte[] BrowserIoStoreDecrypt(
        byte[] bytes,
        int beginOffset,
        int count,
        bool isIndex,
        IAesVfsReader reader,
        object? customData)
    {
        ArgumentNullException
            .ThrowIfNull(
                bytes);

        if (
            beginOffset < 0 ||
            count < 0 ||
            beginOffset >
                bytes.Length -
                count)
        {
            throw new ArgumentOutOfRangeException(
                nameof(count));
        }

        if (!isIndex)
        {
            return beginOffset == 0 &&
                   count ==
                   bytes.Length
                ? bytes
                : bytes.AsSpan(
                        beginOffset,
                        count)
                    .ToArray();
        }

        if (
            reader is not
                IoStoreReader io ||
            io.TocResource
                .EncryptionMethod !=
            EIoEncryptionMethod
                .AES_CTR)
        {
            throw new NotSupportedException(
                "Browser IoStore index decryption supports AES-CTR only.");
        }

        var aes =
            reader.AesKey
            ?? throw new InvalidDataException(
                "Browser IoStore index decryption has no active AES key.");

        return BrowserAesCtr
            .Transform(
                bytes.AsSpan(
                        beginOffset,
                        count)
                    .ToArray(),
                aes.Key,
                io.TocResource
                    .EncryptionIVs[^1]
                    .Bytes);
    }

    private static async Task<
        IReadOnlyList<
            KeyValuePair<
                CUE4Parse.UE4.Objects.Core.Misc.FGuid,
                FAesKey>>>
        GetAesKeysAsync(
            HttpClient client,
            Uri endpoint,
            CancellationToken cancellationToken)
    {
        var bytes =
            await GetBytesAsync(
                client,
                endpoint,
                MaxAesBytes,
                "Fortnite AES metadata",
                cancellationToken);

        using var document =
            JsonDocument.Parse(
                bytes);

        var result =
            new Dictionary<
                CUE4Parse.UE4.Objects.Core.Misc.FGuid,
                FAesKey>();

        var main =
            FindMainAesKey(
                document.RootElement);

        if (main is not null)
        {
            result[
                new CUE4Parse.UE4.Objects.Core.Misc.FGuid()] =
                new FAesKey(
                    main);
        }

        Walk(
            document.RootElement,
            element =>
            {
                if (element.ValueKind !=
                    JsonValueKind.Object)
                {
                    return;
                }

                string? key =
                    null;

                string? guid =
                    null;

                foreach (
                    var property in
                    element
                        .EnumerateObject())
                {
                    if (
                        property.Value
                            .ValueKind !=
                        JsonValueKind.String)
                    {
                        continue;
                    }

                    var name =
                        property.Name
                            .ToLowerInvariant();

                    var value =
                        property.Value
                            .GetString()
                            ?.Trim();

                    if (string.IsNullOrWhiteSpace(
                            value))
                    {
                        continue;
                    }

                    if (
                        (
                            name.Contains(
                                "key") ||
                            name.Contains(
                                "aes")
                        ) &&
                        LooksLikeAes(
                            value))
                    {
                        key ??=
                            NormalizeAes(
                                value);
                    }

                    if (
                        name.Contains(
                            "guid") &&
                        LooksLikeGuid(
                            value))
                    {
                        guid ??=
                            NormalizeGuid(
                                value);
                    }
                }

                if (
                    key is null ||
                    guid is null)
                {
                    return;
                }

                try
                {
                    result[
                        new CUE4Parse.UE4.Objects.Core.Misc.FGuid(
                            guid)] =
                        new FAesKey(
                            key);
                }
                catch
                {
                }
            });

        return result
            .ToArray();
    }

    private static string? FindMainAesKey(
        JsonElement root)
    {
        string? found =
            null;

        Walk(
            root,
            element =>
            {
                if (
                    found is not null ||
                    element.ValueKind !=
                        JsonValueKind.Object)
                {
                    return;
                }

                foreach (
                    var property in
                    element
                        .EnumerateObject())
                {
                    if (
                        property.Value
                            .ValueKind !=
                        JsonValueKind.String)
                    {
                        continue;
                    }

                    var name =
                        property.Name
                            .ToLowerInvariant();

                    var value =
                        property.Value
                            .GetString()
                            ?.Trim() ??
                        string.Empty;

                    if (!LooksLikeAes(
                            value))
                    {
                        continue;
                    }

                    if (
                        name is
                            "mainkey" or
                            "main_key" or
                            "mainaes" or
                            "mainaeskey" ||
                        (
                            name.Contains(
                                "main") &&
                            name.Contains(
                                "key")
                        ))
                    {
                        found =
                            NormalizeAes(
                                value);

                        return;
                    }
                }
            });

        return found;
    }

    private static FAesKey? FindKey(
        IoStoreReader reader,
        IReadOnlyList<
            KeyValuePair<
                CUE4Parse.UE4.Objects.Core.Misc.FGuid,
                FAesKey>> keys)
    {
        if (!reader.IsEncrypted)
            return null;

        foreach (var pair in keys)
        {
            if (
                pair.Key ==
                reader
                    .EncryptionKeyGuid)
            {
                return pair.Value;
            }
        }

        return null;
    }

    private static async Task<byte[]>
        GetMappingsBytesAsync(
            HttpClient client,
            Uri endpoint,
            CancellationToken cancellationToken)
    {
        if (
            endpoint.AbsolutePath
                .Contains(
                    "usmap",
                    StringComparison.OrdinalIgnoreCase))
        {
            return await DownloadMappingsAsync(
                client,
                endpoint,
                cancellationToken);
        }

        var metadata =
            await GetBytesAsync(
                client,
                endpoint,
                MaxMetadataBytes,
                "Fortnite mappings metadata",
                cancellationToken);

        using var document =
            JsonDocument.Parse(
                metadata);

        var urls =
            FindUrls(
                    document.RootElement)
                .Where(
                    url =>
                        url.Contains(
                            "usmap",
                            StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(
                    ScoreMappingUrl)
                .ToArray();

        Exception? lastError =
            null;

        foreach (var url in urls)
        {
            try
            {
                return await DownloadMappingsAsync(
                    client,
                    RequireHttpUri(
                        url,
                        "Fortnite mappings file"),
                    cancellationToken);
            }
            catch (
                OperationCanceledException)
                when (
                    cancellationToken
                        .IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastError =
                    ex;
            }
        }

        throw new InvalidOperationException(
            "No browser-compatible Fortnite mappings file was available.",
            lastError);
    }

    private static async Task<byte[]>
        DownloadMappingsAsync(
            HttpClient client,
            Uri endpoint,
            CancellationToken cancellationToken)
    {
        var bytes =
            await GetBytesAsync(
                client,
                endpoint,
                MaxMappingsBytes,
                "Fortnite mappings file",
                cancellationToken);

        if (
            bytes.Length >= 2 &&
            bytes[0] == 0x1f &&
            bytes[1] == 0x8b)
        {
            bytes =
                await DecompressGzipBoundedAsync(
                    bytes,
                    MaxMappingsExpandedBytes,
                    cancellationToken);
        }

        if (
            bytes.Length >= 4 &&
            bytes[0] == 0x28 &&
            bytes[1] == 0xb5 &&
            bytes[2] == 0x2f &&
            bytes[3] == 0xfd)
        {
            throw new NotSupportedException(
                "Zstandard-compressed mappings are not accepted by the browser runtime.");
        }

        if (bytes.Length < 32)
            throw new InvalidDataException(
                "Fortnite mappings payload is too small.");

        return bytes;
    }

    private static async Task<byte[]>
        DecompressGzipBoundedAsync(
            byte[] bytes,
            int maxBytes,
            CancellationToken cancellationToken)
    {
        await using var input =
            new MemoryStream(
                bytes,
                writable: false);

        await using var gzip =
            new GZipStream(
                input,
                CompressionMode.Decompress,
                leaveOpen: false);

        return await ReadFileAsync(
            gzip,
            maxBytes,
            "Expanded Fortnite mappings",
            cancellationToken);
    }

    private static IEnumerable<string>
        FindUrls(
            JsonElement root)
    {
        var values =
            new HashSet<string>(
                StringComparer.OrdinalIgnoreCase);

        Walk(
            root,
            element =>
            {
                if (
                    element.ValueKind !=
                    JsonValueKind.String)
                {
                    return;
                }

                var value =
                    element.GetString();

                if (
                    Uri.TryCreate(
                        value,
                        UriKind.Absolute,
                        out var uri) &&
                    uri.Scheme is
                        "http" or
                        "https")
                {
                    values.Add(
                        value!);
                }
            });

        return values;
    }

    private static int ScoreMappingUrl(
        string value)
    {
        var score =
            0;

        var lower =
            value.ToLowerInvariant();

        if (lower.EndsWith(
                ".usmap"))
        {
            score +=
                50;
        }

        if (lower.Contains(
                "latest"))
        {
            score +=
                10;
        }

        if (
            lower.Contains(
                "zstandard") ||
            lower.Contains(
                "zstd") ||
            lower.EndsWith(
                ".zst"))
        {
            score -=
                20;
        }

        return score;
    }

    private static void Walk(
        JsonElement root,
        Action<JsonElement> visitor)
    {
        visitor(
            root);

        switch (root.ValueKind)
        {
            case JsonValueKind.Array:
                foreach (
                    var item in
                    root.EnumerateArray())
                {
                    Walk(
                        item,
                        visitor);
                }
                break;

            case JsonValueKind.Object:
                foreach (
                    var property in
                    root.EnumerateObject())
                {
                    Walk(
                        property.Value,
                        visitor);
                }
                break;
        }
    }

    private static bool LooksLikeAes(
        string value)
    {
        var clean =
            value.Trim();

        if (clean.StartsWith(
                "0x",
                StringComparison.OrdinalIgnoreCase))
        {
            clean =
                clean[2..];
        }

        return clean.Length == 64 &&
               clean.All(
                   Uri.IsHexDigit);
    }

    private static bool LooksLikeGuid(
        string value)
    {
        var clean =
            NormalizeGuid(
                value);

        return clean.Length == 32 &&
               clean.All(
                   Uri.IsHexDigit);
    }

    private static string NormalizeAes(
        string value)
    {
        value =
            value.Trim();

        return value.StartsWith(
                "0x",
                StringComparison.OrdinalIgnoreCase)
            ? "0x" +
              value[2..]
                  .ToUpperInvariant()
            : value
                .ToUpperInvariant();
    }

    private static string NormalizeGuid(
        string value)
    {
        return value
            .Replace(
                "-",
                string.Empty,
                StringComparison.Ordinal)
            .Replace(
                "{",
                string.Empty,
                StringComparison.Ordinal)
            .Replace(
                "}",
                string.Empty,
                StringComparison.Ordinal)
            .Trim()
            .ToUpperInvariant();
    }

    private static FFileManifest FindToc(
        FBuildPatchAppManifest manifest,
        string requestedPath)
    {
        var normalized =
            Normalize(
                requestedPath)
                .TrimStart('/');

        var exact =
            manifest.Files
                .Where(
                    file =>
                        Normalize(
                                file.FileName)
                            .TrimStart('/')
                            .Equals(
                                normalized,
                                StringComparison.OrdinalIgnoreCase))
                .ToArray();

        if (exact.Length == 1)
            return exact[0];

        var fileName =
            Path.GetFileName(
                normalized);

        var byName =
            manifest.Files
                .Where(
                    file =>
                        Path.GetFileName(
                                Normalize(
                                    file.FileName))
                            .Equals(
                                fileName,
                                StringComparison.OrdinalIgnoreCase))
                .ToArray();

        if (byName.Length != 1)
        {
            throw new InvalidDataException(
                $"Expected one live IoStore TOC for {requestedPath}; found {byName.Length}.");
        }

        return byName[0];
    }

    private static Uri RequireHttpUri(
        string value,
        string label,
        bool ensureTrailingSlash = false)
    {
        if (
            !Uri.TryCreate(
                value,
                UriKind.Absolute,
                out var uri) ||
            uri.Scheme is not
                ("http" or
                 "https"))
        {
            throw new InvalidOperationException(
                $"{label} requires an absolute HTTP URL.");
        }

        if (
            ensureTrailingSlash &&
            !uri.AbsoluteUri
                .EndsWith(
                    "/",
                    StringComparison.Ordinal))
        {
            uri =
                new Uri(
                    uri.AbsoluteUri +
                    "/",
                    UriKind.Absolute);
        }

        return uri;
    }

    private static async Task<byte[]>
        GetBytesAsync(
            HttpClient client,
            Uri uri,
            int maxBytes,
            string label,
            CancellationToken cancellationToken)
    {
        using var response =
            await client.GetAsync(
                uri,
                HttpCompletionOption
                    .ResponseHeadersRead,
                cancellationToken);

        response
            .EnsureSuccessStatusCode();

        var declared =
            response.Content
                .Headers
                .ContentLength;

        if (
            declared is > 0 &&
            declared >
                maxBytes)
        {
            throw new InvalidDataException(
                $"{label} exceeds the browser byte budget.");
        }

        await using var input =
            await response.Content
                .ReadAsStreamAsync(
                    cancellationToken);

        return await ReadFileAsync(
            input,
            maxBytes,
            label,
            cancellationToken);
    }

    private static async Task<byte[]>
        ReadFileAsync(
            Stream input,
            int maxBytes,
            string label,
            CancellationToken cancellationToken)
    {
        using (input)
        using (var output =
               new MemoryStream())
        {
            var buffer =
                new byte[
                    64 * 1024];

            while (true)
            {
                cancellationToken
                    .ThrowIfCancellationRequested();

                var read =
                    await input.ReadAsync(
                        buffer.AsMemory(),
                        cancellationToken);

                if (read <= 0)
                    break;

                if (
                    output.Length +
                    read >
                    maxBytes)
                {
                    throw new InvalidDataException(
                        $"{label} exceeded the browser byte budget.");
                }

                await output.WriteAsync(
                    buffer.AsMemory(
                        0,
                        read),
                    cancellationToken);
            }

            return output
                .ToArray();
        }
    }

    private static async Task<byte[]>
        ReadTocStructureAsync(
            Stream input,
            string name,
            VersionContainer versions,
            CancellationToken cancellationToken)
    {
        using (input)
        {
            if (input.Length <
                FIoStoreTocHeader.SIZE)
            {
                throw new InvalidDataException(
                    $"{name} is smaller than an IoStore TOC header.");
            }

            var headerBytes =
                new byte[
                    FIoStoreTocHeader.SIZE];

            await input.ReadExactlyAsync(
                headerBytes.AsMemory(),
                cancellationToken);

            using var headerArchive =
                new FByteArchive(
                    name,
                    headerBytes,
                    versions);

            var header =
                new FIoStoreTocHeader(
                    headerArchive);

            if (header.TocHeaderSize !=
                FIoStoreTocHeader.SIZE)
            {
                throw new InvalidDataException(
                    $"{name} uses unsupported IoStore header size {header.TocHeaderSize}.");
            }

            if (header.TocCompressedBlockEntrySize !=
                FIoStoreTocCompressedBlockEntry.SIZE)
            {
                throw new InvalidDataException(
                    $"{name} uses unsupported IoStore compression-block entry size {header.TocCompressedBlockEntrySize}.");
            }

            long required =
                FIoStoreTocHeader.SIZE;

            checked
            {
                required +=
                    (long)header.TocEntryCount *
                    12;

                required +=
                    (long)header.TocEntryCount *
                    10;

                if (header.Version >=
                    EIoStoreTocVersion.PerfectHashWithOverflow)
                {
                    required +=
                        (long)header.TocChunkPerfectHashSeedsCount *
                        sizeof(int);

                    required +=
                        (long)header.TocChunksWithoutPerfectHashCount *
                        sizeof(int);
                }
                else if (header.Version >=
                    EIoStoreTocVersion.PerfectHash)
                {
                    required +=
                        (long)header.TocChunkPerfectHashSeedsCount *
                        sizeof(int);
                }

                required +=
                    (long)header.TocCompressedBlockEntryCount *
                    FIoStoreTocCompressedBlockEntry.SIZE;

                required +=
                    (long)header.EncryptionIVCount *
                    FIoStoreEncryptionIV.Size;

                required +=
                    (long)header.CompressionMethodNameCount *
                    header.CompressionMethodNameLength;

                // CUE4Parse never validates or consumes IoStore block signatures;
                // it only skips over them while constructing FIoStoreTocResource.
                // Current Fortnite on-demand containers can carry ~60 MiB of these
                // hashes alone. Copying them into browser WASM doubles that memory
                // because FIoStoreTocResource clones its input archive.
                //
                // For the private sparse browser copy only, strip the Signed flag
                // from the serialized header and omit the signature payload. All
                // chunk IDs, offsets, compression blocks, IVs, methods, encryption,
                // indexing and container identity remain byte-for-byte unchanged.
                if (header.ContainerFlags.HasFlag(
                        EIoContainerFlags.Signed))
                {
                    const int containerFlagsOffset = 80;

                    if (
                        headerBytes.Length <=
                            containerFlagsOffset)
                    {
                        throw new InvalidDataException(
                            $"{name} IoStore header is too small to patch browser signature metadata.");
                    }

                    headerBytes[
                        containerFlagsOffset] =
                        (byte)(
                            headerBytes[
                                containerFlagsOffset] &
                            ~(byte)EIoContainerFlags.Signed
                        );
                }
            }

            if (required <
                    FIoStoreTocHeader.SIZE ||
                required >
                    MaxTocStructureBytes ||
                required >
                    input.Length)
            {
                throw new InvalidDataException(
                    $"{name} compact structural TOC prefix is outside the browser budget: required={required}, limit={MaxTocStructureBytes}, file={input.Length}, entries={header.TocEntryCount}, blocks={header.TocCompressedBlockEntryCount}, ivs={header.EncryptionIVCount}, methods={header.CompressionMethodNameCount}, flags={header.ContainerFlags}, version={header.Version}.");
            }

            var output =
                new byte[
                    checked(
                        (int)required)];

            Buffer.BlockCopy(
                headerBytes,
                0,
                output,
                0,
                headerBytes.Length);

            if (output.Length >
                headerBytes.Length)
            {
                input.Position =
                    headerBytes.Length;

                await input.ReadExactlyAsync(
                    output.AsMemory(
                        headerBytes.Length),
                    cancellationToken);
            }

            return output;
        }
    }

    private static FIoStoreEntry
        ResolvePackageEntry(
            IoStoreReader reader,
            string assetPath)
    {
        foreach (
            var packageName in
            PackageNameCandidates(
                assetPath))
        {
            var packageId =
                FPackageId.FromName(
                    packageName);

            var index =
                FindPackageEntryIndex(
                    reader,
                    packageId);

            if (index >= 0)
            {
                return new FIoStoreEntry(
                    reader,
                    NormalizeAssetPath(
                        assetPath),
                    checked(
                        (uint)index));
            }
        }

        throw new KeyNotFoundException(
            $"The exact package chunk for {assetPath} was not found in {reader.Name}.");
    }

    private static FIoStoreEntry?
        ResolvePackageEntryById(
            StreamedFileProvider provider,
            IoStoreReader reader,
            FPackageId packageId)
    {
        if (provider.Files.ById.TryGetValue(
                packageId,
                out var existing) &&
            existing is FIoStoreEntry
                existingEntry &&
            ReferenceEquals(
                existingEntry.IoStoreReader,
                reader))
        {
            return existingEntry;
        }

        var index =
            FindPackageEntryIndex(
                reader,
                packageId);

        if (index < 0)
            return null;

        var entry =
            new FIoStoreEntry(
                reader,
                checked(
                    (uint)index));

        provider.Files.AddFiles(
            new Dictionary<
                string,
                CUE4Parse.FileProvider.Objects.GameFile>(
                    StringComparer.OrdinalIgnoreCase)
            {
                [entry.Path] =
                    entry
            });

        return entry;
    }

    private static int
        FindPackageEntryIndex(
            IoStoreReader reader,
            FPackageId packageId)
    {
        var chunks =
            reader.TocResource
                .ChunkIds;

        for (
            var index = 0;
            index <
                chunks.Length;
            index++)
        {
            ref readonly var chunk =
                ref chunks[index];

            if (chunk.ChunkId ==
                    packageId.id &&
                chunk.ChunkType ==
                    (byte)EIoChunkType5
                        .ExportBundleData &&
                chunk._chunkIndex == 0)
            {
                return index;
            }
        }

        return -1;
    }

    private static string[]
        PackageNameCandidates(
            string assetPath)
    {
        var normalized =
            NormalizeAssetPath(
                assetPath);

        var withoutExtension =
            normalized.EndsWith(
                ".uasset",
                StringComparison.OrdinalIgnoreCase)
                ? normalized[..^7]
                : normalized;

        var values =
            new HashSet<string>(
                StringComparer.OrdinalIgnoreCase)
            {
                withoutExtension,
                "/" +
                withoutExtension
            };

        const string gameContent =
            "FortniteGame/Content/";

        if (withoutExtension.StartsWith(
                gameContent,
                StringComparison.OrdinalIgnoreCase))
        {
            values.Add(
                "/Game/" +
                withoutExtension[
                    gameContent.Length..]);
        }

        const string engineContent =
            "Engine/Content/";

        if (withoutExtension.StartsWith(
                engineContent,
                StringComparison.OrdinalIgnoreCase))
        {
            values.Add(
                "/Engine/" +
                withoutExtension[
                    engineContent.Length..]);
        }

        const string fortniteEngineContent =
            "FortniteGame/Engine/Content/";

        if (withoutExtension.StartsWith(
                fortniteEngineContent,
                StringComparison.OrdinalIgnoreCase))
        {
            values.Add(
                "/Engine/" +
                withoutExtension[
                    fortniteEngineContent.Length..]);
        }

        const string contentMarker =
            "/Content/";

        var marker =
            withoutExtension.LastIndexOf(
                contentMarker,
                StringComparison.OrdinalIgnoreCase);

        if (marker > 0)
        {
            var prefix =
                withoutExtension[
                    ..marker];

            var mountSeparator =
                prefix.LastIndexOf(
                    '/');

            if (mountSeparator >= 0 &&
                mountSeparator <
                    prefix.Length -
                    1)
            {
                var mount =
                    prefix[
                        (mountSeparator + 1)..];

                var relative =
                    withoutExtension[
                        (marker +
                         contentMarker.Length)..];

                if (!string.IsNullOrWhiteSpace(
                        mount) &&
                    !string.IsNullOrWhiteSpace(
                        relative))
                {
                    values.Add(
                        "/" +
                        mount +
                        "/" +
                        relative);
                }
            }
        }

        return values
            .ToArray();
    }

    private sealed class BrowserSparseIoStoreReader
        : IoStoreReader
    {
        public BrowserSparseIoStoreReader(
            FArchive tocStream,
            Func<string, FArchive> openContainerStream,
            EIoStoreTocReadOptions readOptions)
            : base(
                tocStream,
                openContainerStream,
                readOptions)
        {
        }

        public void InitializePreparedContainerHeader()
        {
            // Sparse large-UTOC mode deliberately skips Mount(), because the
            // directory index lives outside the structural prefix. CUE4Parse
            // normally initializes its lazy ContainerHeader from Mount().
            // WarmChunksAsync has already populated the exact ContainerHeader
            // compression blocks in SparseBacking, so initialize only that
            // lazy reader here without touching the full directory index.
            InitializeContainerHeader();

            _ =
                ContainerHeader
                ?? throw new InvalidDataException(
                    "Sparse IoStore ContainerHeader could not be initialized.");
        }
    }

    private static int Align16(
        int value)
    {
        return checked(
            (
                value +
                15
            ) &
            ~15);
    }

    private static string PartitionPath(
        string tocPath,
        int partitionIndex)
    {
        var normalized =
            Normalize(
                tocPath);

        if (!normalized.EndsWith(
                ".utoc",
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(
                "IoStore TOC path does not end in .utoc.");
        }

        var stem =
            normalized[
                ..^5];

        return partitionIndex == 0
            ? stem +
              ".ucas"
            : stem +
              "_s" +
              partitionIndex +
              ".ucas";
    }

    private static string NormalizeAssetPath(
        string path)
    {
        path =
            Normalize(
                path)
                .Trim();

        if (
            path.StartsWith(
                "Texture2D'",
                StringComparison.OrdinalIgnoreCase) &&
            path.EndsWith(
                "'",
                StringComparison.Ordinal))
        {
            path =
                path[
                    10..^1];
        }

        var objectDot =
            path.LastIndexOf(
                '.');

        if (
            objectDot >
            path.LastIndexOf(
                '/') &&
            !path.EndsWith(
                ".uasset",
                StringComparison.OrdinalIgnoreCase))
        {
            path =
                path[
                    ..objectDot];
        }

        path =
            path.TrimStart('/');

        if (!Path.HasExtension(
                path))
        {
            path +=
                ".uasset";
        }

        return path;
    }

    private static string Normalize(
        string path)
    {
        return (
            path ??
            string.Empty)
            .Replace(
                '\\',
                '/');
    }
}

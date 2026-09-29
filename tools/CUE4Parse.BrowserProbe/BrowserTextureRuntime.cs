using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.IO.Compression;
using System.Text.Json;
using CUE4Parse.Encryption.Aes;
using CUE4Parse.FileProvider;
using CUE4Parse.UE4.Assets;
using CUE4Parse.UE4.Assets.Exports;
using CUE4Parse.UE4.Assets.Exports.Texture;
using CUE4Parse.UE4.Assets.Exports.StaticMesh;
using CUE4Parse.UE4.Assets.Exports.Material;
using CUE4Parse.UE4.Assets.Exports.Material.Parameters;
using CUE4Parse.UE4.IO;
using CUE4Parse.UE4.IO.Objects;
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
    private const int MaxAesBytes = 2 * 1024 * 1024;
    private const int MaxMappingsBytes = 32 * 1024 * 1024;
    private const int MaxMappingsExpandedBytes = 48 * 1024 * 1024;
    private const int MaxTocBytes = 16 * 1024 * 1024;
    private const int MaxBlockBytes = 4 * 1024 * 1024;
    private const int IoTocHeaderSize = 144;
    private const int IoChunkIdSize = 12;
    private const int IoOffsetLengthSize = 10;
    private const int IoCompressedBlockEntrySize = 12;
    private const int IoEncryptionIvSize = 12;
    private const int MaxMeshTocLookupBytes = 32 * 1024 * 1024;
    private const int MaxMeshSyntheticBlocks = 4096;
    private const long MaxSparseBytes = 64L * 1024 * 1024;
    private const int DefaultPreviewSize = 1024;
    private const int MaxPreviewSize = 2048;

    [DynamicDependency(
        DynamicallyAccessedMemberTypes.PublicParameterlessConstructor,
        typeof(UTexture2D))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor, typeof(UStaticMesh))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor, typeof(UMaterialInstanceConstant))]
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
    public static async Task RunAsync(
        string assetPath,
        string containerToc,
        string manifestUrl,
        string chunkBaseUrl,
        string mappingsApiUrl,
        string aesApiUrl,
        int maxPreviewSize,
        CancellationToken cancellationToken,
        bool resolveMesh = false,
        string? meshPackageId = null)
    {
        if (!OperatingSystem.IsBrowser())
            throw new PlatformNotSupportedException(
                "NovaSparx Texture runtime requires browser-wasm.");

        var cleanPath =
            NormalizeAssetPath(
                assetPath);

        var cleanToc =
            Normalize(
                containerToc)
                .TrimStart('/');

        if (string.IsNullOrWhiteSpace(cleanPath))
            throw new ArgumentException(
                "NovaSparx Texture runtime requires an exact asset path.",
                nameof(assetPath));

        if (!cleanPath.EndsWith(
                ".uasset",
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(
                "NovaSparx Texture runtime accepts exact .uasset Texture paths only.");
        }

        if (string.IsNullOrWhiteSpace(cleanToc) ||
            !cleanToc.EndsWith(
                ".utoc",
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(
                "NovaSparx Texture runtime requires an exact IoStore .utoc path.");
        }

        ulong meshPackageIdValue = 0;
        if (resolveMesh &&
            (string.IsNullOrWhiteSpace(meshPackageId) ||
             meshPackageId.Length != 16 ||
             !ulong.TryParse(
                 meshPackageId,
                 System.Globalization.NumberStyles.HexNumber,
                 System.Globalization.CultureInfo.InvariantCulture,
                 out meshPackageIdValue)))
        {
            throw new InvalidDataException(
                "NovaSparx Mesh runtime requires an exact 16-digit package ID.");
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

        var mappingBytes =
            await GetMappingsBytesAsync(
                http,
                mappingsSource,
                cancellationToken);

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

        var globalTocFile =
            FindToc(
                manifest,
                "global.utoc");

        var targetTocFile =
            FindToc(
                manifest,
                cleanToc);

        var globalToc =
            await ReadFileAsync(
                globalTocFile
                    .GetStream(),
                MaxTocBytes,
                "global.utoc",
                cancellationToken);

        byte[] targetToc;

        if (resolveMesh)
        {
            await using var targetTocStream =
                targetTocFile
                    .GetStream();

            targetToc =
                await BuildMeshMiniTocAsync(
                    targetTocStream,
                    targetTocFile.FileName,
                    meshPackageIdValue,
                    cancellationToken);
        }
        else
        {
            targetToc =
                await ReadFileAsync(
                    targetTocFile
                        .GetStream(),
                    MaxTocBytes,
                    targetTocFile.FileName,
                    cancellationToken);
        }

        var versions =
            new VersionContainer(
                EGame.GAME_UE6_0,
                optionOverrides: resolveMesh
                    ? new Dictionary<string, bool> { ["StaticMesh.KeepMobileMinLODSettingOnDesktop"] = true }
                    : null);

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

        provider.RegisterVfs(
            new FByteArchive(
                targetTocFile.FileName,
                targetToc,
                versions),
            null,
            OpenSparse);

        var targetReader =
            provider.GetArchive(
                Path.GetFileName(
                    targetTocFile.FileName),
                StringComparison.OrdinalIgnoreCase)
            as IoStoreReader
            ?? throw new InvalidDataException(
                "The target IoStore reader was not registered.");

        targetReader.CustomEncryption =
            BrowserIoStoreDecrypt;

        var targetKey =
            FindKey(
                targetReader,
                keys);

        FIoStoreEntry targetEntry;
        string canonicalPath;

        if (resolveMesh)
        {
            if (targetReader.IsEncrypted &&
                targetKey is null)
            {
                throw new InvalidDataException(
                    $"No live AES key matched target container GUID {targetReader.EncryptionKeyGuid}.");
            }

            targetReader.AesKey =
                targetKey;

            var exportChunkIndex =
                Array.FindIndex(
                    targetReader
                        .TocResource
                        .ChunkIds,
                    chunk =>
                        chunk.ChunkId ==
                            meshPackageIdValue &&
                        chunk.ChunkType ==
                            (byte)EIoChunkType5
                                .ExportBundleData);

            if (exportChunkIndex < 0)
            {
                throw new InvalidDataException(
                    $"The mini IoStore metadata does not contain Mesh package {meshPackageId}.");
            }

            targetEntry =
                new FIoStoreEntry(
                    targetReader,
                    cleanPath,
                    checked((uint)exportChunkIndex));

            canonicalPath =
                cleanPath;
        }
        else
        {
            if (targetReader.IsEncrypted)
            {
                if (targetKey is null)
                {
                    throw new InvalidDataException(
                        $"No live AES key matched target container GUID {targetReader.EncryptionKeyGuid}.");
                }

                var mounted =
                    await provider
                        .SubmitKeyAsync(
                            targetReader
                                .EncryptionKeyGuid,
                            targetKey);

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

        provider.MappingsContainer =
            new BrowserMemoryMappings(
                mappingBytes);

        if (resolveMesh)
        {
            ObjectTypeRegistry.RegisterClass(
                "StaticMesh",
                typeof(UStaticMesh));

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

        UObject rootObject;

        if (resolveMesh)
        {
            FArchive? OpenPackagePayload(
                EIoChunkType5 chunkType,
                string suffix)
            {
                var chunkIndex =
                    Array.FindIndex(
                        targetReader
                            .TocResource
                            .ChunkIds,
                        chunk =>
                            chunk.ChunkId ==
                                meshPackageIdValue &&
                            chunk.ChunkType ==
                                (byte)chunkType);

                if (chunkIndex < 0)
                    return null;

                var payloadEntry =
                    new FIoStoreEntry(
                        targetReader,
                        canonicalPath +
                            suffix,
                        checked((uint)chunkIndex));

                return payloadEntry
                    .CreateReader();
            }

            var directPackage =
                new IoPackage(
                    targetEntry
                        .CreateReader(),
                    targetReader
                        .ContainerHeader,
                    _ => OpenPackagePayload(
                        EIoChunkType5.BulkData,
                        ".ubulk"),
                    _ => OpenPackagePayload(
                        EIoChunkType5.OptionalBulkData,
                        ".uptnl"),
                    provider);

            rootObject =
                directPackage
                    .GetExport(
                        objectName);
        }
        else
        {
            rootObject =
                provider
                    .LoadPackage(
                        targetEntry)
                    .GetExport(
                        objectName);
        }

        if (resolveMesh)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (rootObject is not UStaticMesh mesh)
                throw new InvalidDataException($"Expected StaticMesh, received {rootObject.ExportType}");

            if (mesh.Owner is not IoPackage meshPackage)
                throw new InvalidDataException("StaticMesh owner is not an IoStore package.");

            BrowserMeshOutput.Emit(
                mesh,
                canonicalPath,
                cancellationToken,
                includeMaterialMetadata:
                    false);

            var sparseBytes =
                sparse.Values
                    .Sum(
                        backing =>
                            backing.StoredBytes);

            Console.WriteLine(
                $"RUNTIME_MESH_MINI_TOC_OK|{canonicalPath}|package={meshPackageId}|toc={targetToc.Length}|sparse={sparseBytes}");

            return;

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

            foreach (var material in mesh.Materials)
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

                if (!targetReader
                        .PackageIdIndex
                        .TryGetValue(
                            importedPackageId,
                            out var importedFile) ||
                    importedFile is not FIoStoreEntry importedEntry)
                {
                    throw new InvalidDataException(
                        $"StaticMesh material package {importedPackageId} is not present in the mounted target IoStore container.");
                }

                if (!ReferenceEquals(
                        importedEntry.IoStoreReader,
                        targetReader))
                {
                    throw new InvalidDataException(
                        "StaticMesh material package resolved outside the target IoStore container.");
                }

                materialChunkIds.Add(
                    importedEntry.ChunkId);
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

                if (!reference.IsImport || reference.Owner is not IoPackage ownerPackage)
                    return false;

                var importMapIndex = -reference.Index - 1;
                if (importMapIndex < 0 || importMapIndex >= ownerPackage.ImportMap.Length)
                    return false;

                var objectIndex = ownerPackage.ImportMap[importMapIndex];
                if (!objectIndex.IsPackageImport)
                    return false;

                var ownerPackageId = FPackageId.FromName(ownerPackage.Name);

                CUE4Parse.UE4.IO.Objects.FFilePackageStoreEntry? ownerStoreEntry = null;

                var ownerStoreIndex =
                    Array.IndexOf(
                        containerHeader.PackageIds,
                        ownerPackageId);

                if (ownerStoreIndex >= 0 &&
                    ownerStoreIndex < containerHeader.StoreEntries.Length)
                {
                    ownerStoreEntry =
                        containerHeader.StoreEntries[
                            ownerStoreIndex];
                }
                else
                {
                    var optionalStoreIndex =
                        Array.IndexOf(
                            containerHeader.OptionalSegmentPackageIds,
                            ownerPackageId);

                    if (optionalStoreIndex >= 0 &&
                        optionalStoreIndex < containerHeader.OptionalSegmentStoreEntries.Length)
                    {
                        ownerStoreEntry =
                            containerHeader.OptionalSegmentStoreEntries[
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

                if (packageImport.ImportedPackageIndex >= ownerImports.Length)
                    return false;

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

            string? ResolveReferencePath(CUE4Parse.UE4.Objects.UObject.FPackageIndex reference)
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

                var resolved = NormalizeAssetPath(importedEntry.Path);
                return string.IsNullOrWhiteSpace(resolved) ? null : resolved;
            }

            BrowserMeshOutput.Emit(
                mesh,
                canonicalPath,
                cancellationToken,
                ResolveReferencePath,
                ResolveReferencePackageId);
            return;
        }

        if (rootObject is not UTexture2D texture)
        {
            throw new InvalidDataException(
                $"The exact package root is {rootObject.GetType().Name}, export type {rootObject.ExportType}; expected UTexture2D.");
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
            texture.DecodeMip(
                mipIndex)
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

    private sealed record MeshTocChunk(
        byte[] ChunkIdBytes,
        ulong Offset,
        ulong Length,
        int FirstBlock,
        int LastBlock);

    private static async Task<byte[]> BuildMeshMiniTocAsync(
        Stream source,
        string label,
        ulong packageId,
        CancellationToken cancellationToken)
    {
        static uint U32(
            byte[] bytes,
            int offset) =>
            BinaryPrimitives.ReadUInt32LittleEndian(
                bytes.AsSpan(
                    offset,
                    4));

        static ulong U64(
            byte[] bytes,
            int offset) =>
            BinaryPrimitives.ReadUInt64LittleEndian(
                bytes.AsSpan(
                    offset,
                    8));

        static ulong U40(
            ReadOnlySpan<byte> bytes) =>
            ((ulong)bytes[0] << 32) |
            ((ulong)bytes[1] << 24) |
            ((ulong)bytes[2] << 16) |
            ((ulong)bytes[3] << 8) |
            bytes[4];

        static void WriteU40(
            Span<byte> bytes,
            ulong value)
        {
            if (value > 0xffffffffffUL)
                throw new InvalidDataException(
                    "Synthetic IoStore offset exceeds 40-bit storage.");

            bytes[0] =
                (byte)(value >> 32);
            bytes[1] =
                (byte)(value >> 24);
            bytes[2] =
                (byte)(value >> 16);
            bytes[3] =
                (byte)(value >> 8);
            bytes[4] =
                (byte)value;
        }

        static async Task<byte[]> ReadAtAsync(
            Stream stream,
            long offset,
            int count,
            string name,
            CancellationToken token)
        {
            if (count < 0 ||
                count >
                    MaxMeshTocLookupBytes)
            {
                throw new InvalidDataException(
                    $"{name} metadata range exceeds the browser budget.");
            }

            var output =
                new byte[
                    count];

            var read =
                await stream.ReadAtAsync(
                    offset,
                    output,
                    0,
                    count,
                    token);

            if (read != count)
            {
                throw new EndOfStreamException(
                    $"{name} metadata range was truncated: expected {count}, got {read}.");
            }

            return output;
        }

        var header =
            await ReadAtAsync(
                source,
                0,
                IoTocHeaderSize,
                label,
                cancellationToken);

        if (!header
                .AsSpan(
                    0,
                    16)
                .SequenceEqual(
                    FIoStoreTocHeader
                        .TOC_MAGIC))
        {
            throw new InvalidDataException(
                $"{label} has invalid IoStore magic.");
        }

        var version =
            header[16];

        var headerSize =
            checked((int)U32(
                header,
                20));

        var entryCount =
            checked((int)U32(
                header,
                24));

        var blockCount =
            checked((int)U32(
                header,
                28));

        var blockEntrySize =
            checked((int)U32(
                header,
                32));

        var methodCount =
            checked((int)U32(
                header,
                36));

        var methodNameLength =
            checked((int)U32(
                header,
                40));

        var compressionBlockSize =
            U32(
                header,
                44);

        var containerId =
            U64(
                header,
                56);

        var originalFlags =
            (EIoContainerFlags)
                header[80];

        var encryptionMethod =
            (EIoEncryptionMethod)
                header[81];

        var seedCount =
            version >=
                (byte)EIoStoreTocVersion
                    .PerfectHash
                ? checked((int)U32(
                    header,
                    84))
                : 0;

        var overflowCount =
            version >=
                (byte)EIoStoreTocVersion
                    .PerfectHashWithOverflow
                ? checked((int)U32(
                    header,
                    96))
                : 0;

        var ivCount =
            version >=
                (byte)EIoStoreTocVersion
                    .ContainerEncryptionMethod
                ? checked((int)U32(
                    header,
                    104))
                : 0;

        if (headerSize !=
                IoTocHeaderSize ||
            blockEntrySize !=
                IoCompressedBlockEntrySize ||
            entryCount <= 0 ||
            blockCount <= 0 ||
            compressionBlockSize <= 0 ||
            methodCount < 0 ||
            methodNameLength < 0)
        {
            throw new InvalidDataException(
                $"{label} uses unsupported IoStore metadata.");
        }

        var chunkIdsOffset =
            (long)headerSize;

        var offsetsOffset =
            checked(
                chunkIdsOffset +
                (long)entryCount *
                IoChunkIdSize);

        var seedsOffset =
            checked(
                offsetsOffset +
                (long)entryCount *
                IoOffsetLengthSize);

        var overflowOffset =
            checked(
                seedsOffset +
                (long)seedCount *
                sizeof(int));

        var blocksOffset =
            checked(
                overflowOffset +
                (long)overflowCount *
                sizeof(int));

        if (blocksOffset >
            MaxMeshTocLookupBytes)
        {
            throw new InvalidDataException(
                $"{label} package lookup table exceeds the browser budget: {blocksOffset} bytes.");
        }

        var lookup =
            await ReadAtAsync(
                source,
                0,
                checked((int)blocksOffset),
                label,
                cancellationToken);

        var chunks =
            new List<MeshTocChunk>();

        var neededBlocks =
            new SortedSet<int>();

        for (
            var index = 0;
            index < entryCount;
            index++)
        {
            var chunkOffset =
                checked(
                    headerSize +
                    index *
                    IoChunkIdSize);

            var chunkValue =
                U64(
                    lookup,
                    chunkOffset);

            var chunkType =
                lookup[
                    chunkOffset +
                    11];

            var isPackage =
                chunkValue ==
                    packageId &&
                chunkType is
                    (byte)EIoChunkType5.ExportBundleData or
                    (byte)EIoChunkType5.BulkData or
                    (byte)EIoChunkType5.OptionalBulkData or
                    (byte)EIoChunkType5.MemoryMappedBulkData;

            var isContainerHeader =
                chunkValue ==
                    containerId &&
                chunkType ==
                    (byte)EIoChunkType5.ContainerHeader;

            if (!isPackage &&
                !isContainerHeader)
            {
                continue;
            }

            var offsetLengthOffset =
                checked(
                    (int)offsetsOffset +
                    index *
                    IoOffsetLengthSize);

            var logicalOffset =
                U40(
                    lookup.AsSpan(
                        offsetLengthOffset,
                        5));

            var logicalLength =
                U40(
                    lookup.AsSpan(
                        offsetLengthOffset +
                        5,
                        5));

            if (logicalLength == 0)
                continue;

            var firstBlock =
                checked((int)(
                    logicalOffset /
                    compressionBlockSize));

            var lastBlock =
                checked((int)(
                    (logicalOffset +
                     logicalLength -
                     1) /
                    compressionBlockSize));

            if (firstBlock < 0 ||
                lastBlock < firstBlock ||
                lastBlock >= blockCount)
            {
                throw new InvalidDataException(
                    $"{label} contains invalid Mesh chunk block bounds.");
            }

            for (
                var block = firstBlock;
                block <= lastBlock;
                block++)
            {
                neededBlocks.Add(
                    block);
            }

            chunks.Add(
                new MeshTocChunk(
                    lookup
                        .AsSpan(
                            chunkOffset,
                            IoChunkIdSize)
                        .ToArray(),
                    logicalOffset,
                    logicalLength,
                    firstBlock,
                    lastBlock));
        }

        if (!chunks.Any(
                chunk =>
                    chunk.ChunkIdBytes[11] ==
                    (byte)EIoChunkType5
                        .ExportBundleData))
        {
            throw new InvalidDataException(
                $"{label} does not contain Mesh package {packageId:x16}.");
        }

        if (!chunks.Any(
                chunk =>
                    chunk.ChunkIdBytes[11] ==
                    (byte)EIoChunkType5
                        .ContainerHeader))
        {
            throw new InvalidDataException(
                $"{label} does not contain its ContainerHeader chunk.");
        }

        if (neededBlocks.Count <= 0 ||
            neededBlocks.Count >
                MaxMeshSyntheticBlocks)
        {
            throw new InvalidDataException(
                $"{label} Mesh block count is outside the browser budget: {neededBlocks.Count}.");
        }

        var selectedBlocks =
            neededBlocks
                .ToArray();

        var blockMap =
            selectedBlocks
                .Select(
                    (sourceIndex, syntheticIndex) =>
                        new
                        {
                            sourceIndex,
                            syntheticIndex
                        })
                .ToDictionary(
                    item =>
                        item.sourceIndex,
                    item =>
                        item.syntheticIndex);

        var rawBlocks =
            new Dictionary<
                int,
                byte[]>();

        var rawIvs =
            new Dictionary<
                int,
                byte[]>();

        var blocksByteOffset =
            blocksOffset;

        var ivByteOffset =
            checked(
                blocksByteOffset +
                (long)blockCount *
                blockEntrySize);

        var hasCtr =
            encryptionMethod ==
                EIoEncryptionMethod.AES_CTR;

        var methodByteOffset =
            checked(
                ivByteOffset +
                (long)ivCount *
                IoEncryptionIvSize);

        for (
            var cursor = 0;
            cursor <
                selectedBlocks.Length;)
        {
            var runStart =
                selectedBlocks[
                    cursor];

            var runEnd =
                runStart;

            while (
                cursor + 1 <
                    selectedBlocks.Length &&
                selectedBlocks[
                    cursor + 1] ==
                    runEnd + 1)
            {
                cursor++;
                runEnd++;
            }

            var runCount =
                runEnd -
                runStart +
                1;

            var blockBytes =
                await ReadAtAsync(
                    source,
                    blocksByteOffset +
                        (long)runStart *
                        blockEntrySize,
                    checked(
                        runCount *
                        blockEntrySize),
                    label,
                    cancellationToken);

            for (
                var item = 0;
                item < runCount;
                item++)
            {
                rawBlocks[
                    runStart +
                    item] =
                    blockBytes
                        .AsSpan(
                            item *
                                blockEntrySize,
                            blockEntrySize)
                        .ToArray();
            }

            if (hasCtr)
            {
                if (ivCount <
                    blockCount)
                {
                    throw new InvalidDataException(
                        $"{label} AES-CTR IV table is incomplete.");
                }

                var ivBytes =
                    await ReadAtAsync(
                        source,
                        ivByteOffset +
                            (long)runStart *
                            IoEncryptionIvSize,
                        checked(
                            runCount *
                            IoEncryptionIvSize),
                        label,
                        cancellationToken);

                for (
                    var item = 0;
                    item < runCount;
                    item++)
                {
                    rawIvs[
                        runStart +
                        item] =
                        ivBytes
                            .AsSpan(
                                item *
                                    IoEncryptionIvSize,
                                IoEncryptionIvSize)
                            .ToArray();
                }
            }

            cursor++;
        }

        var methodBytesLength =
            checked(
                methodCount *
                methodNameLength);

        var methodBytes =
            methodBytesLength == 0
                ? []
                : await ReadAtAsync(
                    source,
                    methodByteOffset,
                    methodBytesLength,
                    label,
                    cancellationToken);

        var syntheticHeader =
            header.ToArray();

        BinaryPrimitives
            .WriteUInt32LittleEndian(
                syntheticHeader
                    .AsSpan(
                        24,
                        4),
                checked((uint)chunks.Count));

        BinaryPrimitives
            .WriteUInt32LittleEndian(
                syntheticHeader
                    .AsSpan(
                        28,
                        4),
                checked((uint)selectedBlocks.Length));

        BinaryPrimitives
            .WriteUInt32LittleEndian(
                syntheticHeader
                    .AsSpan(
                        48,
                        4),
                0);

        syntheticHeader[80] =
            (byte)(
                originalFlags &
                ~(
                    EIoContainerFlags.Signed |
                    EIoContainerFlags.Indexed |
                    EIoContainerFlags.OnDemand));

        BinaryPrimitives
            .WriteUInt32LittleEndian(
                syntheticHeader
                    .AsSpan(
                        84,
                        4),
                0);

        BinaryPrimitives
            .WriteUInt32LittleEndian(
                syntheticHeader
                    .AsSpan(
                        96,
                        4),
                0);

        if (version >=
            (byte)EIoStoreTocVersion
                .AddedSourceHashes)
        {
            BinaryPrimitives
                .WriteUInt32LittleEndian(
                    syntheticHeader
                        .AsSpan(
                            100,
                            4),
                    0);
        }

        if (version >=
            (byte)EIoStoreTocVersion
                .ContainerEncryptionMethod)
        {
            BinaryPrimitives
                .WriteUInt32LittleEndian(
                    syntheticHeader
                        .AsSpan(
                            104,
                            4),
                    hasCtr
                        ? checked((uint)selectedBlocks.Length)
                        : 0);
        }

        using var output =
            new MemoryStream();

        output.Write(
            syntheticHeader);

        foreach (
            var chunk in chunks)
        {
            output.Write(
                chunk.ChunkIdBytes);
        }

        foreach (
            var chunk in chunks)
        {
            var syntheticFirstBlock =
                blockMap[
                    chunk
                        .FirstBlock];

            for (
                var sourceBlock =
                    chunk.FirstBlock;
                sourceBlock <=
                    chunk.LastBlock;
                sourceBlock++)
            {
                var expected =
                    syntheticFirstBlock +
                    sourceBlock -
                    chunk.FirstBlock;

                if (blockMap[
                        sourceBlock] !=
                    expected)
                {
                    throw new InvalidDataException(
                        "Synthetic Mesh block mapping is not contiguous.");
                }
            }

            var logicalOffset =
                checked(
                    (ulong)syntheticFirstBlock *
                    compressionBlockSize +
                    chunk.Offset %
                    compressionBlockSize);

            Span<byte> offsetLength =
                stackalloc byte[
                    IoOffsetLengthSize];

            WriteU40(
                offsetLength[..5],
                logicalOffset);

            WriteU40(
                offsetLength[5..],
                chunk.Length);

            output.Write(
                offsetLength);
        }

        foreach (
            var sourceBlock in
                selectedBlocks)
        {
            output.Write(
                rawBlocks[
                    sourceBlock]);
        }

        if (hasCtr)
        {
            foreach (
                var sourceBlock in
                    selectedBlocks)
            {
                output.Write(
                    rawIvs[
                        sourceBlock]);
            }
        }

        output.Write(
            methodBytes);

        if (output.Length >
            MaxMeshTocLookupBytes)
        {
            throw new InvalidDataException(
                $"Synthetic Mesh IoStore metadata exceeds the browser budget: {output.Length} bytes.");
        }

        Console.WriteLine(
            $"MESH_MINI_TOC|{label}|entries={chunks.Count}|blocks={selectedBlocks.Length}|bytes={output.Length}");

        return output
            .ToArray();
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

        foreach (var chunkId in
                 chunkIds.Distinct())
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

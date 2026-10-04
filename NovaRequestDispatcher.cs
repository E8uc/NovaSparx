using System.Text.Json;

namespace NovaSparx.Backend;

/// <summary>
/// Metadata-only execution path for direct HTTP and NovaLink requests.
/// Asset parsing enters BrowserTextureRuntime through the browser worker.js.
/// </summary>
public sealed class NovaRequestDispatcher
{
    private readonly LiveProviderService _provider;
    private readonly MeshResolverService _meshes;
    private readonly TextureService _textures;
    private readonly ILogger<NovaRequestDispatcher> _log;

    private static readonly JsonSerializerOptions JsonOptions =
        new(JsonSerializerDefaults.Web)
        {
            PropertyNamingPolicy =
                JsonNamingPolicy.CamelCase
        };

    public NovaRequestDispatcher(
        LiveProviderService provider,
        MeshResolverService meshes,
        TextureService textures,
        ILogger<NovaRequestDispatcher> log)
    {
        _provider = provider;
        _meshes = meshes;
        _textures = textures;
        _log = log;
    }

    public Task<DispatchResponse> DispatchAsync(
        string method,
        string path,
        IReadOnlyDictionary<string, string>? query,
        CancellationToken cancellationToken)
    {
        method =
            string.IsNullOrWhiteSpace(method)
                ? "GET"
                : method.Trim().ToUpperInvariant();

        path =
            NormalizeRoute(path);

        // Enforce the hosted-service boundary for HTTP AND NovaLink. This must
        // run before loading assets, acquiring heavy gates, or fetching keys /
        // manifests. No environment toggle can accidentally restore server work.
        if (path is "/v1/warmup" or "/v1/refresh" or "/v1/resolve" or
            "/v1/preview" or "/v1/client-mesh" or "/v1/inspect" or
            "/v1/references" or "/v1/texture")
        {
            return Task.FromResult(Json(410, new
            {
                state = "unavailable",
                code = "CLIENT_PROCESSING_REQUIRED",
                error = "Asset parsing and decoding are unavailable on the metadata-only service. A verified browser pipeline is required.",
                serverHeavyProcessing = false
            }));
        }

        try
        {
            return Task.FromResult((method, path) switch
            {
                ("GET", "/health") =>
                    Json(
                        200,
                        BuildHealth(
                            includeDetails: false)),

                ("GET", "/v1/health") =>
                    Json(
                        200,
                        BuildHealth(
                            includeDetails: true)),

                _ =>
                    Json(
                        404,
                        new
                        {
                            state = "missing",
                            error =
                                "Unknown NovaSparx operation.",
                            method,
                            path
                        })
            });
        }
        catch (ArgumentException ex)
        {
            return Task.FromResult(Json(
                400,
                new
                {
                    state = "invalid",
                    error = ex.Message
                }));
        }
        catch (OperationCanceledException)
            when (
                cancellationToken
                    .IsCancellationRequested)
        {
            // A newer browser request replaced this one. Propagate the
            // cancellation all the way back to NovaLink so the cancelled
            // request cannot continue producing a late response.
            throw;
        }
        catch (OperationCanceledException)
        {
            return Task.FromResult(Json(
                504,
                new
                {
                    state = "error",
                    error =
                        "NovaSparx operation timed out."
                }));
        }
        catch (Exception ex)
        {
            _log.LogError(
                ex,
                "Nova request dispatch failed: {Method} {Path}",
                method,
                path);

            return Task.FromResult(Json(
                500,
                new
                {
                    state = "error",
                    error =
                        "NovaSparx internal error."
                }));
        }
    }

    private object BuildHealth(
        bool includeDetails)
    {
        var health =
            _provider.Health();

        if (!includeDetails)
        {
            return new
            {
                health.Ok,
                health.Service,
                health.Version,
                health.ProviderReady,
                clientRendered3d =
                    true,
                clientMeshBinary =
                    ClientMeshPackageService.Schema
            };
        }

        return new
        {
            health.Ok,
            health.Service,
            health.Version,
            health.ProviderReady,
            health.Mode,
            health.ManifestVersion,
            health.RegisteredArchives,
            health.MountedArchives,
            health.IndexedFiles,
            health.RequiredKeys,
            health.LoadedKeys,
            hasError =
                !string.IsNullOrWhiteSpace(
                    health.LastError),
            errorState =
                string.IsNullOrWhiteSpace(
                    health.LastError)
                    ? null
                    : "provider-initialization-failed",
            health.TextureStreamingReady,
            providerPreviewCacheEntries =
                health.PreviewCacheEntries,
            meshCacheEntries =
                _meshes.CacheEntries,
            textureCacheEntries =
                _textures.CacheEntries,
            serverHeavyProcessing = false,
            universalMeshPreview =
                false,
            universalPreviewPlan =
                false,
            clientRendered3d =
                true,
            clientMeshBinary =
                ClientMeshPackageService.Schema,
            typeSafePreviewRouting =
                true,
            assetRegistryReferencerIndex =
                "offline-sharded-v1",
            staticMesh =
                false,
            skeletalMesh =
                false,
            inspector =
                "universal-uobject-metadata-v1"
        };
    }

    private static string NormalizeRoute(
        string value)
    {
        value =
            string.IsNullOrWhiteSpace(value)
                ? "/"
                : value.Trim();

        var queryIndex =
            value.IndexOf('?');

        if (queryIndex >= 0)
            value = value[..queryIndex];

        if (!value.StartsWith('/'))
            value = "/" + value;

        while (value.Contains(
                   "//",
                   StringComparison.Ordinal))
        {
            value =
                value.Replace(
                    "//",
                    "/",
                    StringComparison.Ordinal);
        }

        if (value.Length > 1)
            value = value.TrimEnd('/');

        return value;
    }

    private static DispatchResponse Json(
        int status,
        object value)
    {
        return new DispatchResponse(
            Status:
                status,
            ContentType:
                "application/json; charset=utf-8",
            Body:
                JsonSerializer.SerializeToUtf8Bytes(
                    value,
                    JsonOptions));
    }
}

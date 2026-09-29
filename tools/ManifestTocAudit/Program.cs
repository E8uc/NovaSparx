using System.IO.Compression;
using System.Text.Json;
using CUE4Parse.Compression;
using EpicManifestParser;
using EpicManifestParser.UE;

var repo = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../"));
var indexRoot = Path.Combine(repo, "web", "location-index");
var indexMeta = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(indexRoot, "manifest.json")));
var build = indexMeta.RootElement.GetProperty("fortniteVersion").GetString() ?? throw new Exception("Missing index build");

using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(120) };
var manifests = JsonDocument.Parse(await http.GetByteArrayAsync("https://export-service-new.dillyapis.com/v1/manifests"));
var match = manifests.RootElement.EnumerateArray()
    .Where(x => string.Equals(x.GetProperty("appName").GetString(), "Fortnite", StringComparison.OrdinalIgnoreCase))
    .Where(x => string.Equals(x.GetProperty("labelName").GetString(), "Live-Windows", StringComparison.OrdinalIgnoreCase))
    .FirstOrDefault(x => string.Equals(x.GetProperty("fullBuild").GetString(), build, StringComparison.OrdinalIgnoreCase));
if (match.ValueKind == JsonValueKind.Undefined) throw new Exception("No exact Fortnite Live-Windows manifest for "+build);
var url = match.GetProperty("downloadUrl").GetString() ?? throw new Exception("Missing downloadUrl");
var manifestBytes = await http.GetByteArrayAsync(url);
var cache = Path.Combine(Path.GetTempPath(), "manifest-toc-audit");
Directory.CreateDirectory(cache);
var options = new ManifestParseOptions {
  ChunkCacheDirectory = Path.Combine(cache, "chunks"),
  ManifestCacheDirectory = Path.Combine(cache, "manifests"),
  ChunkBaseUrl = "https://egdownload.fastly-edge.com/Builds/Fortnite/CloudDir/",
  Client = http,
  CacheChunksAsIs = false,
  Decompressor = Compression.Decompressor
};
Directory.CreateDirectory(options.ChunkCacheDirectory);
Directory.CreateDirectory(options.ManifestCacheDirectory);
var manifest = FBuildPatchAppManifest.Deserialize(manifestBytes, options);
var manifestTocs = manifest.Files.Select(x => x.FileName.Replace('\\','/').TrimStart('/'))
  .Where(x => x.EndsWith(".utoc", StringComparison.OrdinalIgnoreCase))
  .ToArray();
var byName = manifestTocs.GroupBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
  .ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.OrdinalIgnoreCase);
var indexedTocs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
foreach (var file in Directory.EnumerateFiles(indexRoot, "*.json.gz")) {
  await using var fs = File.OpenRead(file);
  await using var gz = new GZipStream(fs, CompressionMode.Decompress);
  using var doc = await JsonDocument.ParseAsync(gz);
  foreach (var item in doc.RootElement.GetProperty("items").EnumerateObject())
    indexedTocs.Add(item.Value.GetString() ?? "");
}
var missing = indexedTocs.Where(t => !byName.ContainsKey(Path.GetFileName(t))).OrderBy(x=>x).ToArray();
var ambiguous = indexedTocs.Where(t => byName.TryGetValue(Path.GetFileName(t), out var a) && a.Length != 1).OrderBy(x=>x).ToArray();
Console.WriteLine($"AUDIT_BUILD={build}");
Console.WriteLine($"AUDIT_MANIFEST_URL={url}");
Console.WriteLine($"AUDIT_INDEX_TOCS={indexedTocs.Count}");
Console.WriteLine($"AUDIT_MANIFEST_TOCS={manifestTocs.Length}");
Console.WriteLine($"AUDIT_MISSING={missing.Length}");
foreach (var x in missing.Take(200)) Console.WriteLine("MISSING|"+x);
Console.WriteLine($"AUDIT_AMBIGUOUS={ambiguous.Length}");
foreach (var x in ambiguous.Take(200)) Console.WriteLine("AMBIGUOUS|"+x);

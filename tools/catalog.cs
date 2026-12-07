#:property PublishAot=false

// Builds, checks and signs the addon catalog Daybreak's Browse tab reads.
// Needs the .NET 10 SDK and git. Run from the repo root:
//
//   dotnet run tools/catalog.cs -- build <out-dir> [--previous <catalog.json url or file>]
//       Builds every addon in addons/ from its reviewed commit, zips it and writes an
//       unsigned catalog.json. Addons whose commit hasn't changed since --previous are
//       reused as they are, their zips are already uploaded.
//       --allow-local lets source be a repo on this PC, for testing the tool only.
//
//   dotnet run tools/catalog.cs -- sign <catalog.json>
//       Writes catalog.json.sig next to it. The private key comes from the
//       DAYBREAK_CATALOG_KEY environment variable (PEM text) or --key <file>.
//
//   dotnet run tools/catalog.cs -- keygen <private-key.pem> <public-key.txt>
//       Makes a new key pair. Only needed once, ever. The public key goes into Daybreak.
//
// build runs the addons' own build, so it never sees the signing key. In the GitHub Action
// the two run in separate jobs: build without secrets, sign and upload with them.

using System.Diagnostics;
using System.IO.Compression;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

const string BaseUrl = "https://updates.r33.ca/addons/";

var json = new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
var read = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };

try
{
    return args switch
    {
        ["build", var outDir, .. var rest] => await Build(outDir, Option(rest, "--previous"), rest.Contains("--allow-local")),
        ["sign", var catalog, .. var rest] => Sign(catalog, Option(rest, "--key")),
        ["keygen", var privatePath, var publicPath] => Keygen(privatePath, publicPath),
        _ => Usage(),
    };
}
catch (Failure ex)
{
    Console.Error.WriteLine($"error: {ex.Message}");
    return 1;
}

int Usage()
{
    Console.Error.WriteLine("usage: catalog.cs build <out-dir> [--previous <catalog>] | sign <catalog.json> [--key <file>] | keygen <private.pem> <public.txt>");
    return 2;
}

static string? Option(string[] rest, string name)
{
    var i = Array.IndexOf(rest, name);
    return i >= 0 && i + 1 < rest.Length ? rest[i + 1] : null;
}

// ---- build ----

async Task<int> Build(string outDir, string? previousSource, bool allowLocal)
{
    var previous = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);
    if (previousSource != null)
        foreach (var node in (await LoadCatalog(previousSource))?["addons"]?.AsArray() ?? [])
            if (node is JsonObject entry && entry["id"]?.GetValue<string>() is { } id)
                previous[id] = entry;

    Directory.CreateDirectory(outDir);
    var entries = new List<JsonObject>();
    var failed = false;

    foreach (var file in Directory.GetFiles("addons", "*.json").OrderBy(f => f, StringComparer.Ordinal))
    {
        var id = Path.GetFileNameWithoutExtension(file);
        try
        {
            var submission = JsonSerializer.Deserialize<Submission>(File.ReadAllText(file), read) ?? throw new Failure("empty file");
            submission.Check(id, allowLocal);

            if (previous.TryGetValue(id, out var old) &&
                old["commit"]?.GetValue<string>() == submission.Commit &&
                old["source"]?.GetValue<string>() == submission.Source)
            {
                Console.WriteLine($"{id}: unchanged");
                entries.Add(old.DeepClone().AsObject());
                continue;
            }

            Console.WriteLine($"{id}: building {submission.Source} at {submission.Commit[..10]}");
            var entry = BuildOne(id, submission, outDir);

            // a version's zip is never replaced, a new commit needs a new version
            if (previous.TryGetValue(id, out old) && old["version"]?.GetValue<string>() == entry["version"]!.GetValue<string>())
                throw new Failure($"the commit changed but the version is still {entry["version"]}. Bump the version in addon.json.");

            entries.Add(entry);
        }
        catch (Exception ex) when (ex is Failure or JsonException)
        {
            Console.Error.WriteLine($"{id}: {ex.Message}");
            failed = true;
        }
    }

    if (failed) throw new Failure("some addons failed, no catalog written");

    var catalog = new JsonObject
    {
        ["version"] = 1,
        ["addons"] = new JsonArray(entries.Select(e => (JsonNode)e).ToArray()),
    };
    File.WriteAllText(Path.Combine(outDir, "catalog.json"), catalog.ToJsonString(json) + "\n");
    Console.WriteLine($"wrote {Path.Combine(outDir, "catalog.json")} with {entries.Count} addon(s), not signed yet");
    return 0;
}

JsonObject BuildOne(string id, Submission submission, string outDir)
{
    var work = Path.Combine(Path.GetTempPath(), $"daybreak-addon-{id}-{Guid.NewGuid():N}");
    var src = Path.Combine(work, "src");
    var publish = Path.Combine(work, "out");
    try
    {
        // exactly the reviewed commit, nothing newer
        Directory.CreateDirectory(src);
        Run("git", ["init", "-q"], src);
        Run("git", ["fetch", "-q", "--depth", "1", submission.Source, submission.Commit], src);
        Run("git", ["checkout", "-q", "FETCH_HEAD"], src);

        var project = Path.GetFullPath(Path.Combine(src, submission.Project));
        if (!project.StartsWith(Path.GetFullPath(src) + Path.DirectorySeparatorChar) || !File.Exists(project))
            throw new Failure($"project {submission.Project} not found in the repo");
        Run("dotnet", ["publish", project, "-c", "Release", "-o", publish, "--nologo", "-v", "quiet"], src);

        var manifestPath = Path.Combine(publish, "addon.json");
        if (!File.Exists(manifestPath)) throw new Failure("the build output has no addon.json");
        var manifest = JsonNode.Parse(File.ReadAllText(manifestPath).TrimStart('﻿'))?.AsObject() ?? throw new Failure("addon.json is empty");

        string? Text(string key) => manifest.FirstOrDefault(p => p.Key.Equals(key, StringComparison.OrdinalIgnoreCase)).Value?.GetValue<string>();
        if (!string.Equals(Text("id"), id, StringComparison.OrdinalIgnoreCase))
            throw new Failure($"addon.json says its id is \"{Text("id")}\", the file in addons/ is \"{id}.json\"");
        var version = Text("version");
        if (string.IsNullOrWhiteSpace(version) || !Regex.IsMatch(version, @"^[0-9A-Za-z.+-]{1,50}$"))
            throw new Failure("addon.json needs a version like 1.0.0");
        var entryDll = Path.Combine(publish, Text("entry") ?? "");
        if (!File.Exists(entryDll)) throw new Failure($"the entry DLL {Text("entry")} isn't in the build output");
        var sdk = SdkVersion(entryDll) ?? throw new Failure("the entry DLL doesn't reference Daybreak.Sdk");

        // the zip is what users install, debug symbols left out
        var zipName = $"{id}/{version}.zip";
        var zipPath = Path.Combine(outDir, "addons", id, $"{version}.zip");
        Directory.CreateDirectory(Path.GetDirectoryName(zipPath)!);
        if (File.Exists(zipPath)) File.Delete(zipPath);
        using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            foreach (var path in Directory.GetFiles(publish, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
                if (!path.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase))
                    zip.CreateEntryFromFile(path, Path.GetRelativePath(publish, path).Replace('\\', '/'), CompressionLevel.Optimal);

        var entry = new JsonObject
        {
            ["id"] = id,
            ["name"] = Text("name") ?? id,
            ["author"] = Text("author"),
            ["version"] = version,
            ["description"] = Text("description"),
            ["sdk"] = $"{sdk.Major}.{sdk.Minor}.{Math.Max(sdk.Build, 0)}",
            ["url"] = BaseUrl + zipName,
            ["sha256"] = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(zipPath))).ToLowerInvariant(),
            ["source"] = submission.Source,
            ["commit"] = submission.Commit,
        };
        if (manifest.FirstOrDefault(p => p.Key.Equals("platforms", StringComparison.OrdinalIgnoreCase)).Value is JsonArray platforms)
            entry["platforms"] = platforms.DeepClone();
        Console.WriteLine($"{id}: {version}, SDK {entry["sdk"]}, {new FileInfo(zipPath).Length / 1024} KB");
        return entry;
    }
    finally
    {
        try { Directory.Delete(work, recursive: true); } catch { }
    }
}

// Which Daybreak.Sdk the DLL was built against, read without loading it, like Daybreak does
static Version? SdkVersion(string path)
{
    using var stream = File.OpenRead(path);
    using var pe = new PEReader(stream);
    var metadata = pe.GetMetadataReader();
    foreach (var handle in metadata.AssemblyReferences)
    {
        var reference = metadata.GetAssemblyReference(handle);
        if (metadata.GetString(reference.Name) == "Daybreak.Sdk") return reference.Version;
    }
    return null;
}

static void Run(string file, string[] arguments, string directory)
{
    var info = new ProcessStartInfo(file) { WorkingDirectory = directory, RedirectStandardOutput = true, RedirectStandardError = true };
    foreach (var a in arguments) info.ArgumentList.Add(a);
    using var process = Process.Start(info) ?? throw new Failure($"couldn't start {file}");
    var output = process.StandardOutput.ReadToEndAsync();
    var error = process.StandardError.ReadToEndAsync();
    process.WaitForExit();
    if (process.ExitCode != 0)
        throw new Failure($"{file} {arguments[0]} failed:\n{output.Result}{error.Result}".TrimEnd());
}

static async Task<JsonNode?> LoadCatalog(string source)
{
    if (!source.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        return JsonNode.Parse(File.ReadAllText(source));
    using var http = new HttpClient();
    var response = await http.GetAsync(source);
    // no catalog online yet, everything gets built
    if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
    response.EnsureSuccessStatusCode();
    return JsonNode.Parse(await response.Content.ReadAsStringAsync());
}

// ---- sign ----

int Sign(string catalogPath, string? keyFile)
{
    var pem = keyFile != null ? File.ReadAllText(keyFile) : Environment.GetEnvironmentVariable("DAYBREAK_CATALOG_KEY");
    if (string.IsNullOrWhiteSpace(pem)) throw new Failure("no key: set DAYBREAK_CATALOG_KEY or pass --key <file>");

    using var key = ECDsa.Create();
    key.ImportFromPem(pem);
    // the exact bytes Daybreak downloads are signed, so nothing may change the file after this
    var signature = key.SignData(File.ReadAllBytes(catalogPath), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    File.WriteAllText(catalogPath + ".sig", Convert.ToBase64String(signature) + "\n");
    Console.WriteLine($"wrote {catalogPath}.sig");
    return 0;
}

// ---- keygen ----

int Keygen(string privatePath, string publicPath)
{
    if (File.Exists(privatePath)) throw new Failure($"{privatePath} already exists, not overwriting a key");
    using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(privatePath))!);
    File.WriteAllText(privatePath, key.ExportPkcs8PrivateKeyPem() + "\n");
    File.WriteAllText(publicPath, Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()) + "\n");
    Console.WriteLine($"private key: {privatePath} (keep it secret, it goes in the GitHub secret DAYBREAK_CATALOG_KEY)");
    Console.WriteLine($"public key:  {publicPath} (goes into Daybreak)");
    return 0;
}

// addons/<id>.json: where an addon's reviewed source is
record Submission(string Source, string Commit, string Project)
{
    public void Check(string id, bool allowLocal)
    {
        if (!Regex.IsMatch(id, @"^[A-Za-z0-9][A-Za-z0-9._-]{0,99}$")) throw new Failure("the file name isn't a valid addon id");
        if (!allowLocal && !Source.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) throw new Failure("source must be an https git URL");
        if (!Regex.IsMatch(Commit, "^[0-9a-f]{40}$")) throw new Failure("commit must be a full 40-character commit hash");
        if (string.IsNullOrWhiteSpace(Project) || Path.IsPathRooted(Project)) throw new Failure("project must be a path inside the repo");
    }
}

class Failure(string message) : Exception(message);

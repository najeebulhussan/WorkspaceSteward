using System.Text.Json;
using System.Text.RegularExpressions;

namespace Steward;

public static class ToolStorage
{
    public static bool PackageCache(string path) => Path.GetFileName(path).ToLowerInvariant() is "npm-cache" or "v3-cache"
        || path.EndsWith(@"\pip\Cache", StringComparison.OrdinalIgnoreCase);
    public static string[] Locations()
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var paths = new List<string>
        {
            Path.Combine(home, ".ollama", "models"), Path.Combine(home, ".lmstudio", "models"),
            Path.Combine(home, ".cache", "lm-studio", "models"),
            Path.Combine(home, ".cache", "huggingface", "hub"),
            Path.Combine(home, ".codex", "worktrees"),
            Path.Combine(local, "npm-cache"), Path.Combine(local, "pip", "Cache"), Path.Combine(local, "NuGet", "v3-cache"),
            Path.Combine(local, "Docker", "wsl"), Path.Combine(local, "wsl")
        };
        foreach (var key in new[] { "OLLAMA_MODELS", "HF_HUB_CACHE", "HF_HOME" })
            if (Environment.GetEnvironmentVariable(key) is { Length: > 0 } path && Path.IsPathFullyQualified(path))
                paths.Add(key == "HF_HOME" ? Path.Combine(path, "hub") : path);
        string packages = Path.Combine(local, "Packages");
        try
        {
            Storage.Local(packages);
            foreach (string package in Directory.EnumerateDirectories(packages))
            {
                string folder = Path.Combine(package, "LocalState");
                if (!Storage.Unsafe(File.GetAttributes(package)) && Directory.Exists(folder) &&
                    !Storage.Unsafe(File.GetAttributes(folder)) && File.Exists(Path.Combine(folder, "ext4.vhdx")))
                    paths.Add(folder);
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { }
        return paths.Where(p =>
        {
            try { return Directory.Exists(Storage.Local(p)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
        }).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public static bool Model(Finding f) => f.Kind is "Model" or "LM Studio" or "Hugging Face" or "Ollama";

    internal static Finding? Identify(FileInfo f)
    {
        string path = f.FullName;
        bool Has(string text) => path.Contains(text, StringComparison.OrdinalIgnoreCase);
        var ext = f.Extension.ToLowerInvariant();
        if (ext == ".vhdx")
        {
            string kind = Has(@"\docker\") ? "Docker disk" : Has(@"\wsl\") || f.Name.Equals("ext4.vhdx", StringComparison.OrdinalIgnoreCase)
                ? "WSL disk" : "Virtual disk";
            var allocation = Storage.Allocation(path);
            string host = allocation.unknown || allocation.shared ? "unknown or shared" : Storage.Size(allocation.bytes);
            return new(path, kind, $"Host allocation {host}. Guest free space unknown. Manage through its owner. Never delete the disk directly.", f.Length);
        }
        if (ext is ".partial" or ".part" or ".crdownload" or ".incomplete" || f.Name.Contains("-partial-", StringComparison.OrdinalIgnoreCase))
            return new(path, "Download", "Incomplete or active download. Check the owning application before taking action.", f.Length);
        if (Has(@"\blobs\") && Regex.IsMatch(f.Name, @"^sha256-[a-f0-9]{64}$", RegexOptions.IgnoreCase))
            return new(path, "Ollama", "Content-addressed blob. Ownership unknown.", f.Length);
        if ((Has(@"\models--") || Has(@"\huggingface\")) && (Has(@"\blobs\") || Has(@"\snapshots\")))
            return new(path, "Hugging Face", "Repository cache. Snapshots may share a blob. Keep all references intact.", f.Length);
        if (ext is not (".gguf" or ".onnx" or ".safetensors" or ".ckpt" or ".pt" or ".ggml" or ".tflite")) return null;
        string label = Has(@"\.lmstudio\") || Has(@"\lm-studio\") ? "LM Studio" : "Model";
        var quant = Regex.Match(f.Name, @"(?i)\b(?:I?Q[0-9][A-Z0-9_]*|BF16|F16|F32)\b");
        return new(path, label, $"{ext[1..].ToUpperInvariant()} {quant.Value} · Model or checkpoint. Runtime use unknown.", f.Length);
    }

    internal static void ResolveModels(List<Finding> findings, List<FileInfo> manifests, CancellationToken token)
    {
        Dictionary<string, HashSet<string>> owners = new(StringComparer.OrdinalIgnoreCase);
        foreach (var f in manifests)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (f.Length > 512 * 1024) continue;
                using var stream = File.OpenRead(Storage.Local(f.FullName));
                if (stream.Length != f.Length) continue;
                using var document = JsonDocument.Parse(stream);
                var node = document.RootElement;
                if (node.ValueKind != JsonValueKind.Object) continue;
                int index = f.FullName.LastIndexOf(@"\manifests\", StringComparison.OrdinalIgnoreCase);
                string basePath = f.FullName[..index];
                string owner = f.FullName[(index + 11)..];
                void Track(JsonElement item)
                {
                    if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("digest", out var digest) ||
                        digest.ValueKind != JsonValueKind.String || digest.GetString() is not string value ||
                        !Regex.IsMatch(value, "^sha256:[a-f0-9]{64}$")) return;
                    var path = Path.Combine(basePath, "blobs", value.Replace(':', '-'));
                    if (!owners.TryGetValue(path, out var refs)) owners[path] = refs = [];
                    refs.Add(owner);
                }
                if (node.TryGetProperty("config", out var config)) Track(config);
                if (node.TryGetProperty("layers", out var layers) && layers.ValueKind == JsonValueKind.Array)
                    foreach (var item in layers.EnumerateArray()) Track(item);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            { findings.Add(new(f.FullName, "Inventory", "Manifest unreadable. Some model references may be missing.")); }
        }
        for (int i = 0; i < findings.Count; i++)
        {
            var f = findings[i];
            if (f.Kind == "Ollama" && owners.TryGetValue(f.Path, out var refs))
                findings[i] = f with { Detail = $"{refs.Count} observed model references · {string.Join(", ", refs.Take(5))}" };
        }
    }

    public static List<Finding> CheckCopies(Report report, CancellationToken token = default, IProgress<string>? progress = null)
    {
        List<Finding> matches = [];
        foreach (var group in report.Findings.Where(f => Model(f) && f.Bytes > 0).GroupBy(f => f.Bytes).Where(g => g.Count() > 1))
        {
            Dictionary<string, List<Finding>> hashes = [];
            foreach (var f in group)
            {
                token.ThrowIfCancellationRequested();
                progress?.Report("Checking " + Path.GetFileName(f.Path));
                try
                {
                    var info = new FileInfo(f.Path);
                    if (info.Length != f.Bytes) throw new IOException();
                    string hash = Compare.Fingerprint(info, token);
                    if (!hashes.TryGetValue(hash, out var files)) hashes[hash] = files = [];
                    files.Add(f);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { matches.Add(f with { Kind = "Unverified", Detail = "Changed or unavailable. Rescan." }); }
            }
            foreach (var (hash, files) in hashes.Where(kv => kv.Value.Count > 1))
            {
                foreach (var f in files)
                {
                    var storage = Storage.Allocation(f.Path);
                    var label = storage.shared ? "Hard-linked" : storage.unknown ? "Allocation unknown" : "Individual file";
                    matches.Add(f with { Kind = "Match", Detail = $"{files.Count} matching paths · {label} · SHA-256 {hash}" });
                }
            }
        }
        return matches;
    }
}

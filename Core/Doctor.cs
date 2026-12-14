using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Steward;

public static class Doctor
{
    const int MaxJson = 16 * 1024 * 1024;
    static byte[] Read(string path, int limit = MaxJson)
    {
        using var stream = File.OpenRead(Storage.Local(path));
        if (stream.Length > limit) throw new IOException("Metadata too large to inspect.");
        byte[] bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    static bool Matches(JsonElement pkg, JsonElement dependencyLock)
    {
        if (pkg.ValueKind != JsonValueKind.Object || dependencyLock.ValueKind != JsonValueKind.Object ||
            !dependencyLock.TryGetProperty("packages", out var packages) || packages.ValueKind != JsonValueKind.Object ||
            !packages.TryGetProperty("", out var root) || root.ValueKind != JsonValueKind.Object) return false;
        foreach (string section in new[] { "dependencies", "devDependencies", "optionalDependencies", "peerDependencies" })
        {
            bool declared = pkg.TryGetProperty(section, out var a);
            bool recorded = root.TryGetProperty(section, out var b);
            if (declared != recorded || declared && !JsonElement.DeepEquals(a, b)) return false;
        }
        return true;
    }

    public static IEnumerable<Finding> Node(string path, HashSet<string> names)
    {
        List<Finding> results = [];
        try
        {
            using var pkg = JsonDocument.Parse(Read(Path.Combine(path, "package.json"), 1024 * 1024));
            var root = pkg.RootElement;
            string manager = "unknown";
            if (root.TryGetProperty("packageManager", out var declared) && declared.ValueKind == JsonValueKind.String)
            {
                string candidate = declared.GetString()!.Split('@')[0];
                if (candidate is "yarn" or "npm" or "pnpm" or "bun") manager = candidate;
            }
            if (root.TryGetProperty("scripts", out var scripts) && scripts.ValueKind == JsonValueKind.Object &&
                scripts.EnumerateObject().Any(s => s.Name is "preinstall" or "postinstall" or "install" or "prepare"))
                results.Add(new(path, "Node", "Install hooks declared. Inspect scripts before any dependency installation."));
            if (names.Contains("package-lock.json"))
            {
                using var dependencyLock = JsonDocument.Parse(Read(Path.Combine(path, "package-lock.json")));
                if (!Matches(root, dependencyLock.RootElement))
                    results.Add(new(path, "Node", "npm lock metadata is older, incomplete or differs from package.json. Review changes before resolving dependencies."));
                if (manager is "pnpm" or "yarn" or "bun")
                    results.Add(new(path, "Node", $"packageManager declares {manager}, but an npm lock is present. Check CI for the intended manager."));
            }
            else if (!names.Overlaps(["yarn.lock", "bun.lock", "bun.lockb", "pnpm-lock.yaml", "npm-shrinkwrap.json"]) &&
                manager is "npm" or "unknown" && (root.TryGetProperty("dependencies", out _) || root.TryGetProperty("devDependencies", out _)))
                results.Add(new(path, "npm lock", "No local lockfile. Check for a parent workspace first. Recover only from a trusted copy with identical package.json and matching npm dependencies."));
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or InvalidOperationException)
        { results.Add(new(path, "Node", "Invalid, linked, unreadable or oversized package metadata. Review package.json and lockfile.")); }
        return results;
    }

    public static Finding? Python(string path)
    {
        if (!File.Exists(Path.Combine(path, "Scripts", "python.exe")))
            return new(path, "Python", "Missing Windows interpreter. Create a fresh environment beside the original using trusted Python.");
        try
        {
            string config = System.Text.Encoding.UTF8.GetString(Read(Path.Combine(path, "pyvenv.cfg"), 32768));
            var home = Regex.Match(config, @"(?im)^home\s*=\s*(.+)$").Groups[1].Value.Trim();
            if (!Regex.IsMatch(home, @"^[a-zA-Z]:\\") || home.Contains("..") || new DriveInfo(home[..3]).DriveType != DriveType.Fixed ||
                !File.Exists(Path.Combine(home, "python.exe")))
                return new(path, "Python", "Base Python path is missing or could not be verified. Rebuild alongside this environment.");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        { return new(path, "Python", "Cannot verify pyvenv.cfg. A parallel environment preserves the original."); }
        return null;
    }

    public static string RecoverLock(string project, string donor)
    {
        project = Storage.Local(project);
        donor = Storage.Local(donor);
        var names = Directory.EnumerateFileSystemEntries(project).Select(p => Path.GetFileName(p)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!Node(project, names).Any(f => f.Kind == "npm lock")) throw new IOException("Project no longer qualifies for lockfile recovery.");
        var original = Read(Path.Combine(project, "package.json"), 1024 * 1024);
        if (!original.SequenceEqual(Read(Path.Combine(donor, "package.json"), 1024 * 1024)))
            throw new IOException("Project manifests differ. Nothing copied.");
        byte[] bytes = Read(Path.Combine(donor, "package-lock.json"));
        using var pkg = JsonDocument.Parse(original);
        using var dependencyLock = JsonDocument.Parse(bytes);
        if (!Matches(pkg.RootElement, dependencyLock.RootElement))
            throw new IOException("Dependency declarations do not match. Nothing copied.");
        string destination = Path.Combine(project, "package-lock.json");
        string temp = destination + "." + Guid.NewGuid().ToString("N") + ".partial";
        using (var file = File.Open(temp, FileMode.CreateNew, FileAccess.Write)) file.Write(bytes);
        if (!bytes.SequenceEqual(Read(temp)) || !original.SequenceEqual(Read(Path.Combine(project, "package.json"))))
            throw new IOException("Project changed or copy verification failed.");
        File.Move(temp, destination);
        return destination;
    }

    public static async Task<string> CreateEnvironment(string environment, string interpreter, CancellationToken token)
    {
        string old = Storage.Local(environment);
        string python = Storage.Local(interpreter);
        if (!File.Exists(Path.Combine(old, "pyvenv.cfg")) || !Path.GetFileName(python).Equals("python.exe", StringComparison.OrdinalIgnoreCase)
            || Storage.Within(python, old)) throw new IOException("Choose a trusted base python.exe outside this environment.");
        var parent = Directory.GetParent(old) ?? throw new IOException("Choose an environment folder.");
        string destination = Path.Combine(parent.FullName, ".venv-recovery-" + Guid.NewGuid().ToString("N")[..12]);
        if (Directory.Exists(destination) || File.Exists(destination)) throw new IOException("Destination exists.");
        var start = new ProcessStartInfo(python)
        {
            CreateNoWindow = true, UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(python)!,
            ArgumentList = { "-I", "-S", "-m", "venv", "--without-pip", destination }
        };
        token.ThrowIfCancellationRequested();
        using var process = Process.Start(start) ?? throw new IOException("Python could not start.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(true);
            throw new IOException("Environment creation stopped. Inspect " + destination);
        }
        if (process.ExitCode != 0 || Python(destination) != null)
            throw new IOException("Environment verification failed. Original preserved. Inspect " + destination);
        return destination;
    }

    public static bool Diagnostic(Finding f) => f.Kind is "Node" or "Python" or "npm lock" or "Skipped" or "Inventory" or "Git";
}

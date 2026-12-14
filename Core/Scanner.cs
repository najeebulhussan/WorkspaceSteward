using System.Text.RegularExpressions;

namespace Steward;

public static class Scanner
{
    static readonly HashSet<string> Manifests = new(StringComparer.OrdinalIgnoreCase)
    { "package.json", "pyproject.toml", "requirements.txt", "Cargo.toml", "go.mod", "composer.json",
      "pubspec.yaml", "pom.xml", "build.gradle", "build.gradle.kts", "setup.py", "Gemfile", ".git" };
    static readonly HashSet<string> Outputs = new(StringComparer.OrdinalIgnoreCase)
    { "node_modules", ".next", ".nuxt", ".venv", ".gradle", ".dart_tool", "__pycache__", ".pytest_cache",
      ".mypy_cache", ".ruff_cache", ".turbo", ".parcel-cache", ".vite", ".angular", ".tox" };
    static bool Source(string extension) => extension.ToLowerInvariant() is
        ".py" or ".js" or ".jsx" or ".ts" or ".tsx" or ".cs" or ".java" or ".go" or ".rs" or ".c"
        or ".cpp" or ".dart" or ".php" or ".kt" or ".vue" or ".svelte" or ".html" or ".ipynb" or ".sql";
    static bool Manifest(FileSystemInfo f) => Manifests.Contains(f.Name) ||
        f.Extension.ToLowerInvariant() is ".csproj" or ".sln" or ".slnx" or ".fsproj";
    static bool Generated(string name, HashSet<string> siblings) =>
        Outputs.Contains(name) ||
        (name.Equals("target", StringComparison.OrdinalIgnoreCase) &&
            (siblings.Contains("Cargo.toml") || siblings.Contains("pom.xml"))) ||
        (name.ToLowerInvariant() is "obj" or "bin" && siblings.Any(n => n.EndsWith("proj", StringComparison.OrdinalIgnoreCase))) ||
        (name.Equals("build", StringComparison.OrdinalIgnoreCase) &&
            (siblings.Contains("pubspec.yaml") || siblings.Contains("build.gradle") || siblings.Contains("build.gradle.kts")));

    internal static bool Protected(FileInfo file) =>
        file.Name.StartsWith(".env", StringComparison.OrdinalIgnoreCase) ||
        file.Extension.ToLowerInvariant() is ".db" or ".sqlite" or ".sqlite3" or ".pem" or ".key" or ".pfx"
        or ".ipynb" or ".sql" or ".gguf" or ".onnx" or ".safetensors" or ".ckpt" or ".pt" or ".pth";

    public static Report Scan(IEnumerable<string> inputs, CancellationToken token = default, IProgress<string>? progress = null)
    {
        List<Project> projects = [];
        var map = new SpaceMap();
        List<Finding> findings = [];
        List<FileInfo> manifests = [];
        List<string> roots = [];
        int skipped = 0, count = 0;
        foreach (var path in inputs.Select(Storage.Local).OrderBy(p => p.Length))
        {
            if (!Directory.Exists(path)) throw new IOException("Select a folder: " + path);
            if (!roots.Any(r => Storage.Within(path, r))) roots.Add(path);
        }
        if (roots.Count == 0) throw new ArgumentException("Choose at least one folder.");
        var todo = new Stack<(string path, Project? owner, Output? output, bool git, int depth)>();
        foreach (var root in roots) todo.Push((root, null, null, false, 0));
        void Skip(string path, Output? output)
        {
            if (output != null) output.Unknown++;
            if (++skipped <= 100) findings.Add(new(path, "Skipped", "Unavailable, linked or offline. Totals are partial."));
        }
        while (todo.TryPop(out var job))
        {
            token.ThrowIfCancellationRequested();
            var (path, owner, output, git, depth) = job;
            if (count++ % 128 == 0) progress?.Report($"Scanning {count:N0} folders   ·   {Path.GetFileName(path)}");
            FileSystemInfo[] entries;
            try { entries = new DirectoryInfo(path).GetFileSystemInfos(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Skip(path, output); continue; }
            var names = entries.Select(f => f.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var folder = map.Visit(path);
            bool inspect = output == null && !git;
            if (inspect && (owner == null || entries.Any(Manifest) ||
                (depth == 1 && owner.Kind == "Folder" && (entries.Any(e => Source(e.Extension)) || names.Contains("src")))))
            {
                owner = new(path);
                projects.Add(owner);
                var marker = entries.FirstOrDefault(f => f.Name.Equals(".git", StringComparison.OrdinalIgnoreCase));
                if (marker != null)
                {
                    owner.Kind = marker is FileInfo ? "Git link" : "Git";
                    if (marker is DirectoryInfo && !Storage.Unsafe(marker.Attributes))
                    {
                        try
                        {
                            string head = Path.Combine(marker.FullName, "HEAD");
                            var file = new FileInfo(head);
                            if (file.Exists && !Storage.Unsafe(file.Attributes) && file.Length <= 512 &&
                                Regex.IsMatch(File.ReadAllText(head).Trim(), @"^([a-fA-F0-9]{40}|[a-fA-F0-9]{64})$"))
                                owner.Kind = "Detached HEAD";
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Skip(marker.FullName, null); }
                    }
                }
                else if (entries.Any(Manifest)) owner.Kind = "Project";
            }
            var project = owner!;
            if (depth == 0 && Outputs.Contains(Path.GetFileName(path)))
            {
                output = new(path);
                project.Outputs.Add(output);
                inspect = false;
            }
            if (inspect)
            {
                if (names.Contains("package.json")) findings.AddRange(Doctor.Node(path, names));
                var locks = new[] { "package-lock.json", "pnpm-lock.yaml", "yarn.lock", "bun.lock", "bun.lockb" }.Where(names.Contains).ToArray();
                if (names.Contains("package.json") && locks.Length > 1)
                    findings.Add(new(path, "Node", $"Conflicting locks ({string.Join(", ", locks)}). Check packageManager and CI before reinstalling."));
                if (names.Contains("package.json") && !names.Contains("node_modules") && locks.Length > 0 && !names.Contains(".pnp.cjs"))
                    findings.Add(new(path, "Node", "No local node_modules. Check for a workspace install before restoring dependencies."));
            }
            if (!git && names.Contains("pyvenv.cfg") && Doctor.Python(path) is Finding python)
                findings.Add(python);
            foreach (var item in entries)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    if (Storage.Unsafe(item.Attributes)) { Skip(item.FullName, output); continue; }
                    bool isGit = item.Name.Equals(".git", StringComparison.OrdinalIgnoreCase);
                    if (item is DirectoryInfo)
                    {
                        var child = output;
                        if (inspect && Generated(item.Name, names))
                        {
                            child = new(item.FullName);
                            project.Outputs.Add(child);
                        }
                        if (isGit && child != null) child.Sensitive++;
                        todo.Push((item.FullName, project, child, git || isGit, depth + 1));
                        continue;
                    }
                    var f = (FileInfo)item;
                    folder.AddFile(f);
                    project.Bytes += f.Length;
                    project.Files++;
                    if (output != null)
                    {
                        output.Bytes += f.Length;
                        output.Files++;
                        if (Protected(f) || isGit) output.Sensitive++;
                        var (bytes, shared, unknown) = Storage.Allocation(f.FullName);
                        if (shared) output.Shared++;
                        else if (unknown) output.Unknown++;
                        else
                        {
                            output.Allocated += bytes;
                            if (Cleanup.Recognized(output.Path, Path.GetRelativePath(output.Path, f.FullName)))
                                output.CacheBytes += bytes;
                        }
                    }
                    if (git || isGit) continue;
                    if (f.FullName.Contains(@"\manifests\", StringComparison.OrdinalIgnoreCase) && f.Extension == "")
                        manifests.Add(f);
                    if (ToolStorage.Identify(f) is Finding tool)
                        findings.Add(tool);
                    else if (inspect && Protected(f))
                        findings.Add(new(f.FullName, "Protected", "Potential credentials, local data or unique work.", f.Length));
                    else if (inspect && f.Extension.ToLowerInvariant() is ".zip" or ".7z" or ".tar" or ".rar")
                        findings.Add(new(f.FullName, "Archive", "Contents not inspected. Keep until independently checked.", f.Length));
                    if (inspect && Source(f.Extension))
                    {
                        if (project.Sources.Count < 2000) project.Sources.Add(Path.GetRelativePath(project.Path, f.FullName));
                        if (project.LatestSourceUtc == null || project.LatestSourceUtc < f.LastWriteTimeUtc)
                            project.LatestSourceUtc = f.LastWriteTimeUtc;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Skip(item.FullName, output); }
            }
        }
        projects.RemoveAll(p => p.Files == 0 && p.Kind == "Folder");
        Group(projects);
        GitReview.Inspect(projects, findings, token);
        ToolStorage.ResolveModels(findings, manifests, token);
        token.ThrowIfCancellationRequested();
        map.Finish();
        foreach (var cache in map.Roots.Where(r => ToolStorage.PackageCache(r.Path)))
            findings.Add(new(cache.Path, "Package cache", $"Shared download cache. Inspect {cache.Files:N0} files in Storage explorer and manage with the owning package manager.", cache.Bytes));
        return new(projects.OrderByDescending(p => p.Bytes).ToList(), findings.OrderByDescending(f => f.Bytes).ToList(), skipped) { Map = map };
    }

    static void Group(List<Project> projects)
    {
        var suffix = new Regex(@"(?:[\s_.-]+(?:copy|final|backup|old|new|codex|agent|v?\d+|\(\d+\)))+$", RegexOptions.IgnoreCase);
        Dictionary<string, Project> signatures = new(StringComparer.OrdinalIgnoreCase);
        foreach (var p in projects)
        {
            var key = suffix.Replace(p.Name, "");
            if (key.Length < 2) key = p.Name;
            p.Identity = key;
            if (p.Sources.Count < 3 || p.Sources.Count >= 2000) continue;
            var signature = string.Join('|', p.Sources.Order(StringComparer.OrdinalIgnoreCase));
            if (signatures.TryGetValue(signature, out var sibling)) p.Identity = sibling.Identity;
            else signatures[signature] = p;
        }
        foreach (var family in projects.GroupBy(p => p.Identity, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
            foreach (var p in family) p.Family = $"{family.Key} · {family.Count()}";
    }
}

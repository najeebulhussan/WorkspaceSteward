using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text.Json;
using Steward;

var sandbox = Directory.CreateTempSubdirectory("steward-check-");
int passed = 0;
void Assert(bool success, string title)
{
    if (!success) throw new Exception("Failed: " + title);
    Console.WriteLine($"PASS  {++passed}   {title}");
}
void Reject<T>(Action test, string title) where T : Exception
{
    try { test(); }
    catch (T) { Assert(true, title); return; }
    throw new Exception("Expected rejection: " + title);
}
string At(string name) => Path.Combine(sandbox.FullName, name);
string Write(string name, string value)
{
    var file = At(name);
    Directory.CreateDirectory(Path.GetDirectoryName(file)!);
    File.WriteAllText(file, value);
    return file;
}
try
{
    foreach (var name in new[] { "Atlas", "Atlas - final", "Atlas (2)", "Atlas-copy", "Atlas-v2" })
    {
        Write($"work/{name}/package.json", "{}");
        Write($"work/{name}/app.ts", "const v = 1;");
    }
    Write("work/Atlas - final/app.ts", "const v = 2;");
    Write("work/Atlas - final/migrations/001.sql", "unique");
    Write("work/Atlas (2)/.env", "private_test_value");
    Write("work/Atlas (2)/.gitignore", "*.db");
    Write("work/Atlas (2)/local.db", "precious");
    Write("work/Atlas/.git/HEAD", new string('a', 40));
    Write("work/Atlas/agent/.git", "gitdir: ../elsewhere");
    Write("work/Atlas/agent/wip.py", "wip");
    Write("work/Atlas/.venv/pyvenv.cfg", "missing");
    Write("work/Atlas/yarn.lock", "lock");
    Write("work/Atlas/package-lock.json", "{}");
    Write("work/Atlas/weights.gguf", "model");
    Write("work/Atlas/node_modules/dep/package.json", "{}");
    Write("work/Atlas/.next/cache/output.bin", new string('a', 90000));
    var original = Write("work/Atlas/node_modules/shared.bin", new string('b', 16000));
    Assert(CreateHardLink(At("work/shared.bin"), original, IntPtr.Zero), "create hard link fixture");
    Write("work/Atlas-copy/.next/.env.local", "private");
    var root = At("work");
    var report = Scanner.Scan([root, At("work/Atlas")]);
    Assert(report.Skipped == 0 && report.Bytes == new DirectoryInfo(root).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length), "nested and overlapping roots counted once");
    Assert(report.Projects.Count(p => p.Family == "Atlas · 5") == 5, "five related copies");
    Assert(report.Map.Roots.Single().Bytes == report.Bytes && report.Map.Find(At("work/Atlas"))!.LargestBytes == 90000, "folder rollup and largest file across nested projects");
    Assert(report.Projects.Any(p => p.Kind == "Git link") && report.Projects.Any(p => p.Kind == "Detached HEAD"), "Git links and detached HEAD");
    Assert(report.Candidates.Any(o => o.Shared == 1 && o.Allocated < 16000), "shared allocation excluded");
    Assert(report.Findings.Any(f => f.Kind == "Node") && report.Findings.Any(f => f.Kind == "Python"), "environment diagnostics");
    Assert(report.Findings.Any(f => f.Kind == "Model") && report.Findings.Any(f => f.Path.EndsWith(".db")), "weights and ignored database");
    Assert(!JsonSerializer.Serialize(report).Contains("private_test_value"), "no file contents in report");
    Assert(report.Candidates.Single(o => o.Sensitive == 1).ReviewBytes == 0, "sensitive output withheld");
    var budget = report.Plan(1_000_000_000);
    Assert(budget.ForReview >= 90000 && budget.Shortfall > 0 && budget.Shortfall + budget.ForReview == budget.Goal, "review budget and shortfall");
    var diffs = Compare.Run(At("work/Atlas"), At("work/Atlas - final"));
    Assert(diffs.Any(d => d.Status == "Only right" && d.Relative.EndsWith(".sql")), "unique migration");
    Assert(diffs.Any(d => d.Status == "Changed" && d.Relative == "app.ts"), "same size change");
    Assert(diffs.Any(d => d.Status == "Identical" && d.Relative == "package.json"), "hash match");
    Assert(Recovery.ExportUnique(At("work/Atlas"), At("work/Atlas - final"), At("unique"), [@"migrations\001.sql"]) == 1 &&
        File.ReadAllText(At("unique/migrations/001.sql")) == "unique", "export unique work with relative paths");
    Reject<IOException>(() => Recovery.ExportUnique(At("work/Atlas"), At("work/Atlas - final"), At("wrong"), ["app.ts"]), "reject non-unique export");
    History.Record(report, At("history"));
    Write("work/Atlas/extra.txt", "new");
    var later = Scanner.Scan([root]);
    History.Record(later, At("history"));
    Assert(later.Projects.Single(p => p.Name == "Atlas").Change == 3, "SQLite growth baseline");
    var source = At("work/Atlas/.next");
    var zip = At("recovery.zip");
    var target = At("restored");
    Assert(Recovery.Archive(source, zip) == 1 && Recovery.Restore(zip, target) == 1 &&
        Compare.Run(source, target).Single().Status == "Identical", "verified archive and restore");
    Reject<IOException>(() => Recovery.Restore(zip, target), "no overwrite");
    Reject<IOException>(() => Recovery.Archive(source, Path.Combine(source, "test.zip")), "no recursive archive");
    Reject<IOException>(() => Recovery.Archive(At("work/Atlas"), At("repo.zip")), "Git metadata blocked");
    var stop = new CancellationToken(true);
    Reject<OperationCanceledException>(() => Scanner.Scan([root], stop), "scan cancellation");
    Reject<OperationCanceledException>(() => Recovery.Restore(zip, At("cancel"), stop), "restore cancellation");
    using (var update = ZipFile.Open(zip, ZipArchiveMode.Update))
    {
        update.GetEntry("data/0")!.Delete();
        using var stream = update.CreateEntry("data/0").Open();
        stream.Write(new byte[90000]);
    }
    Reject<InvalidDataException>(() => Recovery.Restore(zip, At("bad")), "damaged payload");
    using (var update = ZipFile.Open(zip, ZipArchiveMode.Update))
    {
        update.GetEntry("receipt.json")!.Delete();
        using var stream = update.CreateEntry("receipt.json").Open();
        JsonSerializer.Serialize(stream, new[] { new Recovery.Entry(@"..\escape", 90000, "bad") });
    }
    Reject<InvalidDataException>(() => Recovery.Restore(zip, At("outside")), "path traversal");
    Assert(!File.Exists(At("escape")) && !Directory.Exists(At("bad")) && !Directory.Exists(At("cancel")), "no failed destination published");
    string cache = "cleanup/__pycache__/";
    var good = Write(cache + "one.cpython-312.pyc", new string('a', 250000));
    var changed = Write(cache + "two.cpython-312.pyc", new string('b', 24000));
    var locked = Write(cache + "three.cpython-312.pyc", new string('c', 24000));
    var extra = Write(cache + "four.cpython-312.pyc", new string('d', 24000));
    File.WriteAllText(extra + ":note", "alternate stream");
    var protectedFile = Write(cache + "important.py", "unsaved work");
    var sharedCache = Write(cache + "five.cpython-312.pyc", new string('a', 8000));
    Assert(CreateHardLink(At("sibling.pyc"), sharedCache, IntPtr.Zero), "shared bytecode fixture");
    var output = Scanner.Scan([At("cleanup")]).Candidates.Single();
    var bad = Cleanup.Prepare(output, At("bad-clean.zip"));
    File.WriteAllText(bad.Archive, "changed");
    Reject<IOException>(() => bad.Apply(), "changed backup blocks cleanup");
    Assert(File.Exists(good), "source retained after invalid backup");
    var clean = Cleanup.Prepare(output, At("cache.zip"));
    Assert(clean.Items.Count == 3 && clean.Expected > 0, $"review excludes source, ADS and hard links ({clean.Items.Count} candidates)");
    File.WriteAllText(changed, new string('a', 24000));
    using (var held = File.OpenRead(locked))
    {
        var result = clean.Apply();
        Assert(result.Removed == 1 && result.Retained == 2 && File.Exists(result.Journal), "cleanup retains changed and locked files");
    }
    Assert(!File.Exists(good) && File.Exists(changed) && File.Exists(locked) && File.Exists(sharedCache) &&
        File.Exists(protectedFile) && File.ReadAllText(extra + ":note") == "alternate stream", "only approved file removed");
    Reject<IOException>(() => clean.Apply(), "single-use approval");
    Recovery.Restore(clean.Archive, At("recovered"));
    Assert(File.ReadAllText(At("recovered/one.cpython-312.pyc")) == new string('a', 250000), "restore original bytes after cleanup");
    Assert(Recovery.Verify(clean.Archive) == 6, "archive verification without restore");
    Write("trees/repo/.git/HEAD", "ref: refs/heads/main");
    Write("trees/repo/.git/worktrees/agent/HEAD", "ref: refs/heads/agent-change");
    Write("trees/repo/.git/worktrees/agent/locked", "active");
    Write("trees/repo/.git/worktrees/agent/gitdir", At("trees/agent/.git"));
    Write("trees/agent/.git", "gitdir: ../repo/.git/worktrees/agent");
    Assert(Scanner.Scan([At("trees/agent")]).Projects.Single().Kind == "Git link", "out-of-scope Git owner stays uninspected");
    var trees = Scanner.Scan([At("trees")]);
    Assert(trees.Projects.Any(p => p.Kind == "Worktree") && trees.Findings.Any(f => f.Kind == "Git" &&
        f.Detail.Contains("locked") && f.Detail.Contains("agent-change")), "worktree backlink, branch and lock");
    var digest = new string('a', 64);
    string manifest = "{\"layers\":[{\"digest\":\"sha256:" + digest + "\"}]}";
    Write("models/manifests/local/example/one/latest", manifest);
    Write("models/manifests/local/example/two/latest", manifest);
    Write("models/blobs/sha256-" + digest, "identical");
    Write("models/.lmstudio/models/example-Q4_K_M.gguf", "identical");
    Write("models/hub/models--test/blobs/checkpoint", "different");
    Write("models/Docker/wsl/docker_data.vhdx", "virtual");
    Write("models/ext4.vhdx", "linux");
    var modelScan = Scanner.Scan([At("models")]);
    Assert(modelScan.Findings.Any(f => f.Kind == "Ollama" && f.Detail.Contains("2 observed")), "two model references to one Ollama blob");
    Assert(modelScan.Findings.Any(f => f.Kind == "Hugging Face") && modelScan.Findings.Any(f => f.Kind == "LM Studio"), "model store layouts");
    Assert(ToolStorage.CheckCopies(modelScan).Count == 2, "cross-provider content verification");
    Assert(modelScan.Findings.Count(f => f.Kind is "Docker disk" or "WSL disk") == 2, "virtual disk detection");
    const string pkg = """{"dependencies":{"app":"1"},"scripts":{"prepare":"never execute"}}""";
    Write("node/app/package.json", pkg);
    Write("node/peer/package.json", pkg);
    Write("node/peer/package-lock.json", """{"packages":{"":{"dependencies":{"app":"2"}}}}""");
    var node = Scanner.Scan([At("node")]);
    Assert(node.Findings.Any(f => f.Kind == "npm lock") && node.Findings.Any(f => f.Detail.Contains("differs")) &&
        node.Findings.Any(f => f.Detail.Contains("hooks")), "npm lock drift and install hooks");
    Reject<IOException>(() => Doctor.RecoverLock(At("node/app"), At("node/peer")), "reject inconsistent npm lock");
    Write("node/peer/package-lock.json", """{"packages":{"":{"dependencies":{"app":"1"}}}}""");
    Assert(File.Exists(Doctor.RecoverLock(At("node/app"), At("node/peer"))), "recover matching missing npm lock");
    Reject<IOException>(() => Doctor.RecoverLock(At("node/app"), At("node/peer")), "do not replace existing lock");
    SpaceChecks.Run(sandbox.FullName, Assert, args);
    if (args.Length >= 2 && args[0] == "--python")
    {
        var recovered = await Doctor.CreateEnvironment(At("work/Atlas/.venv"), args[1], default);
        Assert(File.Exists(Path.Combine(recovered, "Scripts", "python.exe")) &&
            File.ReadAllText(At("work/Atlas/.venv/pyvenv.cfg")) == "missing", "parallel Python environment");
    }
    Console.WriteLine($"{passed} checks passed");
}
finally { sandbox.Delete(true); }

[DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode)]
static extern bool CreateHardLink(string path, string existing, IntPtr reserved);

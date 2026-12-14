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
    Console.WriteLine($"{passed} checks passed");
}
finally { sandbox.Delete(true); }

[DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode)]
static extern bool CreateHardLink(string path, string existing, IntPtr reserved);

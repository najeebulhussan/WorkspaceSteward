using System.Globalization;
using System.Text.Json;
using Steward;

var options = args.ToList();
bool json = options.Remove("--json");
bool privateScan = options.Remove("--no-history");
using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
const string help = """
Workspace Steward   /   local workspace analysis for Windows
  steward scan <folders...> [--no-history] [--json]
  steward compare <left> <right> [--json]
  steward plan <folders...> --goal 15GB [--drive C] [--cleanup-only] [--json]
  steward models <folders...> [--verify] [--json]
  steward doctor <folders...> [--json]
  steward tree <folders...> [--json]
  steward tools [--json]
  steward verify <archive.zip> [--json]
  steward space [--drive C] [--free 20GB] [--days 14] [--deep] [--json]

Plans show allocated bytes for review, never guaranteed savings.
Use the desktop for verified archive and restore. Reports include paths.
""";
string? Take(string name)
{
    int i = options.IndexOf(name);
    if (i < 0) return null;
    if (i + 1 == options.Count) throw new ArgumentException("Missing value for " + name);
    string value = options[i + 1];
    options.RemoveRange(i, 2);
    return value;
}
void Print(object result) => Console.WriteLine(JsonSerializer.Serialize(result));
try
{
    if (options.Count == 0 || options[0] is "help" or "--help" or "-h")
    {
        Console.WriteLine(help);
        return 0;
    }
    var command = options[0];
    options.RemoveAt(0);
    if (command == "space")
    {
        var volume = Take("--drive") ?? "C";
        var deep = options.Remove("--deep");
        var days = int.Parse(Take("--days") ?? "14", CultureInfo.InvariantCulture);
        var rawTarget = (Take("--free") ?? "20GB").ToUpperInvariant();
        if (options.Count > 0 || !rawTarget.EndsWith("GB") ||
            !decimal.TryParse(rawTarget[..^2], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var target) || target <= 0)
            throw new ArgumentException("Use space --drive C --free 20GB");
        var space = SpaceMaker.Scan(volume, checked((long)Math.Ceiling(target * 1_000_000_000)), stop.Token, deep: deep, days: days);
        if (json) Print(space);
        else
        {
            Console.WriteLine($"{space.Drive}  {Storage.Size(space.Free)} free of {Storage.Size(space.Capacity)}. Need {Storage.Size(space.Needed)} more.");
            foreach (var area in space.Areas)
                Console.WriteLine($"{area.Size,12} logical  {area.Review,12} candidate  {area.Next,-18} {area.Name}");
            Console.WriteLine($"Cache {Storage.Size(space.Cache)}. Movable {Storage.Size(space.Movable)}. Remaining gap {Storage.Size(space.Shortfall)}. Skipped {space.Skipped}. No changes made.");
        }
        return space.Skipped == 0 ? 0 : 2;
    }
    if (command == "compare" && options.Count == 2)
    {
        var diffs = Compare.Run(options[0], options[1], stop.Token);
        if (json) Print(diffs);
        else
        {
            foreach (var d in diffs.Where(d => d.Status != "Identical"))
                Console.WriteLine($"{d.Status,-12} {d.Relative} {(d.Protected ? "[protected]" : "")}");
            Console.WriteLine($"{diffs.Count} files inspected, {diffs.Count(d => d.Status == "Identical")} identical. Git and common generated folders excluded.");
        }
        return diffs.Any(d => d.Status == "Unverified") ? 2 : 0;
    }
    if (command == "verify" && options.Count == 1)
    {
        var count = Recovery.Verify(options[0], stop.Token);
        if (json) Print(new { verified = count });
        else Console.WriteLine($"{count} files verified.");
        return 0;
    }
    if (command == "tools" && options.Count == 0)
    {
        var paths = ToolStorage.Locations();
        if (json) Print(paths);
        else foreach (var p in paths) Console.WriteLine(p);
        return 0;
    }
    if (command is not ("scan" or "plan" or "doctor" or "models" or "tree")) throw new ArgumentException(help);
    bool verifyModels = command == "models" && options.Remove("--verify");
    bool cleanupOnly = command == "plan" && options.Remove("--cleanup-only");
    long goal = 0;
    string? drive = null;
    if (command == "plan")
    {
        string raw = Take("--goal")?.ToUpperInvariant() ?? "";
        drive = Take("--drive")?.TrimEnd(':');
        if (drive != null && (drive.Length != 1 || !char.IsAsciiLetter(drive[0]))) throw new ArgumentException("Expected a drive letter.");
        if (!raw.EndsWith("GB") || !decimal.TryParse(raw[..^2], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var gb)
            || gb <= 0) throw new ArgumentException("Use --goal 15GB");
        goal = checked((long)Math.Ceiling(gb * 1_000_000_000m));
    }
    if (options.Count == 0 || options.Any(s => s.StartsWith("--"))) throw new ArgumentException(help);
    var report = Scanner.Scan(options, stop.Token);
    if (command == "plan")
    {
        var plan = report.Plan(goal, drive, cleanupOnly);
        if (json) Print(new { plan.Goal, plan.ForReview, plan.Shortfall, plan.Items, report.Skipped });
        else
        {
            foreach (var item in plan.Items) Console.WriteLine($"{(cleanupOnly ? item.CacheSize : item.Review),12}   {item.Path}");
            Console.WriteLine($"{Storage.Size(plan.ForReview)} for review. Shortfall {Storage.Size(plan.Shortfall)}. Skipped {report.Skipped}. No changes made.");
        }
    }
    else if (command == "tree")
    {
        var folders = report.Map.Roots.SelectMany(r => r.Children.Prepend(r)).OrderByDescending(f => f.Bytes)
            .Select(f => new { f.Path, f.Bytes, f.Direct, f.Files, f.Largest, f.LargestBytes });
        if (json) Print(new { folders, report.Skipped });
        else foreach (var f in folders) Console.WriteLine($"{Storage.Size(f.Bytes),12} {f.Files,8}  {f.Path}  {f.Largest}");
    }
    else if (command is "models" or "doctor")
    {
        var findings = report.Findings.Where(f => command == "doctor" ? Doctor.Diagnostic(f) :
            ToolStorage.Model(f) || f.Kind is "Download" or "WSL disk" or "Docker disk" or "Virtual disk").ToList();
        if (verifyModels) findings.InsertRange(0, ToolStorage.CheckCopies(report, stop.Token));
        if (json) Print(new { findings, report.Skipped });
        else foreach (var f in findings) Console.WriteLine($"{f.Kind,-14} {f.Size,12}  {f.Path}   {f.Detail}");
        if (findings.Any(f => f.Kind == "Unverified")) return 2;
    }
    else
    {
        if (!privateScan) History.Record(report);
        if (json) Print(report);
        else
        {
            foreach (var p in report.Projects)
                Console.WriteLine($"{p.Size,12}  {p.BuildSize,12} generated  {p.Growth,12}  {p.Path}   {p.Family}");
            foreach (var f in report.Findings) Console.WriteLine($"{f.Kind,-12} {f.Path}   {f.Detail}");
            Console.WriteLine($"{Storage.Size(report.Bytes)} logical size. Skipped {report.Skipped}.");
        }
    }
    return report.Skipped == 0 ? 0 : 2;
}
catch (OperationCanceledException) { return 130; }
catch (Exception e)
{
    Console.Error.WriteLine(json ? JsonSerializer.Serialize(new { error = e.Message }) : e.Message);
    return 1;
}

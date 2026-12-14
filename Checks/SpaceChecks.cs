using Steward;

internal static class SpaceChecks
{
    public static void Run(string root, Action<bool, string> check, string[] args)
    {
        string source = Directory.CreateDirectory(Path.Combine(root, "Cache_Data")).FullName;
        string dumps = Directory.CreateDirectory(Path.Combine(root, "CrashDumps")).FullName;
        var disk = new DriveInfo(root[..3]);
        string Write(string folder, string file, int age)
        {
            string path = Path.Combine(folder, file);
            File.WriteAllText(path, new string('s', 64 * 1024));
            var time = DateTime.UtcNow.AddDays(-age);
            File.SetCreationTimeUtc(path, time);
            File.SetLastWriteTimeUtc(path, time);
            return path;
        }
        string valid = Write(source, "1234567890abcdef_0", 25);
        string fresh = Write(source, "1234567890abcdea_0", 3);
        string other = Write(source, "Bookmarks", 60);
        string changed = Write(source, "1234567890abcdef_1", 30);
        string locked = Write(source, "1234567890abcdef_2", 35);
        string zoned = Write(source, "1234567890abcdef_3", 35);
        File.WriteAllText(zoned + ":private", "private data");
        string dump = Write(dumps, "fixture.dmp", 35);
        const string mark = "[ZoneTransfer]\r\nZoneId=3";
        File.WriteAllText(dump + ":Zone.Identifier", mark);
        File.SetLastWriteTimeUtc(dump, DateTime.UtcNow.AddDays(-35));
        File.SetLastWriteTimeUtc(zoned, DateTime.UtcNow.AddDays(-35));
        var location = new Location(source, "Fixture", Rule.Browser, "Review");
        var report = SpaceMaker.Measure(disk, [location, location, new(dumps, "Dumps", Rule.Dumps, "Move"),
            new(root, "Parent", Rule.Inspect, "Parent")], disk.TotalSize, default);
        check(report.Areas.Count == 3 && report.Areas.Sum(a => a.Logical) == new DirectoryInfo(root)
            .EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length), "deduplicated deep scan totals");
        check(report.Shortfall == report.Needed - report.Cache - report.Movable, "free space target and deficit");
        var cache = report.Areas.Single(a => a.Action == Relief.Cache);
        var moves = report.Areas.Single(a => a.Action == Relief.Move);
        check(cache.Candidates.Count == 4 && cache.Candidates.All(f => f.Path != fresh && f.Path != other), "recognized old browser cache only");
        check(SpaceMaker.Measure(disk, [location with { AgeDays = 1 }], 1, default).Areas.Single().Candidates.Count == 5, "adjustable cache age");
        var plan = SpaceAction.Prepare(cache.Candidates, null);
        check(plan.Files.Count == 3 && plan.Unavailable == 1, "extra streams withheld from permanent cleanup");
        File.WriteAllText(changed, "different");
        using (var hold = File.OpenRead(locked))
        {
            var receipt = plan.Execute(Path.Combine(root, "receipts"));
            check(receipt.Completed == 1 && receipt.Retained == 3 && File.Exists(receipt.Log), "recheck changed and busy files before cache removal");
        }
        check(!File.Exists(valid) && File.Exists(locked) && File.Exists(changed) && File.Exists(other) && File.Exists(zoned) && File.Exists(fresh), "only selected verified cache removed");
        try { plan.Execute(root); throw new Exception("Approval was reused"); }
        catch (IOException) { check(true, "space approval cannot be replayed"); }
        try { SpaceAction.Prepare(moves.Candidates, root); throw new Exception("Same volume accepted"); }
        catch (IOException) { check(File.Exists(dump), "same-volume move rejected"); }
        try { SpaceAction.Prepare(moves.Candidates, null); throw new Exception("Missing destination allowed"); }
        catch (IOException) { check(File.Exists(dump), "move cannot become deletion"); }
        try { SpaceMaker.Measure(disk, [location], 1, new CancellationToken(true)); throw new Exception("Cancellation ignored"); }
        catch (OperationCanceledException) { check(true, "space scan cancellation"); }
        int index = Array.IndexOf(args, "--transfer-test");
        if (index == -1) return;
        var destination = Storage.Local(args[index + 1]);
        var move = SpaceAction.Prepare(moves.Candidates, destination);
        check(move.Files.Count == 1, "download zone supported " + move.FirstSkip);
        var result = move.Apply();
        string copied = Path.Combine(result.Destination!, "fixture.dmp");
        check(result.Completed == 1 && !File.Exists(dump) && File.ReadAllText(copied) == new string('s', 65536) &&
            File.ReadAllText(copied + ":Zone.Identifier") == mark, "off-drive contents and download mark verified");
        File.Delete(copied);
        File.Delete(result.Log);
        Directory.Delete(result.Destination!);
    }
}

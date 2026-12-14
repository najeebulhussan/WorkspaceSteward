using System.Runtime.InteropServices;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Steward;

public enum Relief { Inspect, Windows, Apps, Cache, Move }
internal enum Rule { Inspect, Windows, Apps, Browser, Shaders, Nuget, NpmLogs, Downloads, Captures, Temp, Dumps }
internal record Location(string Root, string Name, Rule Rule, string Advice, int AgeDays = 14);
public sealed class SpaceFile
{
    internal SpaceFile(Location area, FileInfo file, long bytes, Relief action)
    {
        Area = area;
        Path = file.FullName;
        Length = file.Length;
        Written = file.LastWriteTimeUtc;
        Created = file.CreationTimeUtc;
        Allocated = bytes;
        Action = action;
    }
    internal Location Area { get; }
    internal DateTime Created { get; }
    public string Path { get; }
    public DateTime Written { get; }
    public long Allocated { get; }
    public long Length { get; }
    public Relief Action { get; }
    public string Size => Storage.Size(Allocated);
    public string Age => $"{Math.Max(0, (int)(DateTime.UtcNow - Written).TotalDays)} days";
    public string Name => System.IO.Path.GetFileName(Path);
}

public sealed class SpaceArea
{
    internal SpaceArea(Location place) { Location = place; }
    internal Location Location { get; }
    public string Name => Location.Name;
    public string Path => Location.Root;
    public string Advice => Location.Advice;
    public long Logical { get; internal set; }
    public long Files { get; internal set; }
    public int Skipped { get; internal set; }
    public long Potential => Candidates.Sum(f => f.Allocated);
    public string Size => Storage.Size(Logical);
    public string Review => Potential == 0 ? "—" : Storage.Size(Potential);
    public Relief Action => Candidates.FirstOrDefault()?.Action ?? (Location.Rule switch
    {
        Rule.Windows => Relief.Windows, Rule.Apps => Relief.Apps, _ => Relief.Inspect
    });
    public string Next => Action switch
    {
        Relief.Windows => "Windows cleanup", Relief.Apps => "Installed apps",
        Relief.Cache => "Review cache", Relief.Move => "Review move", _ => "Inspect"
    };
    [JsonIgnore] public IReadOnlyList<SpaceFile> Candidates => entries;
    internal readonly List<SpaceFile> entries = [];
}

public record SpaceReport(string Drive, long Capacity, long Free, long TargetFree, List<SpaceArea> Areas)
{
    public long Needed => Math.Max(0, TargetFree - Free);
    public long Cache => Areas.Where(a => a.Action == Relief.Cache).Sum(a => a.Potential);
    public long Movable => Areas.Where(a => a.Action == Relief.Move).Sum(a => a.Potential);
    public long Shortfall => Math.Max(0, Needed - Cache - Movable);
    public int Skipped => Areas.Sum(a => a.Skipped);
}

public static class SpaceMaker
{
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    struct BinInfo { public int Size; public long Bytes, Items; }
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern int SHQueryRecycleBinW(string path, ref BinInfo info);
    public static (long Bytes, long Items)? RecycleBin(string volume)
    {
        BinInfo info = new() { Size = Marshal.SizeOf<BinInfo>() };
        return SHQueryRecycleBinW(volume, ref info) == 0 ? (info.Bytes, info.Items) : null;
    }
    public const long DefaultTarget = 20_000_000_000;
    public static string SystemRoot => Path.GetPathRoot(Environment.SystemDirectory)!;
    static string KnownDownloads()
    {
        var id = new Guid("374DE290-123F-4565-9164-39C4925E467B");
        if (SHGetKnownFolderPath(ref id, 0x4000, IntPtr.Zero, out var ptr) != 0) return "";
        try { return Marshal.PtrToStringUni(ptr) ?? ""; }
        finally { Marshal.FreeCoTaskMem(ptr); }
    }
    [DllImport("shell32.dll")]
    static extern int SHGetKnownFolderPath(ref Guid id, uint flags, IntPtr user, out IntPtr path);

    internal static List<Location> Defaults(string volume, bool deep, int days)
    {
        List<Location> places = [];
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        void Add(string path, string label, Rule rule, string help)
        {
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || !Storage.Within(path, volume) ||
                path.Length <= volume.Length || (!Directory.Exists(path) && !File.Exists(path))) return;
            places.Add(new(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)), label, rule, help, days));
        }
        string cold = $"Only recognized cache files unchanged for at least {days} days qualify. Close the owning app first. It may rebuild or download content again.";
        const string own = "Managed data. Use the owning app to relocate or remove it. No direct removal.";
        const string system = "Windows manages this location. Open Cleanup recommendations to check available categories. The folder size is not a savings estimate.";
        Add(KnownDownloads(), "Downloads", Rule.Downloads, "Move completed installers, disk images, archives and media older than 7 days. Only top-level files of at least 25 MiB qualify.");
        Add(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Desktop", Rule.Downloads, "Move large standalone installers, archives or videos older than 7 days. Shortcuts may need updating.");
        Add(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "Videos", Rule.Captures, "Move standalone recordings older than 7 days to another drive.");
        Add(Path.Combine(home, @"Videos\Captures"), "Game and screen recordings", Rule.Captures, "Move top-level recordings over 25 MiB after 7 days. Existing shortcuts may need updating.");
        Add(Path.Combine(local, "Temp"), "User temporary files", Rule.Temp, "Move stale .tmp and .log files older than 30 days. Keep the copy if you might need the logs.");
        Add(Path.Combine(local, "CrashDumps"), "Application crash dumps", Rule.Dumps, "Move .dmp files older than 14 days. Dumps may contain sensitive information. Use a private drive.");
        Add(Path.Combine(local, "D3DSCache"), "DirectX shader cache", Rule.Shaders, cold);
        Add(Path.Combine(local, @"NVIDIA\DXCache"), "NVIDIA shader cache", Rule.Shaders, cold);
        Add(Path.Combine(local, @"AMD\DxCache"), "AMD shader cache", Rule.Shaders, cold);
        Add(Path.Combine(local, @"NuGet\v3-cache"), "NuGet HTTP cache", Rule.Nuget, cold);
        Add(Path.Combine(local, "npm-cache"), "npm downloads and logs", Rule.NpmLogs, "Only npm debug logs older than 30 days qualify. Package data stays in place.");
        Add(Path.Combine(local, @"pip\Cache"), "Python package cache", Rule.Inspect, own);
        Add(Path.Combine(local, @"uv\cache"), "uv package cache", Rule.Inspect, own);
        Add(Path.Combine(home, @".nuget\packages"), "NuGet global packages", Rule.Inspect, own);
        Add(Path.Combine(home, @".gradle\caches"), "Gradle caches", Rule.Inspect, own);
        Add(Path.Combine(home, @".android\avd"), "Android emulator disks", Rule.Inspect, own);
        Add(Path.Combine(local, @"Android\Sdk"), "Android SDK", Rule.Inspect, own);
        Add(Path.Combine(home, @".codex\worktrees"), "Coding agent worktrees", Rule.Inspect, "Use Projects to compare worktrees before consolidating changes.");
        foreach (var path in ToolStorage.Locations())
        {
            string tag = path.ToLowerInvariant() switch
            {
                var p when p.Contains(@"\docker\") => "Docker Desktop",
                var p when p.Contains("wsl") || p.EndsWith("localstate") => "WSL data",
                var p when p.Contains("ollama") => "Ollama models",
                var p when p.Contains("huggingface") => "Hugging Face",
                var p when p.Contains("lmstudio") || p.Contains("lm-studio") => "LM Studio",
                _ => "Developer tools"
            };
            Add(path, tag, Rule.Inspect, tag == "Docker Desktop" ?
                "Check the local engine for reclaimable data. Use Docker Desktop settings to move the disk image if supported. Never move a live virtual disk directly." : own);
        }
        foreach (string product in new[] { "Code", "Cursor", "Discord", "Slack" })
            Add(Path.Combine(roaming, product, @"Cache\Cache_Data"), product + " cache", Rule.Browser, cold);
        foreach (var (path, product) in new[] { (@"Google\Chrome\User Data", "Chrome"), (@"Microsoft\Edge\User Data", "Edge"), (@"BraveSoftware\Brave-Browser\User Data", "Brave") })
        {
            string folder = Path.Combine(local, path);
            if (!Storage.Within(folder, volume) || !Directory.Exists(folder)) continue;
            try
            {
                foreach (var profile in new DirectoryInfo(Storage.Local(folder)).GetDirectories())
                    if (!Storage.Unsafe(profile.Attributes) && Regex.IsMatch(profile.Name, @"^(Default|Profile \d+)$"))
                        Add(Path.Combine(profile.FullName, @"Cache\Cache_Data"), product + " · " + profile.Name, Rule.Browser, cold);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        Add(Path.Combine(volume, "Windows.old"), "Previous Windows installation", Rule.Windows, system);
        Add(Path.Combine(windows, @"SoftwareDistribution\Download"), "Windows Update downloads", Rule.Windows, system);
        Add(Path.Combine(windows, @"LiveKernelReports"), "Windows kernel reports", Rule.Windows, system);
        Add(Path.Combine(windows, "MEMORY.DMP"), "Windows memory dump", Rule.Windows, system);
        Add(Path.Combine(windows, "Temp"), "Windows temporary files", Rule.Windows, system);
        Add(Path.Combine(local, "Programs"), "Installed user apps", Rule.Apps, "Sort installed apps by size in Windows. Uninstall through the application manager.");
        Add(Path.Combine(volume, "Program Files"), "Program Files", Rule.Apps, "Size includes managed and shared files. Use Installed apps for supported removal.");
        Add(Path.Combine(volume, "Program Files (x86)"), "Program Files (x86)", Rule.Apps, "Use Installed apps for supported removal.");
        Add(Path.Combine(volume, "hiberfil.sys"), "Hibernation file", Rule.Inspect, "Windows-managed sleep and startup data. Leave in place.");
        Add(Path.Combine(volume, "pagefile.sys"), "Paging file", Rule.Inspect, "Windows-managed virtual memory. Leave in place.");
        if (deep)
        {
            // Keep system and user data outside the action allowlist, even in a deep scan.
            foreach (var (root, prefix) in new[] { (home, "Profile"), (local, "Local"), (roaming, "Roaming"),
                (Path.Combine(home, @"AppData\LocalLow"), "LocalLow"), (volume, "Drive") })
            {
                if (!Storage.Within(root, volume) || !Directory.Exists(root)) continue;
                try
                {
                    foreach (var child in new DirectoryInfo(Storage.Local(root)).EnumerateDirectories())
                    {
                        if (Storage.Unsafe(child.Attributes) || child.Name.Equals("AppData", StringComparison.OrdinalIgnoreCase)) continue;
                        if (prefix == "Drive" && (child.Name.ToLowerInvariant() is "users" or "system volume information" or "$recycle.bin" ||
                            (child.Attributes & FileAttributes.System) != 0)) continue;
                        Add(child.FullName, prefix + " · " + child.Name, Rule.Inspect, "Read-only size analysis. Use Storage explorer to investigate individual subfolders.");
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        return places;
    }

    internal static Relief Policy(Location place, FileInfo file, DateTime now)
    {
        if (Storage.Unsafe(file.Attributes) || (file.Attributes & ~(FileAttributes.Archive | FileAttributes.Normal | FileAttributes.NotContentIndexed)) != 0 ||
            !Storage.Within(file.FullName, place.Root) || file.Length == 0) return Relief.Inspect;
        var age = now - (file.CreationTimeUtc > file.LastWriteTimeUtc ? file.CreationTimeUtc : file.LastWriteTimeUtc);
        bool top = string.Equals(file.DirectoryName, place.Root, StringComparison.OrdinalIgnoreCase);
        var name = file.Name.ToLowerInvariant();
        var ext = file.Extension.ToLowerInvariant();
        if (age.TotalDays >= 7 && top && file.Length >= 25L * 1024 * 1024)
        {
            if (place.Rule == Rule.Downloads && ext is ".exe" or ".msi" or ".msix" or ".zip" or ".iso" or ".7z" or ".rar" or ".tar" or ".gz")
                return Relief.Move;
            if (place.Rule is Rule.Downloads or Rule.Captures && ext is ".mov" or ".mp4" or ".mkv" or ".webm" or ".avi") return Relief.Move;
        }
        if (age.TotalDays < Math.Max(1, place.AgeDays)) return Relief.Inspect;
        return place.Rule switch
        {
            Rule.Browser when top && Regex.IsMatch(name, "^(?:[0-9a-f]{16}_[0-9s]|f_[0-9a-f]{6,8})$") => Relief.Cache,
            Rule.Shaders when Regex.IsMatch(name, @"^[0-9a-f_-]{8,}\.(bin|toc|dxcache|parc|d3dscache)$") => Relief.Cache,
            Rule.Nuget when ext == ".dat" => Relief.Cache,
            Rule.NpmLogs when age.TotalDays >= 30 && file.Directory?.Name == "_logs" && name.EndsWith(".log") && name.Contains("-debug-") => Relief.Cache,
            Rule.Temp when age.TotalDays >= 30 && top && ext is ".tmp" or ".log" => Relief.Move,
            Rule.Dumps when top && ext == ".dmp" && age.TotalDays >= 14 => Relief.Move,
            _ => Relief.Inspect
        };
    }

    public static SpaceReport Scan(string drive, long target = DefaultTarget, CancellationToken token = default, IProgress<string>? progress = null, bool deep = false, int days = 14)
    {
        string letter = drive.TrimEnd(':', '\\');
        if (letter.Length != 1 || !char.IsAsciiLetter(letter[0])) throw new ArgumentException("Use a drive letter.");
        var disk = new DriveInfo(letter);
        if (disk.DriveType != DriveType.Fixed) throw new IOException("Choose a local fixed drive.");
        if (days is < 1 or > 365) throw new ArgumentException("Cache age must be 1–365 days.");
        var report = Measure(disk, Defaults(disk.Name, deep, days), target, token, progress);
        if (RecycleBin(disk.Name) is { } bin && bin.Items > 0)
        {
            report.Areas.Add(new SpaceArea(new Location(disk.Name, "Recycle Bin", Rule.Inspect,
                "The displayed size covers only the selected drive. Explorer shows all drives. Check the original locations before emptying anything."))
                { Logical = bin.Bytes, Files = bin.Items });
        }
        return report;
    }

    internal static SpaceReport Measure(DriveInfo disk, IEnumerable<Location> locations, long target, CancellationToken token = default, IProgress<string>? progress = null)
    {
        if (target <= 0) throw new ArgumentOutOfRangeException(nameof(target));
        var places = locations.DistinctBy(l => l.Root, StringComparer.OrdinalIgnoreCase).ToList();
        var roots = places.Select(p => p.Root).ToHashSet(StringComparer.OrdinalIgnoreCase);
        List<SpaceArea> areas = [];
        var now = DateTime.UtcNow;
        int count = 0;
        foreach (var location in places)
        {
            token.ThrowIfCancellationRequested();
            var area = new SpaceArea(location);
            areas.Add(area);
            progress?.Report("Checking " + location.Name);
            void Visit(FileInfo file)
            {
                if (Storage.Unsafe(file.Attributes)) { area.Skipped++; return; }
                area.Files++;
                area.Logical += file.Length;
                if (location.Rule is Rule.Windows or Rule.Apps or Rule.Inspect) return;
                var action = Policy(location, file, now);
                if (action == Relief.Inspect) return;
                var allocation = Storage.Allocation(file.FullName);
                if (allocation.unknown || allocation.shared) { area.Skipped++; return; }
                if (allocation.bytes > 0) area.entries.Add(new(location, file, allocation.bytes, action));
            }
            try
            {
                string path = Storage.Local(location.Root);
                if (File.Exists(path)) { Visit(new(path)); continue; }
                Stack<DirectoryInfo> todo = new();
                todo.Push(new(path));
                while (todo.TryPop(out var dir))
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        foreach (var entry in dir.EnumerateFileSystemInfos())
                        {
                            token.ThrowIfCancellationRequested();
                            if (roots.Contains(entry.FullName)) continue;
                            if (++count % 25000 == 0) progress?.Report($"{location.Name}   ·   {count:N0} entries checked");
                            if (Storage.Unsafe(entry.Attributes)) { area.Skipped++; continue; }
                            if (entry is DirectoryInfo child) todo.Push(child);
                            else Visit((FileInfo)entry);
                        }
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { area.Skipped++; }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { area.Skipped++; }
            area.entries.Sort((a, b) => b.Allocated.CompareTo(a.Allocated));
        }
        return new(disk.Name, disk.TotalSize, disk.AvailableFreeSpace, target, areas.OrderByDescending(a => a.Potential).ThenByDescending(a => a.Logical).ToList());
    }
}

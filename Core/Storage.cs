using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Steward;

public static class Storage
{
    public static string Size(long n)
    {
        string[] units = ["B", "KiB", "MiB", "GiB", "TiB", "PiB", "EiB"];
        double value = n;
        int i = 0;
        while (Math.Abs(value) >= 1024 && i < units.Length - 1) { value /= 1024; i++; }
        return $"{value:0.##} {units[i]}";
    }

    public static bool Unsafe(FileAttributes flags) =>
        (flags & (FileAttributes.ReparsePoint | FileAttributes.Offline | (FileAttributes)0x440000)) != 0;

    public static string Local(string input)
    {
        string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(input));
        if (path.StartsWith(@"\\") || path.AsSpan(2).Contains(':') ||
            new DriveInfo(path[..3]).DriveType == DriveType.Network)
            throw new IOException("Select a local drive path.");
        for (string? item = path; item != null; item = Path.GetDirectoryName(item))
            if (Unsafe(File.GetAttributes(item))) throw new IOException("Linked or offline path skipped: " + item);
        return path;
    }

    public static bool Within(string path, string root) =>
        path.Equals(root, StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(Path.EndsInDirectorySeparator(root) ? root : root + "\\", StringComparison.OrdinalIgnoreCase);

    [StructLayout(LayoutKind.Sequential)]
    struct StandardInfo
    {
        public long Allocated, Length;
        public uint Links;
        public byte Pending, IsDirectory;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern SafeFileHandle CreateFileW(string name, uint access, uint share,
        IntPtr security, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll")]
    static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int level, out StandardInfo info, int size);

    public static (long bytes, bool shared, bool unknown) Allocation(string path)
    {
        using var file = CreateFileW(path, 0x80, 7, IntPtr.Zero, 3, 0x00200000, IntPtr.Zero);
        if (file.IsInvalid || !GetFileInformationByHandleEx(file, 1, out var i, Marshal.SizeOf<StandardInfo>())
            || i.Pending != 0 || i.Links == 0 || i.Allocated < 0) return (0, false, true);
        return i.Links > 1 ? (0, true, false) : (i.Allocated, false, false);
    }
}

public record Finding(string Path, string Kind, string Detail, long Bytes = 0)
{
    public string Size => Bytes == 0 ? "" : Storage.Size(Bytes);
}
public class Output(string path)
{
    public string Path { get; } = path;
    public long Bytes { get; set; }
    public long Allocated { get; set; }
    public int Files { get; set; }
    public int Shared { get; set; }
    public int Unknown { get; set; }
    public int Sensitive { get; set; }
    public long ReviewBytes => Sensitive + Unknown == 0 ? Allocated : 0;
    public string Size => Storage.Size(Bytes);
    public string Review => Storage.Size(ReviewBytes);
    public long CacheBytes { get; set; }
    public long Eligible => Sensitive + Unknown == 0 ? CacheBytes : 0;
    public string CacheSize => Storage.Size(Eligible);
    public string State => Sensitive + Unknown > 0 ? "Hold for inspection" : Eligible > 0 ? "Backup + cleanup" :
        Shared > 0 ? $"{Shared} shared files excluded" : "Archive only";
}
public class Project(string path)
{
    public string Path { get; } = path;
    public string Name => System.IO.Path.GetFileName(Path) is { Length: >0 } name ? name : Path;
    public string Kind { get; set; } = "Folder";
    public string Family { get; set; } = "";
    public long Bytes { get; set; }
    public int Files { get; set; }
    public DateTime? LatestSourceUtc { get; set; }
    public long? Change { get; set; }
    public List<Output> Outputs { get; } = [];
    public long Generated => Outputs.Sum(o => o.Bytes);
    public string Size => Storage.Size(Bytes);
    public string BuildSize => Storage.Size(Generated);
    public string Growth => Change is long n ? (n > 0 ? "+" : "") + Storage.Size(n) : "First scan";
    internal HashSet<string> Sources { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal string? Identity;
}
public record Report(List<Project> Projects, List<Finding> Findings, int Skipped)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public SpaceMap Map { get; init; } = new();
    public long Bytes => Projects.Sum(p => p.Bytes);
    public IEnumerable<Output> Candidates => Projects.SelectMany(p => p.Outputs).OrderByDescending(o => o.ReviewBytes);
    public Budget Plan(long goal, string? drive = null, bool cleanupOnly = false)
    {
        long Amount(Output o) => cleanupOnly ? o.Eligible : o.ReviewBytes;
        var possible = Candidates.Where(o => Amount(o) > 0 &&
            (drive == null || Path.GetPathRoot(o.Path)!.Equals(drive + @":\", StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(Amount);
        List<Output> selected = [];
        long total = 0;
        foreach (var item in possible)
        {
            if (total >= goal) break;
            selected.Add(item);
            total += Amount(item);
        }
        return new(goal, total, Math.Max(0, goal - total), selected);
    }
}
public record Budget(long Goal, long ForReview, long Shortfall, List<Output> Items);

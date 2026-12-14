using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Steward;

// Never accept a receipt as a deletion plan. Plans are created locally and expire after review.
public sealed class Cleanup
{
    public record Item(string Relative, long Bytes, string Hash, string Identity)
    {
        public string Size => Storage.Size(Bytes);
    }
    public record Result(int Removed, int Retained, long Released, long FreeChange, string Journal);

    public string Source { get; }
    public string Archive { get; }
    public IReadOnlyList<Item> Items { get; }
    public long Expected { get; }
    public long Before { get; }
    readonly string digest;
    readonly long expiry = Environment.TickCount64 + 600_000;
    int used;

    Cleanup(string source, string archive, List<Item> items, long expected, long before, string hash)
    {
        Source = source;
        Archive = archive;
        Items = items.AsReadOnly();
        Expected = expected;
        Before = before;
        digest = hash;
    }

    internal static bool Recognized(string folder, string relative)
    {
        string key = relative.ToLowerInvariant();
        string ext = Path.GetExtension(key);
        string leaf = Path.GetFileName(key);
        return Path.GetFileName(folder).ToLowerInvariant() switch
        {
            "__pycache__" => !key.Contains('\\') && ext == ".pyc" && (leaf.Contains(".cpython-") || leaf.Contains(".pypy")),
            ".venv" or ".tox" => key.Contains(@"\__pycache__\") && ext == ".pyc" && leaf.Contains(".cpython-"),
            ".next" => key.StartsWith(@"cache\webpack\") && (ext is ".pack" or ".pack_" or ".gz" or ".br")
                || key == @"cache\.tsbuildinfo",
            "node_modules" => key.StartsWith(@".cache\") && (ext is ".pack" or ".pack_" or ".tsbuildinfo" or ".cache" or ".gz"),
            ".mypy_cache" => key.EndsWith(".data.json") || key.EndsWith(".meta.json"),
            ".pytest_cache" => key is @"v\cache\nodeids" or @"v\cache\lastfailed" or @"v\cache\stepwise",
            "obj" => key.EndsWith(".assets.cache") || key.EndsWith(".corecompileinputs.cache")
                || key.EndsWith(".assemblyreference.cache") || key.EndsWith(".assemblyinfoinputs.cache")
                || key == "project.nuget.cache",
            "target" => key.StartsWith(@"debug\incremental\") && (leaf is "dep-graph.bin" or "query-cache.bin" or "work-products.bin"),
            ".turbo" => key.StartsWith(@"cache\") && key.EndsWith(".tar.zst"),
            _ => false
        };
    }

    static DriveInfo Drive(string path) => new(Path.GetPathRoot(path)!);

    public static Cleanup Prepare(Output output, string archive, CancellationToken token = default)
    {
        string root = Storage.Local(output.Path);
        if (output.Eligible <= 0) throw new IOException("No eligible cache files.");
        string destination = Path.GetFullPath(archive);
        var disk = Drive(root);
        var before = disk.AvailableFreeSpace;
        if (Drive(destination).AvailableFreeSpace < output.Bytes + 8_388_608)
            throw new IOException("Choose a destination with enough space for the uncompressed folder and receipt.");
        var inventory = Compare.Inventory(root, token);
        if (inventory.Count != output.Files || inventory.Values.Sum(f => f.Length) != output.Bytes ||
            inventory.Values.Any(Scanner.Protected)) throw new IOException("Folder changed or contains protected files. Rescan.");
        Recovery.Archive(root, destination, token);
        using var backup = File.OpenRead(Storage.Local(destination));
        var entries = Recovery.Read(backup, null, token);
        List<Item> items = [];
        foreach (var entry in entries)
        {
            token.ThrowIfCancellationRequested();
            if (!Recognized(root, entry.Relative)) continue;
            try
            {
                if (Inspect(root, entry.Relative, entry.Sha256, null, token) is Item item) items.Add(item);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* keep inaccessible files */ }
        }
        var cost = Storage.Allocation(destination);
        long expected = items.Sum(i => i.Bytes);
        if (Drive(destination).Name.Equals(disk.Name, StringComparison.OrdinalIgnoreCase))
            expected -= cost.unknown ? long.MaxValue : cost.bytes;
        backup.Position = 0;
        return new(root, destination, items, expected, before, Compare.Hash(backup, token));
    }

    public Result Apply(CancellationToken token = default, IProgress<string>? progress = null)
    {
        if (Expected <= 0 || Environment.TickCount64 > expiry || Interlocked.Exchange(ref used, 1) != 0)
            throw new IOException("No positive space estimate or review expired. Prepare a new backup.");
        using var backup = File.OpenRead(Storage.Local(Archive));
        if (Compare.Hash(backup, token) != digest) throw new IOException("Recovery archive changed. Nothing removed.");
        token.ThrowIfCancellationRequested();
        string journal = Archive + ".cleanup.jsonl";
        using var file = new FileStream(journal, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        void Log(object record)
        {
            file.Write(JsonSerializer.SerializeToUtf8Bytes(record));
            file.WriteByte(10);
            file.Flush(true);
        }
        Log(new { state = "started", utc = DateTime.UtcNow, Source, Archive, digest, Before, count = Items.Count });
        int removed = 0, checkedCount = 0;
        long released = 0;
        foreach (var item in Items)
        {
            if (token.IsCancellationRequested) break;
            bool done;
            try { done = Inspect(Source, item.Relative, item.Hash, item, token) != null; }
            catch (OperationCanceledException) { break; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { done = false; }
            if (done) { removed++; released += item.Bytes; }
            Log(new { item.Relative, item.Bytes, state = done ? "removed" : "retained" });
            if (++checkedCount % 100 == 0) progress?.Report($"Reviewed {checkedCount:N0} of {Items.Count:N0} files");
        }
        long delta = Drive(Source).AvailableFreeSpace - Before;
        Log(new { state = token.IsCancellationRequested ? "stopped" : "finished", removed, released, delta });
        return new(removed, Items.Count - removed, released, delta, journal);
    }

    // Inspect and mark the same exclusively held file. A path substitution must never redirect removal.
    static Item? Inspect(string root, string relative, string hash, Item? approved, CancellationToken token)
    {
        if (!Recognized(root, relative)) return null;
        string path = Storage.Local(Path.Combine(root, relative));
        if (!Storage.Within(path, root)) return null;
        using var handle = CreateFileW(path, 0x80010000, 0, IntPtr.Zero, 3, 0x00200000, IntPtr.Zero);
        var name = new StringBuilder(32768);
        if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info) ||
            info.Links != 1 || (info.Flags & ~((uint)FileAttributes.Archive | (uint)FileAttributes.Normal | (uint)FileAttributes.NotContentIndexed)) != 0 ||
            GetFinalPathNameByHandleW(handle, name, name.Capacity, 0) == 0 ||
            !string.Equals(name.ToString(), @"\\?\" + path, StringComparison.OrdinalIgnoreCase)) return null;
        byte[] buffer = new byte[512];
        // FileStreamInfo must contain exactly one unnamed data stream, with no alternate streams.
        if (!GetFileInformationByHandleEx(handle, 7, buffer, buffer.Length) ||
            BitConverter.ToUInt32(buffer) != 0 || BitConverter.ToInt32(buffer, 4) != 14 ||
            Encoding.Unicode.GetString(buffer, 24, 14) != "::$DATA") return null;
        long allocated = BitConverter.ToInt64(buffer, 16);
        if (allocated <= 0) return null;
        var identity = $"{info.Volume:X8}{info.High:X8}{info.Low:X8}-{info.WriteHi:X8}{info.WriteLo:X8}";
        var current = new Item(relative, allocated, hash, identity);
        if (approved != null && current != approved) return null;
        using var input = new FileStream(handle, FileAccess.Read);
        if (Compare.Hash(input, token) != hash) return null;
        token.ThrowIfCancellationRequested();
        if (approved != null && !SetFileInformationByHandle(handle, 4, [1], 1)) return null;
        return current;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct HandleInfo
    {
        public uint Flags, CreatedLo, CreatedHi, AccessLo, AccessHi, WriteLo, WriteHi, Volume, SizeHi, SizeLo, Links, High, Low;
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    internal static extern SafeFileHandle CreateFileW(string path, uint access, uint sharing, IntPtr security, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    internal static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder name, int size, int flags);
    [DllImport("kernel32.dll")]
    internal static extern bool GetFileInformationByHandle(SafeFileHandle file, out HandleInfo info);
    [DllImport("kernel32.dll")]
    internal static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int level, [Out] byte[] buffer, int size);
    [DllImport("kernel32.dll")]
    internal static extern bool SetFileInformationByHandle(SafeFileHandle file, int level, byte[] buffer, int size);
}

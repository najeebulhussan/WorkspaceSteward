using System.Text;
using System.Text.Json;
using static Steward.Cleanup;

namespace Steward;

public sealed class SpaceAction
{
    public record Receipt(int Completed, int Retained, long Allocation, long FreeChange, string Log, string? Destination);
    record Stamp(SpaceFile Candidate, string FileId, string Hash, string? ZoneHash);
    readonly List<Stamp> stamps = [];
    readonly long expires = Environment.TickCount64 + 600_000;
    readonly string? destination;
    int used;
    public Relief Kind { get; }
    public int Unavailable { get; private set; }
    public string? FirstSkip { get; private set; }
    public long Bytes => stamps.Sum(i => i.Candidate.Allocated);
    public IReadOnlyList<SpaceFile> Files => stamps.Select(s => s.Candidate).ToArray();
    public string? Destination => destination;
    SpaceAction(Relief kind, string? folder) { Kind = kind; destination = folder; }

    public static SpaceAction Prepare(IEnumerable<SpaceFile> selection, string? folder, CancellationToken token = default, IProgress<string>? progress = null)
    {
        var entries = selection.DistinctBy(f => f.Path, StringComparer.OrdinalIgnoreCase).ToArray();
        if (entries.Length == 0 || entries.Any(f => f.Area != entries[0].Area || f.Action != entries[0].Action))
            throw new IOException("Choose files from one category.");
        var kind = entries[0].Action;
        if (kind is not (Relief.Move or Relief.Cache)) throw new IOException("Inspection only.");
        string? target = null;
        if (kind == Relief.Move)
        {
            if (folder == null) throw new IOException("Select a destination.");
            folder = Storage.Local(folder);
            var disk = new DriveInfo(folder[..3]);
            if (!Directory.Exists(folder) || disk.Name.Equals(entries[0].Path[..3], StringComparison.OrdinalIgnoreCase)
                || disk.DriveType != DriveType.Fixed || disk.DriveFormat != "NTFS")
                throw new IOException("Choose a folder on a different fixed NTFS drive.");
            if (disk.AvailableFreeSpace < entries.Sum(f => f.Length) + 64 * 1024 * 1024)
                throw new IOException("Choose fewer files or a drive with more room. Leave at least 64 MiB free.");
            target = Path.Combine(folder, "Steward-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..8]);
        }
        var plan = new SpaceAction(kind, target);
        int count = 0;
        foreach (var file in entries)
        {
            token.ThrowIfCancellationRequested();
            if (count++ % 50 == 0 || file.Length > 20_000_000) progress?.Report($"Checking {count:N0} of {entries.Length:N0}   ·   {file.Name}");
            try { plan.stamps.Add(Check(file, null, null, token)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            { plan.Unavailable++; plan.FirstSkip ??= e.Message; }
        }
        return plan;
    }

    public Receipt Apply(CancellationToken token = default, IProgress<string>? progress = null)
        => Execute(null, token, progress);

    internal Receipt Execute(string? receipts, CancellationToken token = default, IProgress<string>? progress = null)
    {
        if (stamps.Count == 0 || Environment.TickCount64 > expires || Interlocked.Exchange(ref used, 1) != 0)
            throw new IOException("Empty, expired or already used review. Scan again.");
        token.ThrowIfCancellationRequested();
        var disk = new DriveInfo(stamps[0].Candidate.Path[..3]);
        long before = disk.AvailableFreeSpace;
        string folder = destination ?? receipts ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WorkspaceSteward", "Receipts");
        if (destination != null)
        {
            Storage.Local(Path.GetDirectoryName(folder)!);
            if (Path.Exists(folder) || new DriveInfo(folder[..3]).AvailableFreeSpace < stamps.Sum(s => s.Candidate.Length) + 64 * 1024 * 1024)
                throw new IOException("Destination changed or has insufficient space.");
        }
        Directory.CreateDirectory(folder);
        Storage.Local(folder);
        string log = Path.Combine(folder, "space-" + Guid.NewGuid().ToString("N") + ".jsonl");
        using var journal = new FileStream(log, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        void Write(object value, bool flush)
        {
            journal.Write(JsonSerializer.SerializeToUtf8Bytes(value));
            journal.WriteByte(10);
            if (flush) journal.Flush(true);
        }
        int done = 0, index = 0;
        long released = 0;
        Write(new { utc = DateTime.UtcNow, mode = Kind.ToString(), before, count = stamps.Count, destination }, true);
        foreach (var stamp in stamps)
        {
            if (token.IsCancellationRequested) break;
            var file = stamp.Candidate;
            if (index++ % 50 == 0 || Kind == Relief.Move) progress?.Report($"Rechecking {index:N0} of {stamps.Count:N0}   ·   {file.Name}");
            string? target = destination == null ? null : Path.Combine(folder, file.Name);
            string state;
            try
            {
                Check(file, stamp, target, token);
                done++;
                released += file.Allocated;
                state = Kind == Relief.Move ? "moved" : "cleared";
            }
            catch (OperationCanceledException) { break; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            { state = "retained: " + e.Message; }
            Write(new { file.Path, target, state, stamp.Hash, stamp.ZoneHash }, target != null || index % 200 == 0);
        }
        var receipt = new Receipt(done, stamps.Count - done + Unavailable, released, disk.AvailableFreeSpace - before, log, destination);
        Write(receipt, true);
        return receipt;
    }

    static Stamp Check(SpaceFile candidate, Stamp? approved, string? target, CancellationToken token)
    {
        string path = Storage.Local(candidate.Path);
        var info = new FileInfo(path);
        if (info.Length != candidate.Length || info.LastWriteTimeUtc != candidate.Written || info.CreationTimeUtc != candidate.Created ||
            SpaceMaker.Policy(candidate.Area, info, DateTime.UtcNow) != candidate.Action) throw new IOException("File changed.");
        using var handle = CreateFileW(path, 0x80010000, 0, IntPtr.Zero, 3, 0x00200000, IntPtr.Zero);
        var name = new StringBuilder(32768);
        if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var id) || id.Links != 1 ||
            (id.Flags & ~(uint)(FileAttributes.Archive | FileAttributes.Normal | FileAttributes.NotContentIndexed)) != 0 ||
            GetFinalPathNameByHandleW(handle, name, name.Capacity, 0) == 0 ||
            !name.ToString().Equals(@"\\?\" + path, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Locked, shared or linked file.");
        bool zone = Streams(handle, candidate.Allocated);
        if (zone && candidate.Action != Relief.Move) throw new IOException("Extra data stream.");
        using var marker = zone ? new FileStream(path + ":Zone.Identifier", FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete) : null;
        using var input = new FileStream(handle, FileAccess.Read);
        string hash = Compare.Hash(input, token);
        var stamp = new Stamp(candidate, $"{id.Volume:X8}-{id.High:X8}{id.Low:X8}-{id.WriteHi:X8}{id.WriteLo:X8}", hash,
            marker == null ? null : Compare.Hash(marker, token, limit: 1024 * 1024));
        if (approved == null) return stamp;
        if (stamp != approved) throw new IOException("File changed after review.");
        if (candidate.Action == Relief.Move)
        {
            if (target == null || target[..3].Equals(path[..3], StringComparison.OrdinalIgnoreCase))
                throw new IOException("Missing off-drive destination.");
            Storage.Local(Path.GetDirectoryName(target)!);
            string partial = target + "." + Guid.NewGuid().ToString("N") + ".partial";
            using (var copy = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                input.Position = 0;
                if (Compare.Hash(input, token, copy) != hash) throw new IOException("Source changed during copy.");
                copy.Flush(true);
            }
            if (marker != null)
            {
                marker.Position = 0;
                using var copyZone = new FileStream(partial + ":Zone.Identifier", FileMode.CreateNew, FileAccess.Write, FileShare.None);
                Compare.Hash(marker, token, copyZone, 1024 * 1024);
                copyZone.Flush(true);
            }
            File.SetLastWriteTimeUtc(partial, candidate.Written);
            File.SetCreationTimeUtc(partial, candidate.Created);
            token.ThrowIfCancellationRequested();
            File.Move(partial, target);
            using var verified = File.OpenRead(Storage.Local(target));
            using var verifiedZone = zone ? File.OpenRead(target + ":Zone.Identifier") : null;
            if (!GetFileInformationByHandle(verified.SafeFileHandle, out var dest) || dest.Volume == id.Volume || dest.Links != 1 ||
                Compare.Hash(verified, token) != hash || verifiedZone != null && Compare.Hash(verifiedZone, token) != stamp.ZoneHash)
                throw new IOException("Independent destination verification failed.");
            Release();
        }
        else Release();
        return stamp;

        void Release()
        {
            token.ThrowIfCancellationRequested();
            if (Streams(handle, candidate.Allocated) != zone || !GetFileInformationByHandle(handle, out var final) ||
                final.Links != 1 || !SetFileInformationByHandle(handle, 4, [1], 1))
                throw new IOException("Could not release source.");
        }
    }

    static bool Streams(Microsoft.Win32.SafeHandles.SafeFileHandle handle, long allocation)
    {
        var buffer = new byte[1024];
        if (!GetFileInformationByHandleEx(handle, 7, buffer, buffer.Length)) throw new IOException("Unverified streams.");
        bool data = false, zone = false;
        for (int offset = 0; ; )
        {
            int next = BitConverter.ToInt32(buffer, offset);
            int size = BitConverter.ToInt32(buffer, offset + 4);
            string stream = Encoding.Unicode.GetString(buffer, offset + 24, size);
            if (stream == "::$DATA" && BitConverter.ToInt64(buffer, offset + 16) == allocation) data = true;
            else if (stream.Equals(":Zone.Identifier:$DATA", StringComparison.OrdinalIgnoreCase)) zone = true;
            else throw new IOException("Unsupported stream or changed allocation.");
            if (next == 0) break;
            offset += next;
        }
        if (!data) throw new IOException("Missing regular data stream.");
        return zone;
    }
}

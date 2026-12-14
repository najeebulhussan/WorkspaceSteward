using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Steward;

public static class Recovery
{
    public record Entry(string Relative, long Length, string Sha256);
    const int MaxManifest = 16 * 1024 * 1024;

    static string Destination(string requested)
    {
        string target = Path.GetFullPath(requested);
        CheckRelative(Path.GetFileName(target));
        Storage.Local(Path.GetDirectoryName(target)!);
        if (File.Exists(target) || Directory.Exists(target)) throw new IOException("Choose a new destination.");
        return target;
    }

    static void CheckRelative(string path)
    {
        foreach (string name in path.Split('\\'))
            if (name.Length == 0 || name.EndsWith('.') || name.EndsWith(' ') ||
                name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                Regex.IsMatch(name, @"^(con|prn|aux|nul|com[0-9¹²³]|lpt[0-9¹²³])\s*(\.|$)", RegexOptions.IgnoreCase))
                throw new InvalidDataException("Invalid recovery path.");
    }

    public static int ExportUnique(string left, string right, string requested, IEnumerable<string> selected, CancellationToken token = default)
    {
        left = Storage.Local(left);
        right = Storage.Local(right);
        string target = Destination(requested);
        if (Storage.Within(target, left) || Storage.Within(target, right))
            throw new IOException("Export outside both compared folders.");
        var a = Compare.Inventory(left, token, true);
        var b = Compare.Inventory(right, token, true);
        var paths = selected.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (paths.Length == 0) throw new IOException("Choose unique files.");
        string staging = Path.Combine(Path.GetDirectoryName(target)!, ".steward-" + Guid.NewGuid().ToString("N") + ".partial");
        Directory.CreateDirectory(staging);
        foreach (var relative in paths)
        {
            token.ThrowIfCancellationRequested();
            CheckRelative(relative);
            if (a.ContainsKey(relative) == b.ContainsKey(relative))
                throw new IOException("Selection changed. Compare again.");
            var source = a.TryGetValue(relative, out var found) ? found : b[relative];
            string path = Path.Combine(staging, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            Storage.Local(Path.GetDirectoryName(path)!);
            string hash;
            using (var file = File.Open(path, FileMode.CreateNew, FileAccess.Write))
                hash = Compare.Fingerprint(source, token, file);
            if (Compare.Fingerprint(new FileInfo(path), token) != hash)
                throw new IOException("Export verification failed.");
        }
        token.ThrowIfCancellationRequested();
        Directory.Move(staging, target);
        return paths.Length;
    }

    public static int Archive(string source, string requested, CancellationToken token = default)
    {
        source = Storage.Local(source);
        string target = Destination(requested);
        if (Storage.Within(target, source)) throw new IOException("Save the archive outside its source.");
        var files = Compare.Inventory(source, token);
        if (files.Count == 0) throw new IOException("No files to archive.");
        string temp = target + "." + Guid.NewGuid().ToString("N") + ".partial";
        List<Entry> receipt = [];
        using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
        {
            using (var zip = new ZipArchive(file, ZipArchiveMode.Create, true))
            {
                foreach (var (key, info) in files)
                {
                    token.ThrowIfCancellationRequested();
                    CheckRelative(key);
                    using var data = zip.CreateEntry($"data/{receipt.Count}", CompressionLevel.Fastest).Open();
                    receipt.Add(new(key, info.Length, Compare.Fingerprint(info, token, data)));
                }
                using var metadata = zip.CreateEntry("receipt.json").Open();
                JsonSerializer.Serialize(metadata, receipt);
            }
            file.Flush(true);
            file.Position = 0;
            var verified = Read(file, null, token);
            if (!verified.SequenceEqual(receipt)) throw new IOException("Receipt verification failed.");
        }
        var current = Compare.Inventory(source, token);
        if (current.Count != files.Count || receipt.Any(r => !current.TryGetValue(r.Relative, out var f) ||
            Compare.Fingerprint(f, token) != r.Sha256))
            throw new IOException("Source changed while archiving. Retry after closing the project.");
        token.ThrowIfCancellationRequested();
        File.Move(temp, target);
        return receipt.Count;
    }

    public static int Verify(string archive, CancellationToken token = default)
    {
        using var file = File.OpenRead(Storage.Local(archive));
        return Read(file, null, token).Count;
    }

    public static int Restore(string archive, string requested, CancellationToken token = default)
    {
        string target = Destination(requested);
        using var file = File.OpenRead(Storage.Local(archive));
        var receipt = Read(file, null, token);
        var parent = Directory.GetParent(target)!.FullName;
        if (receipt.Sum(e => e.Length) > new DriveInfo(parent[..3]).AvailableFreeSpace)
            throw new IOException("Insufficient destination space.");
        string temp = Path.Combine(parent, ".steward-" + Guid.NewGuid().ToString("N") + ".partial");
        Directory.CreateDirectory(temp);
        file.Position = 0;
        Read(file, temp, token);
        token.ThrowIfCancellationRequested();
        Directory.Move(temp, target);
        return receipt.Count;
    }

    internal static List<Entry> Read(Stream file, string? output, CancellationToken token)
    {
        using var zip = new ZipArchive(file, ZipArchiveMode.Read, true);
        var data = zip.GetEntry("receipt.json") ?? throw new InvalidDataException("No Steward receipt found.");
        if (data.Length > MaxManifest) throw new InvalidDataException("Receipt exceeds 16 MiB.");
        using var input = data.Open();
        using var buffer = new MemoryStream();
        Compare.Hash(input, token, buffer, MaxManifest);
        var entries = JsonSerializer.Deserialize<List<Entry>>(buffer.ToArray());
        if (entries is not { Count: > 0 } || entries.Count + 1 != zip.Entries.Count)
            throw new InvalidDataException("Invalid receipt.");
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < entries.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var entry = entries[i];
            CheckRelative(entry.Relative);
            var part = zip.GetEntry($"data/{i}");
            if (part == null || part.Length != entry.Length || !paths.Add(entry.Relative))
                throw new InvalidDataException("Inconsistent recovery file list.");
            using var stream = part.Open();
            string? path = null;
            if (output != null)
            {
                path = Path.GetFullPath(Path.Combine(output, entry.Relative));
                if (!Storage.Within(path, output)) throw new InvalidDataException("Outside recovery folder.");
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                Storage.Local(Path.GetDirectoryName(path)!);
            }
            using (var dest = path == null ? null : File.Open(path, FileMode.CreateNew, FileAccess.Write))
                if (Compare.Hash(stream, token, dest, entry.Length) != entry.Sha256)
                    throw new InvalidDataException("Archive integrity check failed.");
            if (path != null && Compare.Fingerprint(new FileInfo(path), token) != entry.Sha256)
                throw new IOException("Restored file verification failed.");
        }
        return entries;
    }
}

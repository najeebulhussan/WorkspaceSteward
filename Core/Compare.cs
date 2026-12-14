using System.Security.Cryptography;

namespace Steward;

public record Difference(string Relative, string Status, long? Left, long? Right, bool Protected)
{
    public string LeftSize => Left is long n ? Storage.Size(n) : "—";
    public string RightSize => Right is long n ? Storage.Size(n) : "—";
}

public static class Compare
{
    internal static Dictionary<string, FileInfo> Inventory(string root, CancellationToken token, bool comparison = false)
    {
        var result = new Dictionary<string, FileInfo>(StringComparer.OrdinalIgnoreCase);
        var stack = new Stack<DirectoryInfo>();
        stack.Push(new(Storage.Local(root)));
        while (stack.TryPop(out var dir))
        {
            token.ThrowIfCancellationRequested();
            if (Storage.Unsafe(dir.Attributes)) throw new IOException("Linked or offline folder: " + dir.FullName);
            foreach (var entry in dir.EnumerateFileSystemInfos())
            {
                token.ThrowIfCancellationRequested();
                if (entry.Name.Equals(".git", StringComparison.OrdinalIgnoreCase))
                {
                    if (comparison) continue;
                    throw new IOException("Nested Git data. Archive only standalone output.");
                }
                if (Storage.Unsafe(entry.Attributes)) throw new IOException("Linked or offline entry: " + entry.FullName);
                if (entry is DirectoryInfo folder)
                {
                    if (comparison && entry.Name.ToLowerInvariant() is "node_modules" or ".venv" or "__pycache__" or ".next" or ".gradle") continue;
                    stack.Push(folder);
                }
                else if (!result.TryAdd(Path.GetRelativePath(root, entry.FullName), (FileInfo)entry))
                    throw new IOException("Ambiguous filename: " + entry.FullName);
            }
        }
        return result;
    }

    internal static string Hash(Stream input, CancellationToken token, Stream? output = null, long limit = long.MaxValue)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(128 * 1024);
        try
        {
            int read;
            while ((read = input.Read(buffer)) > 0)
            {
                token.ThrowIfCancellationRequested();
                if (read > limit) throw new IOException("Unexpected file size.");
                limit -= read;
                hash.AppendData(buffer, 0, read);
                output?.Write(buffer, 0, read);
            }
            return Convert.ToHexString(hash.GetHashAndReset());
        }
        finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer, true); }
    }

    internal static string Fingerprint(FileInfo file, CancellationToken token, Stream? copy = null)
    {
        using var input = File.OpenRead(Storage.Local(file.FullName));
        if (input.Length != file.Length || File.GetLastWriteTimeUtc(file.FullName) != file.LastWriteTimeUtc)
            throw new IOException("File changed. Try again: " + file.FullName);
        return Hash(input, token, copy);
    }

    public static List<Difference> Run(string left, string right, CancellationToken token = default)
    {
        var a = Inventory(Storage.Local(left), token, true);
        var b = Inventory(Storage.Local(right), token, true);
        List<Difference> results = [];
        foreach (string key in a.Keys.Union(b.Keys, StringComparer.OrdinalIgnoreCase))
        {
            token.ThrowIfCancellationRequested();
            a.TryGetValue(key, out var x);
            b.TryGetValue(key, out var y);
            string status;
            try
            {
                status = x == null ? "Only right" : y == null ? "Only left" :
                    x.Length == y.Length && Fingerprint(x, token) == Fingerprint(y, token) ? "Identical" : "Changed";
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { status = "Unverified"; }
            results.Add(new(key, status, x?.Length, y?.Length, Scanner.Protected((x ?? y)!)));
        }
        return results.OrderBy(d => d.Status == "Identical").ThenByDescending(d => d.Protected).ThenBy(d => d.Relative).ToList();
    }
}

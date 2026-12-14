namespace Steward;

public sealed class SpaceMap
{
    public sealed class Folder(string path, Folder? parent)
    {
        public string Path { get; } = path;
        public Folder? Parent { get; } = parent;
        public List<Folder> Children { get; } = [];
        public string Name => Parent == null ? Path : System.IO.Path.GetFileName(Path);
        public long Bytes { get; private set; }
        public long Direct { get; private set; }
        public long Files { get; private set; }
        public string Largest { get; private set; } = "";
        public long LargestBytes { get; private set; }
        public string Logical => Storage.Size(Bytes);
        public string Own => Storage.Size(Direct);
        public string Top => Largest == "" ? "—" : Storage.Size(LargestBytes) + "   " + Largest;
        public double Percent => Parent?.Bytes > 0 ? Bytes * 100.0 / Parent.Bytes : 0;

        internal void AddFile(FileInfo file)
        {
            Direct += file.Length;
            Bytes += file.Length;
            Files++;
            LargestFile(file.FullName, file.Length);
        }

        void LargestFile(string path, long size)
        {
            if (size <= LargestBytes) return;
            LargestBytes = size;
            Largest = path;
        }

        internal void Sum()
        {
            foreach (var child in Children)
            {
                Bytes += child.Bytes;
                Files += child.Files;
                LargestFile(child.Largest, child.LargestBytes);
            }
        }
    }

    public List<Folder> Roots { get; } = [];
    readonly Dictionary<string, Folder> folders = new(StringComparer.Ordinal);
    internal Folder Visit(string path)
    {
        folders.TryGetValue(Path.GetDirectoryName(path) ?? "", out var parent);
        var folder = new Folder(path, parent);
        (parent?.Children ?? Roots).Add(folder);
        folders.Add(path, folder);
        return folder;
    }

    internal void Finish()
    {
        // Each folder is visited only after its parent. Aggregate children before parents.
        var ordered = new List<Folder>(Roots);
        for (int i = 0; i < ordered.Count; i++) ordered.AddRange(ordered[i].Children);
        for (int i = ordered.Count - 1; i >= 0; i--) ordered[i].Sum();
    }
    public Folder? Find(string path) => folders.GetValueOrDefault(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)));
}

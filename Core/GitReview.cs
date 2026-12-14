using System.Text.RegularExpressions;

namespace Steward;

// Read small, local Git metadata files only. Never invoke Git, filters or repository helpers.
internal static class GitReview
{
    static string? Small(string path)
    {
        if (!File.Exists(path)) return null;
        using var file = File.OpenRead(Storage.Local(path));
        if (file.Length > 4096) return null;
        using var reader = new StreamReader(file);
        return reader.ReadToEnd().Trim();
    }

    public static void Inspect(List<Project> projects, List<Finding> findings, CancellationToken token)
    {
        var main = projects.Where(p => p.Kind is "Git" or "Detached HEAD")
            .Select(p => Path.Combine(p.Path, ".git")).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var project in projects.Where(p => p.Kind is "Git link" or "Git" or "Detached HEAD"))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                string git = Path.Combine(project.Path, ".git");
                var parts = new List<string>();
                if (project.Kind == "Git link")
                {
                    string? text = Small(git);
                    if (text?.StartsWith("gitdir: ", StringComparison.Ordinal) != true)
                        throw new IOException();
                    string target = Path.GetFullPath(text[8..], project.Path);
                    string? worktrees = Path.GetDirectoryName(target);
                    string? common = worktrees == null ? null : Path.GetDirectoryName(worktrees);
                    if (common == null || !main.Contains(common) ||
                        !string.Equals(Path.GetFileName(worktrees), "worktrees", StringComparison.OrdinalIgnoreCase))
                    {
                        findings.Add(new(project.Path, "Git", "Linked checkout or submodule. Include the owning repository to check worktree registration. No external metadata read."));
                        continue;
                    }
                    string? backlink = Small(Path.Combine(target, "gitdir"));
                    if (backlink == null || !Path.GetFullPath(backlink, target).Equals(git, StringComparison.OrdinalIgnoreCase))
                        throw new IOException();
                    git = target;
                    project.Kind = "Worktree";
                    parts.Add("Registered to " + Path.GetDirectoryName(common));
                    if (File.Exists(Path.Combine(target, "locked"))) parts.Add("locked");
                }
                else if (File.Exists(Path.Combine(git, "refs", "stash")) || File.Exists(Path.Combine(git, "logs", "refs", "stash")))
                    parts.Add("stash metadata present");
                string? head = Small(Path.Combine(git, "HEAD"));
                if (head?.StartsWith("ref: refs/heads/", StringComparison.Ordinal) == true &&
                    Regex.IsMatch(head[16..], @"^[\w./-]{1,150}$"))
                    parts.Add("branch " + head[16..]);
                else if (head != null && Regex.IsMatch(head, @"^([a-fA-F0-9]{40}|[a-fA-F0-9]{64})$"))
                    parts.Add("detached " + head[..12]);
                else parts.Add("HEAD unknown");
                if (File.Exists(Path.Combine(git, "index.lock"))) parts.Add("index lock present");
                if (File.Exists(Path.Combine(git, "MERGE_HEAD"))) parts.Add("merge in progress");
                findings.Add(new(project.Path, "Git", string.Join(" · ", parts) + ". Check local edits and unpushed commits before consolidation."));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            { findings.Add(new(project.Path, "Git", "Git metadata unreadable or registration incomplete. Keep this checkout.")); }
        }
    }
}

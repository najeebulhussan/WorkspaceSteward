using System.Collections;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using Microsoft.Win32;
using Steward;

namespace WorkspaceSteward;

public partial class MainWindow : Window
{
    string[] roots = [];
    Report? report;
    List<Difference> differences = [];
    string? left, right;
    Budget? plan;
    CancellationTokenSource? pending;
    int Tab => Tabs.SelectedIndex;

    public MainWindow()
    {
        InitializeComponent();
        Tabs.SelectedIndex = 0;
        Status.Text = "Local analysis   /   No folders selected";
        Closing += (_, _) => pending?.Cancel();
        var args = Environment.GetCommandLineArgs().Skip(1).ToArray();
        if (args is ["--space"]) Loaded += (_, _) => OpenSpaceMaker();
        else if (args.Length > 0) Loaded += (_, _) => Scan(args);
    }

    void MakeRoom(object sender, RoutedEventArgs e) => OpenSpaceMaker();
    void OpenSpaceMaker()
    {
        try { new SpaceMakerWindow { Owner = this }.ShowDialog(); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Space Maker"); }
    }

    static Visibility Show(bool yes) => yes ? Visibility.Visible : Visibility.Collapsed;

    async Task Run(string label, Func<CancellationToken, Task> operation)
    {
        if (pending != null) return;
        using var job = new CancellationTokenSource();
        pending = job;
        Status.Text = label;
        Tools.IsEnabled = Actions.IsEnabled = Navigation.IsEnabled = Rows.IsEnabled = Start.IsEnabled = false;
        Progress.Visibility = Cancel.Visibility = Visibility.Visible;
        try { await operation(job.Token); }
        catch (OperationCanceledException) { Status.Text = "Canceled. Any unfinished recovery files have a .partial suffix."; }
        catch (Exception ex)
        {
            Status.Text = "Could not complete this operation.";
            MessageBox.Show(this, ex.Message, "Workspace Steward", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            Tools.IsEnabled = Actions.IsEnabled = Navigation.IsEnabled = Rows.IsEnabled = Start.IsEnabled = true;
            Progress.Visibility = Cancel.Visibility = Visibility.Collapsed;
            pending = null;
        }
    }

    void Stop(object sender, RoutedEventArgs e) => pending?.Cancel();
    void ToolsScan(object sender, RoutedEventArgs e)
    {
        var paths = ToolStorage.Locations();
        if (paths.Length == 0) { Status.Text = "No default tool stores found. Choose custom model or virtual disk folders."; return; }
        if (MessageBox.Show(this, "Scan these locations for models, worktrees and virtual disks?\n\n" + string.Join("\n", paths),
            "Local tool storage", MessageBoxButton.OKCancel) == MessageBoxResult.OK) Scan(paths, 3);
    }
    void Choose(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFolderDialog { Title = "Select workspace folders", Multiselect = true };
        if (picker.ShowDialog(this) == true) Scan(picker.FolderNames);
    }
    void Rescan(object sender, RoutedEventArgs e) => Scan(roots);
    async void Scan(string[] paths, int view = 0, string? summary = null)
    {
        await Run("Reading workspaces…", async token =>
        {
            var progress = new Progress<string>(s => { if (pending?.Token == token) Status.Text = s; });
            var result = await Task.Run(() =>
            {
                var r = Scanner.Scan(paths, token, progress);
                History.Record(r);
                return r;
            }, token);
            report = result;
            roots = paths;
            Again.IsEnabled = true;
            differences.Clear();
            left = right = null;
            plan = null;
            Found.Text = $"{report.Projects.Count:N0}";
            Total.Text = Storage.Size(report.Bytes);
            Generated.Text = Storage.Size(report.Projects.Sum(p => p.Generated));
            Review.Text = Storage.Size(report.Candidates.Sum(o => o.Eligible));
            Volumes.ItemsSource = new[] { "All" }.Concat(paths.Select(p => Path.GetFullPath(p)[..2]).Distinct(StringComparer.OrdinalIgnoreCase));
            Volumes.SelectedIndex = 0;
            Status.Text = $"{report.Projects.Sum(p => (long)p.Files):N0} files   /   {report.Skipped:N0} skipped   /   " +
                (report.Skipped > 0 ? "Partial scan, growth unavailable" : "Scan complete") + "   /   " + string.Join("  •  ", paths);
            if (summary != null) Status.Text = summary + "   /   " + Status.Text;
            Status.ToolTip = Status.Text;
            Tabs.SelectedIndex = view;
            Render();
        });
    }

    void Switch(object sender, SelectionChangedEventArgs e)
    {
        if (Rows != null) Render();
    }

    void Column(string title, string key, int width = 0, string? sort = null)
    {
        var style = new Style(typeof(TextBlock));
        style.Setters.Add(new Setter(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis));
        style.Setters.Add(new Setter(ToolTipProperty, new Binding(key)));
        Rows.Columns.Add(new DataGridTextColumn
        {
            Header = title, Binding = new Binding(key), SortMemberPath = sort ?? key, ElementStyle = style,
            Width = width > 0 ? new DataGridLength(width) : new DataGridLength(1, DataGridLengthUnitType.Star)
        });
    }

    void Render()
    {
        Filter.Clear();
        Rows.ItemsSource = null;
        Rows.Columns.Clear();
        Rows.SelectionMode = Tab is 0 or 1 ? DataGridSelectionMode.Extended : DataGridSelectionMode.Single;
        BudgetBox.Visibility = Show(Tab == 2);
        Primary.Visibility = Show(Tab >= 0);
        Secondary.Visibility = Show(Tab is 0 or 2 or 3);
        Secondary.Content = Tab == 2 ? "Archive only" : "Storage explorer";
        Primary.Content = Tab switch { 0 => "Compare two", 1 => "Export unique", 3 => "Verify model copies", _ => "Back up + clean" };
        Actions.Visibility = Show(report != null);
        IList? data = null;
        EmptyTitle.Text = "Find what changed between project copies";
        EmptyBody.Text = "Select one or more folders to map project versions, build output, local models and environment issues. Your files stay on this computer.";
        Start.Visibility = Show(report == null);
        if (report != null)
        {
            EmptyTitle.Text = "No results";
            EmptyBody.Text = "No matching items in the selected folders.";
            switch (Tab)
            {
                case 0:
                    Column("Project", "Name", 175); Column("Possible group", "Family", 156);
                    Column("Type", "Kind", 121); Column("Total", "Size", 106, "Bytes");
                    Column("Generated", "BuildSize", 112, "Generated"); Column("Growth", "Growth", 103, "Change"); Column("Location", "Path");
                    data = report.Projects.OrderByDescending(p => p.Family != "").ThenBy(p => p.Family).ToList();
                    break;
                case 1:
                    Column("Result", "Status", 145); Column("Relative file", "Relative"); Column("Left", "LeftSize", 132, "Left");
                    Column("Right", "RightSize", 132, "Right"); Column("Protected", "Protected", 116);
                    data = differences;
                    EmptyTitle.Text = left == null ? "Choose two projects to compare" : "No comparable files";
                    EmptyBody.Text = "In Projects, hold Ctrl and click two rows, then choose Compare two.";
                    break;
                case 2:
                    Column("Generated folder", "Path"); Column("Files", "Files", 86); Column("Logical", "Size", 116, "Bytes");
                    Column("Exclusive", "Review", 115, "ReviewBytes"); Column("Cache", "CacheSize", 111, "Eligible"); Column("Assessment", "State", 188);
                    data = plan?.Items ?? report.Candidates.OrderByDescending(c => c.Eligible).ToList();
                    if (plan != null) EmptyBody.Text = "No eligible folders for this goal. Clear the number and choose Plan GB to reset.";
                    break;
                default:
                    Column("Category", "Kind", 127); Column("Size", "Size", 111, "Bytes"); Column("Location", "Path"); Column("Evidence", "Detail");
                    data = report.Findings.Where(f => Doctor.Diagnostic(f) == (Tab == 4)).ToList();
                    break;
            }
        }
        Rows.ItemsSource = data;
        Blank.Visibility = Show(data == null || data.Count == 0);
        Rows.Visibility = Show(Blank.Visibility != Visibility.Visible);
        Selected(null, null);
    }

    void FilterChanged(object sender, TextChangedEventArgs e)
    {
        if (Rows?.ItemsSource == null) return;
        string query = Filter.Text.Trim();
        Rows.Items.Filter = item => (item switch
        {
            Project p => p.Path + " " + p.Family + " " + p.Kind,
            Output o => o.Path + " " + o.State,
            Difference d => d.Relative + " " + d.Status,
            Finding f => f.Path + " " + f.Kind + " " + f.Detail,
            _ => ""
        }).Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    void Selected(object? sender, SelectionChangedEventArgs? e)
    {
        if (Rows == null || Detail == null) return;
        var item = Rows.SelectedItem;
        Open.IsEnabled = item != null;
        Secondary.IsEnabled = Tab is 0 or 3 || item is Output { Sensitive: 0, Unknown: 0, Files: > 0 };
        if (Tab == 4) Primary.Content = item is Finding { Kind: "Python" } ? "New environment" :
            item is Finding { Kind: "npm lock" } ? "Recover npm lock" : "Review finding";
        Primary.IsEnabled = Tab switch
        {
            0 => Rows.SelectedItems.Count == 2,
            3 => report?.Findings.Any(ToolStorage.Model) == true,
            4 => item is Finding,
            1 => item != null && Rows.SelectedItems.Cast<object>().All(o => o is Difference { Status: "Only left" or "Only right" }),
            _ => item is Output { Eligible: > 0 }
        };
        Detail.Text = report == null ? "Scans are read-only. Archives and restores always use new destinations." : Tab switch
        {
            0 => item is Project { Kind: "Git" or "Git link" or "Worktree" or "Detached HEAD" } git
                ? report.Findings.FirstOrDefault(f => f.Kind == "Git" && f.Path == git.Path)?.Detail ?? git.Path
                : "Ctrl-click two rows to compare. Groups suggest similar names or source paths. Confirm with file hashes.",
            1 => left == null ? "Select two rows in Projects." : $"Left   {left}\nRight   {right}\n{differences.Count(d => d.Status != "Identical")} differences or unverified files. Git and common generated folders excluded.",
            2 => (plan == null ? "All generated folders" : $"{Storage.Size(plan.ForReview)} for review   /   {Storage.Size(plan.Shortfall)} shortfall") +
                ". Gross cache estimate before backup. Clear goal to reset.",
            _ => item is Finding f ? f.Detail + "   " + f.Path : "Select a row for evidence. Double-click to open its containing folder."
        };
        Detail.ToolTip = Detail.Text;
    }

    void Plan(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(Goal.Text)) plan = null;
        else if (decimal.TryParse(Goal.Text, out var gb) && gb > 0 && gb <= 1_000_000)
            plan = report!.Plan((long)Math.Ceiling(gb * 1_000_000_000), Volumes.SelectedIndex > 0 ? ((string)Volumes.SelectedItem)[..1] : null, true);
        else { Status.Text = "Enter a positive number in GB."; return; }
        Render();
    }

    async void Act(object sender, RoutedEventArgs e)
    {
        if (Tab == 0 && Rows.SelectedItems.Count == 2)
        {
            var pair = Rows.SelectedItems.Cast<Project>().ToArray();
            await Run("Comparing SHA-256 fingerprints…", async token =>
            {
                differences = await Task.Run(() => Compare.Run(pair[0].Path, pair[1].Path, token), token);
                left = pair[0].Path;
                right = pair[1].Path;
                Tabs.SelectedIndex = 1;
                Status.Text = $"{differences.Count:N0} files compared   /   {differences.Count(d => d.Status == "Identical"):N0} identical";
            });
        }
        else if (Tab == 1 && left != null && right != null)
        {
            var selection = Rows.SelectedItems.Cast<Difference>().Select(d => d.Relative).ToList();
            var picker = new OpenFolderDialog { Title = "Choose a parent folder for the unique files" };
            if (picker.ShowDialog(this) != true) return;
            string destination = Path.Combine(picker.FolderName, "Unique-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"));
            if (MessageBox.Show(this, $"Copy the current contents of {selection.Count} selected files to\n{destination}\n\nFiles may include credentials or private data. Choose a trusted location.",
                "Export selected files", MessageBoxButton.OKCancel, MessageBoxImage.Information, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
            await Run("Verifying exported files…", async token =>
            {
                int count = await Task.Run(() => Recovery.ExportUnique(left, right, destination, selection, token), token);
                Status.Text = $"{count} verified files   /   {destination}";
            });
        }
        else if (Tab == 3 && report != null)
        {
            await Run("Verifying same-size models…", async token =>
            {
                var progress = new Progress<string>(s => Status.Text = s);
                var results = await Task.Run(() => ToolStorage.CheckCopies(report, token, progress), token);
                report.Findings.RemoveAll(f => f.Kind is "Match" or "Unverified");
                report.Findings.InsertRange(0, results);
                Render();
                Status.Text = $"{results.Count(f => f.Kind == "Match")} model paths with matching content   /   {results.Count(f => f.Kind == "Unverified")} unavailable";
            });
        }
        else if (Rows.SelectedItem is Output output) await Backup(output, true);
        else if (Tab == 4 && Rows.SelectedItem is Finding finding) await Fix(finding);
    }

    async Task Fix(Finding finding)
    {
        string? created = null;
        if (finding.Kind == "Python")
        {
            var python = new OpenFileDialog { Title = "Choose your trusted installed base Python", Filter = "Python interpreter|python.exe" };
            if (python.ShowDialog(this) != true) return;
            if (MessageBox.Show(this, $"Run this executable only if you trust its installation.\n\n{python.FileName}\n\nUse isolated mode to create an empty virtual environment beside\n{finding.Path}\n\nNo pip, packages or project scripts will be installed or run. The original stays in place.",
                "Create parallel Python environment", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
            await Run("Creating isolated environment…", async token =>
                created = await Task.Run(() => Doctor.CreateEnvironment(finding.Path, python.FileName, token), token));
        }
        else if (finding.Kind == "npm lock")
        {
            var donor = new OpenFolderDialog { Title = "Choose a trusted project copy with package-lock.json" };
            if (donor.ShowDialog(this) != true) return;
            if (MessageBox.Show(this, $"Create the missing package-lock.json in\n{finding.Path}\n\nUse the lockfile from\n{donor.FolderName}\n\nOnly proceed for a standalone npm project and a trusted donor. Matching dependency declarations cannot validate package integrity. No installation will run.",
                "Recover npm lockfile", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
            await Run("Checking both manifests and npm lock data…", async token =>
                created = await Task.Run(() => Doctor.RecoverLock(finding.Path, donor.FolderName), token));
        }
        else MessageBox.Show(this, finding.Path + "\n\n" + finding.Detail, finding.Kind + " review");
        if (created == null) return;
        MessageBox.Show(this, "Created and verified\n" + created + (finding.Kind == "Python" ?
            "\n\nSelect the new interpreter in your editor and restore trusted dependencies. The old environment remains visible in Diagnostics." : ""), "Recovery completed");
        Scan(roots, 4);
    }

    async void ArchiveOnly(object sender, RoutedEventArgs e)
    {
        if (Rows.SelectedItem is Output output) await Backup(output, false);
        else if (report != null)
        {
            string? path = Rows.SelectedItem switch
            {
                Project p => p.Path,
                Finding f => Directory.Exists(f.Path) ? f.Path : Path.GetDirectoryName(f.Path),
                _ => null
            };
            new SpaceWindow(report, path) { Owner = this }.ShowDialog();
        }
    }

    async Task Backup(Output output, bool release)
    {
        if (!release)
        {
            var picker = new SaveFileDialog { FileName = Path.GetFileName(output.Path) + "-recovery.zip", Filter = "Steward archive|*.zip", OverwritePrompt = true };
            if (picker.ShowDialog(this) != true) return;
            if (MessageBox.Show(this, $"Create an unencrypted copy of all files currently in\n{output.Path}\n\nDestination\n{picker.FileName}\n\nOriginals stay in place. Only store archives in trusted locations.",
                "Verify archive location", MessageBoxButton.OKCancel, MessageBoxImage.Information, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
            await Run("Creating and checking the archive…", async token =>
            {
                int count = await Task.Run(() => Recovery.Archive(output.Path, picker.FileName, token), token);
                Status.Text = $"{count:N0} files archived and verified. Originals retained.   /   {picker.FileName}";
            });
            return;
        }
        var save = new SaveFileDialog { FileName = Path.GetFileName(output.Path) + "-backup.zip", Filter = "Steward archive|*.zip" };
        if (save.ShowDialog(this) != true) return;
        if (MessageBox.Show(this, $"Back up all {output.Files:N0} files in\n{output.Path}\n\nThe archive is unencrypted. Choose a trusted drive.\n{save.FileName}\n\nYou will review individual cache files before removal.",
            "Create recovery archive", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
        Cleanup.Result? result = null;
        await Run("Verifying backup and checking cache identities…", async token =>
        {
            var review = await Task.Run(() => Cleanup.Prepare(output, save.FileName, token), token);
            token.ThrowIfCancellationRequested();
            if (new ReviewWindow(review) { Owner = this }.ShowDialog() != true)
            {
                Status.Text = "Verified backup kept. Originals unchanged.   /   " + save.FileName;
                return;
            }
            Status.Text = "Rechecking approved files…";
            var progress = new Progress<string>(s => Status.Text = s);
            result = await Task.Run(() => review.Apply(token, progress), token);
        });
        if (result == null) return;
        string summary = $"{result.Removed} removed, {result.Retained} retained. Drive free space change {Storage.Size(result.FreeChange)}";
        MessageBox.Show(this, $"{summary}\nRemoved allocation   {Storage.Size(result.Released)}\nOther disk activity can affect free space.\n\nReceipt\n{result.Journal}", "Cleanup receipt");
        Scan(roots, 2, summary);
    }

    async void Restore(object sender, RoutedEventArgs e)
    {
        var file = new OpenFileDialog { Filter = "Steward archive|*.zip", Title = "Choose a trusted Workspace Steward archive" };
        if (file.ShowDialog(this) != true) return;
        var folder = new OpenFolderDialog { Title = "Choose a parent folder for a new restored copy" };
        if (folder.ShowDialog(this) != true) return;
        string target = Path.Combine(folder.FolderName, "Restored-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"));
        if (MessageBox.Show(this, $"Only restore archives you trust. Create a fresh copy in\n{target}?", "Restore archive",
            MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
        await Run("Checking and restoring files…", async token =>
        {
            int count = await Task.Run(() => Recovery.Restore(file.FileName, target, token), token);
            Status.Text = $"Verified {count:N0} restored files   /   {target}";
        });
    }

    void Reveal(object sender, RoutedEventArgs e)
    {
        string? path = Rows.SelectedItem switch
        {
            Project p => p.Path, Output o => o.Path, Finding f => f.Path,
            Difference d => Path.Combine(d.Left == null ? right! : left!, d.Relative),
            _ => null
        };
        if (path == null) return;
        try
        {
            string folder = Storage.Local(Directory.Exists(path) ? path : Path.GetDirectoryName(path)!);
            var start = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"));
            start.ArgumentList.Add(folder);
            Process.Start(start);
        }
        catch (Exception ex) { Status.Text = ex.Message; }
    }
}

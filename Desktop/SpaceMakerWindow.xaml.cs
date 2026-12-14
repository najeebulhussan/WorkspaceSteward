using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Steward;

namespace WorkspaceSteward;

public class SpaceGrid : DataGrid
{
    public void SelectFiles(List<SpaceFile> files)
    {
        if (files.Count == Items.Count) { SelectAll(); return; }
        BeginUpdateSelectedItems();
        try { foreach (var file in files) SelectedItems.Add(file); }
        finally { EndUpdateSelectedItems(); }
    }
}

public partial class SpaceMakerWindow : Window
{
    readonly DriveInfo disk = new(@"C:\");
    readonly DispatcherTimer monitor = new() { Interval = TimeSpan.FromSeconds(5) };
    readonly long initial;
    SpaceReport? report;
    SpaceArea? area;
    CancellationTokenSource? pending;
    bool rendering;
    long goal = SpaceMaker.DefaultTarget;
    long free;

    public SpaceMakerWindow()
    {
        InitializeComponent();
        Items.SelectionChanged += Changed;
        Items.MouseDoubleClick += OpenArea;
        initial = disk.AvailableFreeSpace;
        monitor.Tick += (_, _) => UpdateSpace();
        Loaded += (_, _) => { UpdateSpace(); monitor.Start(); };
        Closing += (_, args) =>
        {
            if (pending != null) { pending.Cancel(); args.Cancel = true; Status.Text = "Stopping. Close again when finished."; }
        };
        Closed += (_, _) => monitor.Stop();
    }

    void UpdateSpace()
    {
        try
        {
            free = disk.AvailableFreeSpace;
            DiskLabel.Text = $"C:   /   SPACE MAKER     ·     {Storage.Size(disk.TotalSize)}";
            Free.Text = Storage.Size(free) + " free";
            double fraction = (double)free / disk.TotalSize;
            Gauge.Value = 100 * (1 - fraction);
            Gauge.Foreground = new SolidColorBrush(fraction < .1 ? Color.FromRgb(252, 157, 107) : Color.FromRgb(89, 216, 189));
            Trend.Text = $"{fraction:P1} free  ·  {(free >= initial ? "+" : "")}{Storage.Size(free - initial)} since opening";
            long need = Math.Max(0, goal - free);
            Need.Text = need > 0 ? $"Need {Storage.Size(need)} more to reach your goal." : "Free space goal reached.";
            if (report != null)
                Gap.Text = Storage.Size(Math.Max(0, need - report.Cache - report.Movable));
            Targets.Text = string.Join("\n", DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady &&
                d.DriveFormat == "NTFS" && d.Name != disk.Name).OrderByDescending(d => d.AvailableFreeSpace)
                .Select(d => $"{d.Name}   {Storage.Size(d.AvailableFreeSpace)} free"));
            if (Targets.Text == "") Targets.Text = "No other fixed NTFS drive found.";
        }
        catch (IOException) { Trend.Text = "Waiting for storage information"; }
    }

    void TargetChanged(object sender, TextChangedEventArgs e)
    {
        if (!IsLoaded) return;
        bool valid = decimal.TryParse(Goal.Text, out var gb) && gb >= .01m && gb <= disk.TotalSize / 1_000_000_000m;
        Scan.IsEnabled = valid;
        Pick.IsEnabled = valid;
        if (valid) { goal = (long)Math.Ceiling(gb * 1_000_000_000); UpdateSpace(); }
        else Need.Text = "Enter a positive goal within drive capacity.";
    }

    async Task Run(Func<CancellationToken, IProgress<string>, Task> work)
    {
        if (pending != null) return;
        using var job = new CancellationTokenSource();
        pending = job;
        Busy.Visibility = Cancel.Visibility = Visibility.Visible;
        Controls.IsEnabled = Parameters.IsEnabled = Items.IsEnabled = Back.IsEnabled = Filter.IsEnabled = Docker.IsEnabled = false;
        try
        {
            await work(job.Token, new Progress<string>(s => { if (pending == job) Status.Text = s; }));
        }
        catch (OperationCanceledException) { Status.Text = "Canceled. Any unfinished transfers remain marked .partial."; }
        catch (Exception ex)
        {
            Status.Text = "Operation stopped. Check drive access and rescan.";
            MessageBox.Show(this, ex.Message, "Space Maker", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            pending = null;
            Controls.IsEnabled = Parameters.IsEnabled = Items.IsEnabled = Back.IsEnabled = Filter.IsEnabled = Docker.IsEnabled = true;
            Busy.Visibility = Cancel.Visibility = Visibility.Collapsed;
            UpdateSpace();
        }
    }
    void Stop(object sender, RoutedEventArgs e) => pending?.Cancel();
    async void StartScan(object sender, RoutedEventArgs e) => await Analyze();

    async Task Analyze()
    {
        int days = int.Parse((string)((ComboBoxItem)Days.SelectedItem).Tag);
        bool deep = Deep.IsChecked == true;
        await Run(async (token, progress) =>
        {
            Status.Text = "Checking C: …";
            var result = await Task.Run(() => SpaceMaker.Scan("C", goal, token, progress, deep, days), token);
            token.ThrowIfCancellationRequested();
            report = result;
            Cache.Text = Storage.Size(report.Cache);
            Moves.Text = Storage.Size(report.Movable);
            Render(null);
            Status.Text = $"{(deep ? "Deep" : "Targeted")} scan   /   {report.Areas.Count} locations   /   Cache age {days}+ days   /   {report.Skipped:N0} skipped   /   Estimates exclude Windows-managed cleanup";
        });
    }

    void Column(string caption, string binding, int width = 0, string? sort = null)
    {
        var style = new Style(typeof(TextBlock));
        style.Setters.Add(new Setter(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis));
        style.Setters.Add(new Setter(ToolTipProperty, new Binding(binding)));
        Items.Columns.Add(new DataGridTextColumn
        {
            Header = caption, Binding = new Binding(binding), SortMemberPath = sort ?? binding, ElementStyle = style,
            Width = width == 0 ? new DataGridLength(1, DataGridLengthUnitType.Star) : new DataGridLength(width)
        });
    }

    void Render(SpaceArea? selected)
    {
        if (report == null) return;
        rendering = true;
        area = selected;
        Intro.Visibility = Visibility.Collapsed;
        Filter.Clear();
        Items.ItemsSource = null;
        Items.Columns.Clear();
        Items.SelectionMode = area == null ? DataGridSelectionMode.Single : DataGridSelectionMode.Extended;
        Heading.Text = area?.Name ?? "Storage categories";
        Back.Visibility = Pick.Visibility = area == null ? Visibility.Collapsed : Visibility.Visible;
        if (area == null)
        {
            Column("Location", "Name");
            Column("Logical size", "Size", 115, "Logical");
            Column("Candidates", "Review", 115, "Potential");
            Column("Files", "Files", 86);
            Column("Action", "Next", 158);
            Items.ItemsSource = report.Areas.Where(a => a.Logical > 0 || a.Skipped > 0).ToList();
        }
        else
        {
            Column("File", "Name");
            Column("Allocated", "Size", 118, "Allocated");
            Column("Last modified", "Age", 120, "Written");
            Column("Full path", "Path");
            Items.ItemsSource = area.Candidates;
        }
        rendering = false;
        if (area == null && Items.Items.Count > 0) Items.SelectedIndex = 0;
        RefreshSelection();
    }
    void Home(object sender, RoutedEventArgs e) => Render(null);
    void FilterRows(object sender, TextChangedEventArgs e)
    {
        if (rendering || Items?.ItemsSource == null) return;
        string query = Filter.Text.Trim();
        Items.Items.Filter = row => (row switch
        {
            SpaceArea a => a.Name + " " + a.Path + " " + a.Next,
            SpaceFile f => f.Path,
            _ => ""
        }).Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    void Changed(object sender, SelectionChangedEventArgs e) { if (!rendering) RefreshSelection(); }
    void RefreshSelection()
    {
        var focus = area ?? Items.SelectedItem as SpaceArea;
        RevealPath.Visibility = focus == null ? Visibility.Collapsed : Visibility.Visible;
        Docker.Visibility = focus?.Name == "Docker Desktop" ? Visibility.Visible : Visibility.Collapsed;
        ActionButton.IsEnabled = focus != null && Items.SelectedItems.Count > 0;
        FocusName.Text = focus?.Name ?? "Space plan";
        Hint.Text = focus?.Advice ?? "Choose a category to inspect it.";
        Location.Text = (Items.SelectedItem as SpaceFile)?.Path ?? focus?.Path ?? "";
        if (area == null)
        {
            Selection.Text = focus == null ? "Select a category." : $"{focus.Files:N0} files   ·   {focus.Skipped:N0} skipped   ·   {focus.Candidates.Count:N0} candidates";
            ActionButton.Content = focus?.Name == "Recycle Bin" ? "Open Recycle Bin" :
                focus?.Action == Relief.Inspect ? "Explore folder" : focus?.Next ?? "Review";
        }
        else
        {
            long selected = Items.SelectedItems.Cast<SpaceFile>().Sum(f => f.Allocated);
            Selection.Text = selected == 0 ? "Use Ctrl or Shift to select files." : $"{Items.SelectedItems.Count:N0} selected   /   {Storage.Size(selected)}";
            ActionButton.Content = area.Action == Relief.Move ? "Choose destination" : "Review removal";
        }
    }
    void ToGoal(object sender, RoutedEventArgs e)
    {
        if (area == null) return;
        long remaining = Math.Max(0, goal - free);
        Items.UnselectAll();
        if (remaining == 0) { Status.Text = "Current free space already meets the goal."; return; }
        var selected = new List<SpaceFile>();
        foreach (var file in Items.Items.Cast<SpaceFile>().OrderByDescending(f => f.Allocated))
        {
            selected.Add(file);
            if ((remaining -= file.Allocated) <= 0) break;
        }
        Items.SelectFiles(selected);
        RefreshSelection();
    }

    void OpenArea(object sender, RoutedEventArgs e)
    {
        if (area == null && Items.SelectedItem is SpaceArea selected && selected.Potential > 0) Render(selected);
    }
    async void Action(object sender, RoutedEventArgs e)
    {
        if (area != null) { await Review(); return; }
        if (Items.SelectedItem is not SpaceArea selected) return;
        if (selected.Name == "Recycle Bin") { OpenBin(sender, e); return; }
        if (selected.Potential > 0) { Render(selected); return; }
        if (selected.Action == Relief.Windows) { OpenSettings("storagerecommendations"); return; }
        if (selected.Action == Relief.Apps) { OpenSettings("appsfeatures"); return; }
        if (!Directory.Exists(selected.Path)) { ShowFolder(sender, e); return; }
        await Run(async (token, progress) =>
        {
            var data = await Task.Run(() => Scanner.Scan([selected.Path], token, progress), token);
            Status.Text = $"{data.Skipped} paths skipped in this location";
            new SpaceWindow(data, selected.Path) { Owner = this }.ShowDialog();
        });
    }

    async Task Review()
    {
        var selection = Items.SelectedItems.Cast<SpaceFile>().ToList();
        if (selection.Count == 0 || area == null) return;
        bool move = area.Action == Relief.Move;
        string? folder = null;
        if (move)
        {
            var picker = new OpenFolderDialog { Title = "Choose a private folder on another fixed NTFS drive" };
            if (picker.ShowDialog(this) != true) return;
            folder = picker.FolderName;
        }
        SpaceAction.Receipt? result = null;
        await Run(async (token, progress) =>
        {
            var plan = await Task.Run(() => SpaceAction.Prepare(selection, folder, token, progress), token);
            token.ThrowIfCancellationRequested();
            if (plan.Files.Count == 0) { Status.Text = "No eligible files remain. " + plan.FirstSkip; return; }
            var review = new ReviewWindow(plan, area.Name) { Owner = this };
            if (review.ShowDialog() != true) { Status.Text = "Review canceled. No files changed."; return; }
            result = await Task.Run(() => plan.Apply(token, progress), token);
        });
        if (result == null) return;
        MessageBox.Show(this, $"{result.Completed:N0} {(move ? "moved" : "cleared")}   ·   {result.Retained:N0} retained\nReleased allocation   {Storage.Size(result.Allocation)}\nObserved C: free space change   {Storage.Size(result.FreeChange)}\nOther disk activity affects this measurement.\n\nReceipt\n{result.Log}" +
            (move ? "\n\nTo restore, move verified files back from\n" + result.Destination : ""), "Space Maker results");
        report = null;
        area = null;
        Items.ItemsSource = null;
        Cache.Text = Moves.Text = Gap.Text = "—";
        Intro.Visibility = Visibility.Visible;
        Back.Visibility = Pick.Visibility = Visibility.Collapsed;
        if (Scan.IsEnabled) await Analyze();
    }

    void ShowFolder(object sender, RoutedEventArgs e)
    {
        if (Items.SelectedItem is SpaceArea { Name: "Recycle Bin" }) { OpenBin(sender, e); return; }
        try
        {
            var path = Location.Text;
            var folder = Storage.Local(Directory.Exists(path) ? path : Path.GetDirectoryName(path)!);
            var start = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"));
            start.ArgumentList.Add(folder);
            Process.Start(start);
        }
        catch (Exception ex) { Status.Text = ex.Message; }
    }

    void WindowsSettings(object sender, RoutedEventArgs e) => OpenSettings((string)((Button)sender).Tag);
    void DiskCleanup(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cleanmgr.exe"))
                { ArgumentList = { "/d", "C:" } });
        }
        catch (Exception) { OpenSettings("storagesense"); }
    }
    void OpenBin(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo("shell:RecycleBinFolder") { UseShellExecute = true }); }
        catch (Exception ex) { Status.Text = ex.Message; }
    }
    void OpenSettings(string page)
    {
        try { Process.Start(new ProcessStartInfo("ms-settings:" + page) { UseShellExecute = true }); }
        catch (Exception e) { Status.Text = e.Message; }
    }

    async void DockerUsage(object sender, RoutedEventArgs e)
    {
        await Run(async (token, _) =>
        {
            var exe = new[] {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"Docker\Docker\resources\bin\docker.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Programs\DockerDesktop\resources\bin\docker.exe")
            }.FirstOrDefault(File.Exists);
            if (exe == null) throw new IOException("Docker Desktop CLI not found in standard locations.");
            var start = new ProcessStartInfo(Storage.Local(exe))
            {
                WorkingDirectory = Path.GetDirectoryName(exe)!, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                ArgumentList = { "--host", "npipe:////./pipe/docker_engine", "system", "df" }
            };
            foreach (var key in start.Environment.Keys.Where(k => k.StartsWith("DOCKER_", StringComparison.OrdinalIgnoreCase)).ToArray())
                start.Environment.Remove(key);
            Status.Text = "Checking the local Docker engine…";
            using var process = Process.Start(start) ?? throw new IOException("Docker could not start.");
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            using var timer = CancellationTokenSource.CreateLinkedTokenSource(token);
            timer.CancelAfter(TimeSpan.FromSeconds(45));
            try { await process.WaitForExitAsync(timer.Token); }
            catch (OperationCanceledException) { if (!process.HasExited) process.Kill(); throw; }
            await stderr;
            if (process.ExitCode != 0) throw new IOException("Docker’s local engine is unavailable. Start Docker Desktop and retry.");
            string output = await stdout;
            MessageBox.Show(this, output + "\nReclaimable space inside Docker can differ from space returned to C:. Review unused builds in Docker Desktop. Preserve volumes and active projects.", "Local Docker usage");
            Status.Text = "Docker usage inspected. No Docker data changed.";
        });
    }
}

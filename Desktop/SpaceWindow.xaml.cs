using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Steward;

namespace WorkspaceSteward;

public partial class SpaceWindow : Window
{
    readonly Report report;
    SpaceMap.Folder? current;
    public SpaceWindow(Report data, string? focus)
    {
        InitializeComponent();
        report = data;
        Display(focus == null ? null : data.Map.Find(focus));
    }
    void Display(SpaceMap.Folder? folder)
    {
        current = folder;
        Current.Text = folder?.Path ?? "All scanned locations";
        Current.ToolTip = Current.Text;
        UpButton.IsEnabled = folder != null;
        Folders.Columns[2].Visibility = folder == null ? Visibility.Collapsed : Visibility.Visible;
        var children = folder?.Children ?? report.Map.Roots;
        Folders.ItemsSource = children.OrderByDescending(c => c.Bytes).ToList();
        Summary.Text = $"{Storage.Size(folder?.Bytes ?? report.Bytes)} logical   /   {children.Count:N0} subfolders   /   {Storage.Size(folder?.Direct ?? 0)} in direct files   /   {report.Skipped} skipped in scan";
        Describe(folder);
    }
    void Describe(SpaceMap.Folder? folder)
    {
        Largest.Text = folder?.LargestBytes > 0 ? "Largest file   " + folder.Top : "Double-click a folder to drill down. Sizes include nested projects and hard-linked names.";
    }
    void Selected(object sender, SelectionChangedEventArgs e) => Describe(Folders.SelectedItem as SpaceMap.Folder ?? current);
    void Home(object sender, RoutedEventArgs e) => Display(null);
    void Up(object sender, RoutedEventArgs e) => Display(current?.Parent);
    void Enter(object sender, RoutedEventArgs e)
    {
        if (Folders.SelectedItem is SpaceMap.Folder folder) Display(folder);
    }
    void Reveal(object sender, RoutedEventArgs e)
    {
        if ((Folders.SelectedItem as SpaceMap.Folder ?? current) is not SpaceMap.Folder folder) return;
        try
        {
            var start = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"));
            start.ArgumentList.Add(Storage.Local(folder.Path));
            Process.Start(start);
        }
        catch (Exception error) { MessageBox.Show(this, error.Message); }
    }
}

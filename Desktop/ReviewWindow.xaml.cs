using System.Windows;
using Steward;

namespace WorkspaceSteward;

public partial class ReviewWindow : Window
{
    public ReviewWindow(SpaceAction plan, string label)
    {
        InitializeComponent();
        bool move = plan.Kind == Relief.Move;
        Title = "C: Space Maker · Final review";
        Headline.Text = move ? "Move verified copies off C:" : "Clear selected caches permanently";
        Locations.Text = move ? $"{label}\nTo   {plan.Destination}" : label;
        Items.Columns[0].Header = "Exact source path";
        Items.ItemsSource = plan.Files.Select(f => new { Relative = f.Path, f.Size }).ToList();
        Summary.Text = $"{plan.Files.Count:N0} selected   /   {Storage.Size(plan.Bytes)} allocated   /   {plan.Unavailable} unavailable";
        Confirm.Content = move ? "Move files" : "Permanently clear";
        Warning.Text = move
            ? "Originals are removed only after the new files and any download marks are verified. Use a private destination. Existing shortcuts may break."
            : "These files will be removed without a backup and bypass the Recycle Bin. Close the app that owns the cache. It may rebuild or download content again.";
    }

    public ReviewWindow(Cleanup plan)
    {
        InitializeComponent();
        Locations.Text = $"Source   {plan.Source}\nArchive   {plan.Archive}";
        Items.ItemsSource = plan.Items;
        Confirm.IsEnabled = plan.Expected > 0;
        Summary.Text = plan.Expected > 0
            ? $"{plan.Items.Count:N0} cache files   /   Estimated net gain on source drive   {Storage.Size(plan.Expected)}"
            : "No positive gain. Keep the originals or choose another drive for the archive.";
    }
    void Accept(object sender, RoutedEventArgs e) => DialogResult = true;
}

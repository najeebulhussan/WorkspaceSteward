using System.Windows;
using Steward;

namespace WorkspaceSteward;

public partial class ReviewWindow : Window
{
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

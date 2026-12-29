using Avalonia.Controls;
using Avalonia.Interactivity;
using TrailMateCenter.ViewModels;

namespace TrailMateCenter.Views;

public partial class RouteMapButton : UserControl
{
    public RouteMapButton() => InitializeComponent();

    private async void Open(object? sender, RoutedEventArgs args)
    {
        if (DataContext is not OutdoorViewModel vm || TopLevel.GetTopLevel(this) is not Window owner) return;
        try
        {
            var editor = new RouteMapWindow(vm);
            await editor.ShowDialog(owner);
        }
        catch (Exception ex) { vm.Status = ex.Message; }
    }
}

using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using TrailMateCenter.ViewModels;

namespace TrailMateCenter.Views;

public partial class DeviceLibraryView : UserControl
{
    public DeviceLibraryView() => InitializeComponent();

    private void LocateTeam(object? sender, RoutedEventArgs args)
    {
        if (DataContext is not DeviceLibraryViewModel { TeamRecord: { LatitudeE7: int y, LongitudeE7: int x } item }) return;
        var owner = this.GetVisualAncestors().OfType<Control>().Select(c => c.DataContext)
            .FirstOrDefault(value => value is DeviceSlot or MainWindowViewModel);
        MapViewModel map;
        if (owner is DeviceSlot slot) { slot.Page = 0; map = slot.Map; }
        else if (owner is MainWindowViewModel main) { main.SelectedTabIndex = 0; map = main.Map; }
        else return;
        map.AddWaypoint(null, y / 1e7, x / 1e7, $"Team · {item.Kind} · {item.Peer:X8}");
        map.FocusOn(y / 1e7, x / 1e7, 15);
    }

    private void Locate(object? sender, RoutedEventArgs args)
    {
        if (DataContext is not DeviceLibraryViewModel { Peer: { LatE7: int y, LonE7: int x } peer }) return;
        var owner = this.GetVisualAncestors().OfType<Control>().Select(c => c.DataContext)
            .FirstOrDefault(value => value is DeviceSlot or MainWindowViewModel);
        MapViewModel map;
        if (owner is DeviceSlot slot) { slot.Page = 0; map = slot.Map; }
        else if (owner is MainWindowViewModel main) { main.SelectedTabIndex = 0; map = main.Map; }
        else return;
        map.AddWaypoint(null, y / 1e7, x / 1e7, peer.Label);
        map.FocusOn(y / 1e7, x / 1e7, 15);
    }
}

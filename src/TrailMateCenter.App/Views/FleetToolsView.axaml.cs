using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Interactivity;
using TrailMateCenter.Localization;
using TrailMateCenter.Services;
using TrailMateCenter.ViewModels;

namespace TrailMateCenter.Views;

public partial class FleetToolsView : UserControl
{
    private ManagementSession? _consent;

    public FleetToolsView()
    {
        InitializeComponent();
        Consent.IsCheckedChanged += (_, _) =>
            _consent = Consent.IsChecked == true && DataContext is DeviceSlot slot ? slot.Session : null;
        DataContextChanged += (_, _) =>
        {
            Consent.IsChecked = false;
            _consent = null;
            Notice.Text = "";
        };
    }

    private void Revoke(object? sender, RoutedEventArgs args)
    {
        if (DataContext is DeviceSlot slot) slot.Fleet.StopSharing();
        Consent.IsChecked = false;
        Notice.Text = "";
    }

    private void Launch(object? sender, RoutedEventArgs args)
    {
        if (sender is not Button { Tag: string tool } || DataContext is not DeviceSlot slot) return;
        var consent = _consent;
        Consent.IsChecked = false;
        var locale = LocalizationService.Instance;
        try
        {
            var language = locale.CurrentCulture.TwoLetterISOLanguageName == "zh" ? "zh-Hans" : "en";
            var uri = slot.Fleet.ShareSelected(slot, tool, language, consent);
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
            Notice.Text = locale.Format("Tools.FleetShared", slot.Port);
        }
        catch (Exception)
        {
            slot.Fleet.StopSharing();
            Notice.Text = locale.GetString("Tools.ShareFailure");
        }
    }
}

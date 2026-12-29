using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Interactivity;
using TrailMateCenter.Services;
using TrailMateCenter.ViewModels;

namespace TrailMateCenter.Views;

public partial class DeviceToolsView : UserControl
{
    public DeviceToolsView()
    {
        InitializeComponent();
        ShareConsent.IsCheckedChanged += (_, _) =>
        {
            ShareConsent.Tag = ShareConsent.IsChecked == true && DataContext is MainWindowViewModel vm
                ? vm.AuthorSession : null;
        };
    }

    private void StopSharing(object? sender, RoutedEventArgs args)
    {
        if (DataContext is MainWindowViewModel vm) vm.Fleet.StopSharing();
        ShareConsent.IsChecked = false;
        Failure.Text = "";
    }

    private void OpenTool(object? sender, RoutedEventArgs args)
    {
        if (sender is not Button { Tag: string tool } ||
            DataContext is not MainWindowViewModel vm) return;

        Failure.Text = "";
        Address.IsVisible = false;
        try
        {
            var language = vm.SelectedLanguage?.Culture.TwoLetterISOLanguageName == "zh" ? "zh-Hans" : "en";
            string url;
            bool shared = vm.IsConnected;
            if (shared && (tool == "flash" || ShareConsent.IsChecked != true ||
                vm.AuthorSession == null || ShareConsent.Tag != vm.AuthorSession))
            {
                ShareConsent.IsChecked = false;
                Failure.Text = Localization.LocalizationService.Instance.GetString("Tools.ShareConsent");
                return;
            }
            ShareConsent.IsChecked = false;
            if (tool == "flash")
                url = $"https://vicliu624.github.io/trail-mate/?lang={language}#webflasher";
            else
            {
                url = vm.Fleet.OpenPage(tool, language, shared ? vm.SharedTool(tool) : null).AbsoluteUri;
            }
            Address.Text = shared ? "" : url;
            Address.IsVisible = !shared;
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            vm.Fleet.StopSharing();
            Failure.Text = vm.IsConnected ? Localization.LocalizationService.Instance.GetString("Tools.ShareFailure") : ex.Message;
        }
    }
}

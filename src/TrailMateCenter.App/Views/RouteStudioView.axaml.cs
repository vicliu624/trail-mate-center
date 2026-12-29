using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using TrailMateCenter.Localization;
using TrailMateCenter.ViewModels;

namespace TrailMateCenter.Views;

public partial class RouteStudioView : UserControl
{
    public RouteStudioView() => InitializeComponent();
    private async void SaveKml(object? sender, RoutedEventArgs args) => await Save(false);
    private async void SaveSigned(object? sender, RoutedEventArgs args) => await Save(true);

    private async Task Save(bool signed)
    {
        if (DataContext is not OutdoorViewModel vm) return;
        await vm.RunAsync(async token =>
        {
            var bytes = signed ? vm.ExportSigned() : vm.Draft().Bytes;
            var extension = signed ? "zip" : "kml";
            using var file = await TopLevel.GetTopLevel(this)!.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                SuggestedFileName = signed ? "trailmate-signed.zip" : "route.kml",
                DefaultExtension = extension,
                FileTypeChoices = [new FilePickerFileType(extension.ToUpperInvariant()) { Patterns = ["*." + extension] }],
                ShowOverwritePrompt = true
            });
            if (file == null) { vm.Status = ""; return; }
            token.ThrowIfCancellationRequested();
            await using var output = await file.OpenWriteAsync();
            output.SetLength(0);
            await output.WriteAsync(bytes, token);
            await output.FlushAsync(token);
            vm.Status = LocalizationService.Instance.GetString("Tools.StudioSaved");
        });
    }
}

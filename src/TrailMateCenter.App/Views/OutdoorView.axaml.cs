using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using TrailMateCenter.ViewModels;

namespace TrailMateCenter.Views;

public partial class OutdoorView : UserControl
{
    public OutdoorView() => InitializeComponent();

    private async void ChoosePackage(object? sender, RoutedEventArgs args)
    {
        if (DataContext is not OutdoorViewModel vm) return;
        await vm.RunAsync(async token =>
        {
            using var file = (await TopLevel.GetTopLevel(this)!.StorageProvider.OpenFilePickerAsync(
                new FilePickerOpenOptions { FileTypeFilter = [new FilePickerFileType("Trail Mate ZIP") { Patterns = ["*.zip"] }] }))
                .SingleOrDefault();
            if (file == null) { vm.Status = ""; return; }
            await using var input = await file.OpenReadAsync();
            await vm.SelectPackageAsync(input, token);
        });
    }

    private async void SaveOriginal(object? sender, RoutedEventArgs args)
    {
        if (DataContext is not OutdoorViewModel { Selected: { } selected, CanSave: true } vm) return;
        await vm.RunAsync(async token =>
        {
            using var file = await TopLevel.GetTopLevel(this)!.StorageProvider.SaveFilePickerAsync(
                new FilePickerSaveOptions { SuggestedFileName = selected.Name, ShowOverwritePrompt = true });
            if (file == null) { vm.Status = ""; return; }
            token.ThrowIfCancellationRequested();
            await using var output = await file.OpenWriteAsync();
            await vm.WriteOriginalAsync(output, token);
        });
    }

    private async void ChooseRoute(object? sender, RoutedEventArgs args)
    {
        if (DataContext is not OutdoorViewModel vm) return;
        await vm.RunAsync(async token =>
        {
            using var file = (await TopLevel.GetTopLevel(this)!.StorageProvider.OpenFilePickerAsync(
                new FilePickerOpenOptions { FileTypeFilter = [new FilePickerFileType("KML") { Patterns = ["*.kml"] }] }))
                .SingleOrDefault();
            if (file == null) { vm.Status = ""; return; }
            await using var input = await file.OpenReadAsync();
            await vm.SelectRouteAsync(file.Name, input, token);
        });
    }
}

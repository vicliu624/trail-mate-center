using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using TrailMateCenter.ViewModels;

namespace TrailMateCenter.Views;

public partial class WeaveView : UserControl
{
    public WeaveView() => InitializeComponent();

    private async void Import(object? sender, RoutedEventArgs args)
    {
        if (DataContext is not WeaveViewModel vm) return;
        await vm.RunAsync(async token =>
        {
            using var file = (await TopLevel.GetTopLevel(this)!.StorageProvider.OpenFilePickerAsync(
                new FilePickerOpenOptions { FileTypeFilter = [new FilePickerFileType("WVK1") { Patterns = ["*.bin"] }] }))
                .SingleOrDefault();
            if (file == null) { vm.Status = ""; return; }
            await using var input = await file.OpenReadAsync();
            await vm.ImportAsync(input, token);
        });
    }
}

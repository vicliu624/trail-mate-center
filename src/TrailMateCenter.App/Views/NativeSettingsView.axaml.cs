using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using TrailMateCenter.Localization;
using TrailMateCenter.Services;
using TrailMateCenter.ViewModels;

namespace TrailMateCenter.Views;

public partial class NativeSettingsView : UserControl
{
    private static readonly FilePickerFileType Format = new("Trail Mate (.tmbak)") { Patterns = ["*.tmbak"] };

    public NativeSettingsView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => ArchivePassword.Text = ArchiveRepeat.Text = "";
    }

    private async void ExportConfig(object? sender, RoutedEventArgs args)
    {
        if (DataContext is not NativeSettingsViewModel vm) return;
        try
        {
            if (ArchivePassword.Text != ArchiveRepeat.Text || string.IsNullOrEmpty(ArchivePassword.Text))
                throw new InvalidOperationException(LocalizationService.Instance.GetString("Tools.ArchiveHint"));
            var data = await vm.BackupAsync(ArchivePassword.Text);
            if (DataContext != vm || TopLevel.GetTopLevel(this) is not { } window) return;
            using var file = await window.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                SuggestedFileName = "trailmate-settings.tmbak",
                DefaultExtension = "tmbak",
                FileTypeChoices = [Format],
                ShowOverwritePrompt = true
            });
            if (file == null || DataContext != vm) return;
            await using var output = await file.OpenWriteAsync();
            output.SetLength(0);
            await output.WriteAsync(data);
            await output.FlushAsync();
            vm.Status = LocalizationService.Instance.GetString("Tools.AuthorSaved");
        }
        catch (Exception e) { vm.Status = e.Message; }
        finally { ArchivePassword.Text = ArchiveRepeat.Text = ""; }
    }

    private async void ImportConfig(object? sender, RoutedEventArgs args)
    {
        if (DataContext is not NativeSettingsViewModel vm) return;
        try
        {
            using var file = (await TopLevel.GetTopLevel(this)!.StorageProvider.OpenFilePickerAsync(
                new FilePickerOpenOptions { FileTypeFilter = [Format] })).SingleOrDefault();
            if (file == null || DataContext != vm) return;
            await using var input = await file.OpenReadAsync();
            var buffer = new byte[ConfigurationArchive.Maximum + 1];
            int count = await input.ReadAtLeastAsync(buffer, buffer.Length, false);
            if (DataContext == vm) await vm.ImportAsync(buffer[..count], ArchivePassword.Text ?? "");
        }
        catch (Exception e) { vm.Status = e.Message; }
        finally { ArchivePassword.Text = ArchiveRepeat.Text = ""; }
    }
}

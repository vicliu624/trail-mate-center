using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using TrailMateCenter.Localization;
using TrailMateCenter.Services;

namespace TrailMateCenter.Views;

public partial class AuthorIdentityView : UserControl
{
    private static readonly FilePickerFileType BackupFile = new("Trail Mate (.tmid)") { Patterns = ["*.tmid"] };
    private static LocalizationService Loc => LocalizationService.Instance;
    private static readonly string Pending = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TrailMateCenter", "restore-checks");
    private byte[]? _encrypted;
    private AuthorRestorePreview? _preview;
    private RadioRestorePreview? _radioPreview;
    private static readonly FilePickerFileType RadioFile = new("Trail Mate (.tmrf)") { Patterns = ["*.tmrf"] };
    private FilePickerFileType SelectedFile => Kind.SelectedIndex == 0 ? BackupFile : RadioFile;

    public AuthorIdentityView()
    {
        InitializeComponent();
        Kind.SelectionChanged += (_, _) => { Cancel(null, new RoutedEventArgs()); Author.IsVisible = false; };
        DataContextChanged += (_, _) =>
        {
            ClearPreview();
            ClearPasswords();
            Author.IsVisible = false;
            Status.Text = "";
        };
    }

    private void ClearPreview()
    {
        _encrypted = null;
        _preview = null;
        _radioPreview = null;
        Confirmation.IsVisible = false;
        RestoreConsent.IsChecked = false;
    }

    private void ClearPasswords()
    {
        Password.Text = Repeat.Text = "";
        ExportConsent.IsChecked = false;
    }

    private void Cancel(object? sender, RoutedEventArgs args)
    {
        ClearPreview();
        ClearPasswords();
        Status.Text = "";
    }

    private async Task Run(Func<ManagementSession, Task> action)
    {
        if (!PanelBody.IsEnabled || DataContext is not ManagementSession session) return;
        PanelBody.IsEnabled = false;
        Status.Text = "…";
        try { await action(session); }
        catch (Exception ex)
        {
            if (DataContext == session) Status.Text = ex.Message;
        }
        finally
        {
            ClearPasswords();
            PanelBody.IsEnabled = true;
        }
    }

    private static string CheckPath(DeviceAuthor author) =>
        Path.Combine(Pending, $"{author.Fingerprint}-{author.Generation}.json");

    private static void Remember(DeviceAuthor author)
    {
        Directory.CreateDirectory(Pending);
        using var file = new FileStream(CheckPath(author), FileMode.Create, FileAccess.Write, FileShare.None);
        JsonSerializer.Serialize(file, author);
        file.Flush(true);
    }

    private async void Verify(object? sender, RoutedEventArgs args) => await Run(async session =>
    {
        ClearPreview();
        Author.IsVisible = false;
        if (Kind.SelectedIndex != 0)
        {
            var radio = await new RadioBackup(session).ReadAsync(Kind.SelectedIndex, session.Lifetime);
            session.Lifetime.ThrowIfCancellationRequested();
            Author.Text = Loc.Format("Tools.RadioInfo", radio.Protocol, radio.PublicKey ?? "—", radio.Generation);
            Author.IsVisible = true;
            var check = RadioPath(radio);
            if (File.Exists(check) && JsonSerializer.Deserialize<RadioIdentity>(File.ReadAllBytes(check)) == radio)
            {
                Status.Text = Loc.GetString("Tools.AuthorConfirmed");
                File.Delete(check);
            }
            else Status.Text = Loc.GetString("Tools.AuthorVerified");
            return;
        }
        var author = await DeviceAuthor.ProveAsync(session, session.Lifetime);
        session.Lifetime.ThrowIfCancellationRequested();
        Author.Text = Loc.Format("Tools.AuthorInfo", author.Fingerprint, author.Generation, author.Delivery);
        Author.IsVisible = true;
        var path = CheckPath(author);
        if (File.Exists(path) && JsonSerializer.Deserialize<DeviceAuthor>(File.ReadAllBytes(path)) == author)
        {
            Status.Text = Loc.GetString("Tools.AuthorConfirmed");
            File.Delete(path);
        }
        else Status.Text = Loc.GetString("Tools.AuthorVerified");
    });

    private async void Export(object? sender, RoutedEventArgs args) => await Run(async session =>
    {
        ClearPreview();
        var password = Password.Text ?? "";
        if (ExportConsent.IsChecked != true || password != Repeat.Text || password.EnumerateRunes().Count() < 12)
            throw new InvalidOperationException(Loc.GetString("Tools.AuthorRequired"));
        var provider = TopLevel.GetTopLevel(this)!.StorageProvider;
        using var file = await provider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            SuggestedFileName = Kind.SelectedIndex switch { 1 => "meshcore.tmrf", 2 => "meshtastic.tmrf", _ => "trailmate-author.tmid" },
            DefaultExtension = Kind.SelectedIndex == 0 ? "tmid" : "tmrf",
            FileTypeChoices = [SelectedFile],
            ShowOverwritePrompt = true
        });
        if (file == null) { Status.Text = ""; return; }
        var data = Kind.SelectedIndex == 0
            ? await new AuthorBackup(session).ExportAsync(password, true, session.Lifetime)
            : await new RadioBackup(session).ExportAsync(Kind.SelectedIndex, password, true, session.Lifetime);
        await using (var output = await file.OpenWriteAsync())
        {
            output.SetLength(0);
            await output.WriteAsync(data);
            await output.FlushAsync();
        }
        Status.Text = Loc.GetString("Tools.AuthorSaved");
    });

    private async void Preview(object? sender, RoutedEventArgs args) => await Run(async session =>
    {
        ClearPreview();
        using var file = (await TopLevel.GetTopLevel(this)!.StorageProvider.OpenFilePickerAsync(
            new FilePickerOpenOptions { FileTypeFilter = [SelectedFile] })).SingleOrDefault();
        if (file == null) { Status.Text = ""; return; }
        await using var input = await file.OpenReadAsync();
        var buffer = new byte[505];
        int length = await input.ReadAtLeastAsync(buffer, buffer.Length, false, session.Lifetime);
        var data = buffer[..length];
        if (Kind.SelectedIndex == 0)
        {
            var preview = await new AuthorBackup(session).PreviewAsync(data, Password.Text ?? "", session.Lifetime);
            session.Lifetime.ThrowIfCancellationRequested();
            Comparison.Text = Loc.Format("Tools.AuthorCompare", preview.Target.Fingerprint, preview.Target.Generation,
                preview.Backup.Fingerprint, preview.Backup.Generation, preview.Expected.Generation);
            _preview = preview;
        }
        else
        {
            var radio = await new RadioBackup(session).PreviewAsync(Kind.SelectedIndex, data, Password.Text ?? "", session.Lifetime);
            session.Lifetime.ThrowIfCancellationRequested();
            Comparison.Text = Loc.Format("Tools.AuthorCompare", radio.Target.PublicKey ?? "—", radio.Target.Generation,
                radio.Backup.PublicKey!, radio.Backup.Generation, radio.Expected.Generation);
            _radioPreview = radio;
        }
        _encrypted = data;
        Confirmation.IsVisible = true;
        Status.Text = Loc.GetString("Tools.AuthorAgain");
    });

    private static string RadioPath(RadioIdentity radio) =>
        Path.Combine(Pending, $"{radio.Protocol}-{radio.PublicKey}-{radio.Generation}.json");

    private static void RememberRadio(RadioIdentity radio)
    {
        Directory.CreateDirectory(Pending);
        using var file = new FileStream(RadioPath(radio), FileMode.Create, FileAccess.Write, FileShare.None);
        JsonSerializer.Serialize(file, radio);
        file.Flush(true);
    }

    private async void Restore(object? sender, RoutedEventArgs args) => await Run(async session =>
    {
        if ((_preview == null && _radioPreview == null) || _encrypted == null || RestoreConsent.IsChecked != true)
            throw new InvalidOperationException(Loc.GetString("Tools.AuthorReplace"));
        var preview = _preview;
        var radio = _radioPreview;
        var bytes = _encrypted;
        ClearPreview();
        Author.IsVisible = false;
        var recorded = false;
        try
        {
            var reboot = radio == null
                ? await new AuthorBackup(session).RestoreAsync(preview!, bytes, Password.Text ?? "", true,
                    expected => { Remember(expected); recorded = true; }, session.Lifetime)
                : await new RadioBackup(session).RestoreAsync(radio, bytes, Password.Text ?? "", true,
                    expected => { RememberRadio(expected); recorded = true; }, session.Lifetime);
            Status.Text = Loc.GetString(reboot ? "Tools.AuthorReboot" : "Tools.AuthorUnknown");
        }
        catch (Exception ex) when (recorded)
        {
            Status.Text = Loc.GetString("Tools.AuthorUnknown") + " " + ex.Message;
        }
    });
}

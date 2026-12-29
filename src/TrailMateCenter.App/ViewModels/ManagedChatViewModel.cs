using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TrailMateCenter.Localization;
using TrailMateCenter.Services;

namespace TrailMateCenter.ViewModels;

public sealed partial class ManagedChatViewModel(ManagementSession session) : ObservableObject
{
    private readonly ManagedChat _chat = new(session, Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TrailMateCenter", "chat-receipts"));
    private static LocalizationService Locale => LocalizationService.Instance;
    public DeviceLibraryViewModel Library { get; } = new(session);
    [ObservableProperty] private bool _busy;
    [ObservableProperty] private bool _ready;
    [ObservableProperty] private string _summary = "";
    [ObservableProperty] private string _status = "";
    [ObservableProperty] private int _kind;
    [ObservableProperty] private int _channel;
    [ObservableProperty] private string _destination = "";
    [ObservableProperty] private string _text = "";
    [ObservableProperty] private ChatOperation? _selected;
    [ObservableProperty] private IReadOnlyList<ChatOperation> _history = [];

    private async Task RunAsync(Func<Task> action)
    {
        if (Busy) return;
        Busy = true;
        Status = "…";
        try { await action(); }
        catch (Exception ex) { Status = ex.Message; }
        finally { Busy = false; }
    }

    [RelayCommand]
    private Task LoadAsync() => RunAsync(async () =>
    {
        Ready = false;
        History = await _chat.LoadAsync(session.Lifetime);
        var protocol = _chat.Protocol switch { 1 => "Meshtastic", 2 => "MeshCore", _ => "Reticulum" };
        Summary = $"{protocol} · UTF-8 ≤ {_chat.MaxBytes} B · Team {_chat.Team ?? "—"}";
        Selected = History.FirstOrDefault();
        Status = Locale.GetString("Tools.ChatHelp");
        Ready = true;
    });

    [RelayCommand]
    private Task SendAsync() => RunAsync(async () =>
    {
        try
        {
            var result = await _chat.SendAsync(Kind, Channel, Destination, Text, session.Lifetime);
            Text = "";
            Show(result);
        }
        catch (Exception ex)
        {
            History = _chat.History();
            Selected = History.FirstOrDefault();
            Status = Locale.Format("Tools.ChatCheck", ex.Message);
        }
    });

    [RelayCommand]
    private Task RecoverAsync() => RunAsync(async () =>
    {
        if (Selected == null) { Status = Locale.GetString("Tools.ChatHelp"); return; }
        var result = await _chat.RecoverAsync(Selected, session.Lifetime);
        if (result == null) Status = Locale.GetString("Tools.ChatMissing");
        else Show(result);
        // Lookup refreshes the context. Require the user to inspect it before sending.
        Ready = false;
    });

    private void Show(ChatOperation operation)
    {
        History = _chat.History();
        Selected = History.First(x => x.Id == operation.Id);
        var receipt = operation.Receipt!;
        Status = Locale.Format("Tools.ChatResult", receipt.Submission, receipt.Delivery, receipt.Revision, receipt.Failure);
    }
}

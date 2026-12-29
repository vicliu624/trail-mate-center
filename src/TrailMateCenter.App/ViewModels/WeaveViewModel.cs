using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System.Collections.ObjectModel;
using System.Runtime.InteropServices;
using TrailMateCenter.Aprs;
using TrailMateCenter.Localization;
using TrailMateCenter.Services;
using TrailMateCenter.Transport;

namespace TrailMateCenter.ViewModels;

public sealed partial class WeaveViewModel : ObservableObject
{
    private readonly ISerialPortEnumerator _ports;
    private readonly Func<string, bool> _canOpen;
    private readonly Action<WeavePacket> _map;
    private readonly Queue<WeavePacket> _incoming = new();
    private bool _scheduled;
    private CancellationTokenSource? _operation;
    public ObservableCollection<WeavePacket> Packets { get; } = new();
    [ObservableProperty] private IReadOnlyList<SerialPortInfo> _available = [];
    [ObservableProperty] private SerialPortInfo? _selected;
    [ObservableProperty] private WeavePacket? _packet;
    [ObservableProperty] private bool _busy;
    [ObservableProperty] private bool _located;
    [ObservableProperty] private string _network = "";
    [ObservableProperty] private string _status = "";
    [ObservableProperty] private string _gateway = "";
    [ObservableProperty] private WriteableBitmap? _screen;
    [ObservableProperty] private string _recipient = "";
    [ObservableProperty] private string _draftText = "";
    [ObservableProperty] private bool _draftConsent;

    partial void OnRecipientChanged(string value) => DraftConsent = false;
    partial void OnDraftTextChanged(string value) => DraftConsent = false;

    public WeaveViewModel(ISerialPortEnumerator ports, AprsIsClient client, Func<string, bool> canOpen,
        Action<WeavePacket> map)
    {
        _ports = ports;
        _canOpen = canOpen;
        _map = map;
        client.Packet += (_, item) => Queue(item);
        client.StatusChanged += (_, status) => Dispatcher.UIThread.Post(() =>
            Gateway = $"Center APRS-IS · {status.State} · {status.Message} · TX {status.Sent} · Q {status.QueueLength}");
    }

    partial void OnPacketChanged(WeavePacket? value) => Located = value?.Located == true;

    partial void OnSelectedChanged(SerialPortInfo? value)
    {
        DraftConsent = false;
        Network = "";
        Screen?.Dispose();
        Screen = null;
    }

    private void Queue(WeavePacket item)
    {
        lock (_incoming)
        {
            if (_incoming.Count == 1000) _incoming.Dequeue();
            _incoming.Enqueue(item);
            if (_scheduled) return;
            _scheduled = true;
        }
        Dispatcher.UIThread.Post(() =>
        {
            WeavePacket[] buffer;
            lock (_incoming)
            {
                buffer = _incoming.ToArray();
                _incoming.Clear();
                _scheduled = false;
            }
            foreach (var incoming in buffer) Add(incoming);
        });
    }

    private void Add(WeavePacket item)
    {
        Packets.Insert(0, item);
        if (Packets.Count > 1000) Packets.RemoveAt(Packets.Count - 1);
    }

    public async Task RunAsync(Func<CancellationToken, Task> action)
    {
        if (Busy) return;
        using var cts = new CancellationTokenSource();
        _operation = cts;
        Busy = true;
        Status = "…";
        try { await action(cts.Token); }
        catch (Exception ex) { Status = ex.Message; }
        finally { Busy = false; _operation = null; }
    }

    [RelayCommand]
    private void Cancel() => _operation?.Cancel();

    [RelayCommand]
    private Task PortsAsync() => RunAsync(async token =>
    {
        var previous = Selected;
        Available = (await _ports.GetPortsAsync(token)).Where(p => _canOpen(p.PortName)).ToArray();
        Selected = Available.FirstOrDefault(p => p == previous);
        Status = LocalizationService.Instance.GetString("Tools.WeaveSelect");
    });

    [RelayCommand]
    private Task ReadAsync() => ReadDevice(false);

    [RelayCommand]
    private Task CaptureAsync() => ReadDevice(true);

    [RelayCommand]
    private Task OfferDraftAsync() => RunAsync(async token =>
    {
        var port = Selected;
        var loc = LocalizationService.Instance;
        var recipient = Recipient;
        var text = DraftText;
        if (port == null || !DraftConsent || !_canOpen(port.PortName) || !(await _ports.GetPortsAsync(token)).Contains(port))
            throw new InvalidOperationException(loc.GetString("Tools.WeaveSelect"));
        DraftConsent = false;
        try
        {
            await WeaveDraft.OfferAsync(port.PortName, recipient, text, token);
            Status = loc.GetString("Tools.DraftOffered");
            DraftText = "";
        }
        catch (Exception ex) when (ex is not ArgumentException)
        {
            Status = loc.Format("Tools.DraftUnknown", ex.Message);
        }
    });

    [RelayCommand]
    private Task MonitorAsync() => RunAsync(async token =>
    {
        var loc = LocalizationService.Instance;
        var selected = Selected;
        if (selected == null || !_canOpen(selected.PortName) || !(await _ports.GetPortsAsync(token)).Contains(selected))
            throw new InvalidOperationException(loc.GetString("Tools.WeaveSelect"));
        int received = 0;
        uint dropped = 0;
        try
        {
            await WeaveMonitor.ListenAsync(selected.PortName, sample =>
            {
                if (sample.Packet is { } packet)
                {
                    Queue(packet);
                    received++;
                }
                dropped = sample.Dropped;
                var count = received;
                Dispatcher.UIThread.Post(() =>
                {
                    if (_operation?.Token == token && !token.IsCancellationRequested)
                        Status = loc.Format("Tools.LiveCounts", selected.PortName, count, sample.Dropped);
                });
            }, token);
        }
        catch (NotSupportedException) { Status = loc.GetString("Tools.LiveUnsupported"); return; }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        Status = loc.Format("Tools.LiveStopped", received, dropped);
    });

    private Task ReadDevice(bool capture) => RunAsync(async token =>
    {
        var selected = Selected;
        if (selected == null || !_canOpen(selected.PortName) || !(await _ports.GetPortsAsync(token)).Contains(selected))
            throw new InvalidOperationException(LocalizationService.Instance.GetString("Tools.WeaveSelect"));
        var result = await WeaveUsb.ReadAsync(selected.PortName, capture, token);
        Network = result.Wifi + Environment.NewLine + result.Internet;
        Status = selected.PortName;
        if (result.Screen != null)
        {
            var bitmap = new WriteableBitmap(new PixelSize(320, 240), new Vector(96, 96),
                PixelFormat.Bgra8888, AlphaFormat.Opaque);
            using (var target = bitmap.Lock())
            {
                var row = new byte[320 * 4];
                for (int y = 0; y < 240; y++)
                {
                    for (int x = 0; x < 320; x++)
                    {
                        int offset = y * 640 + 2 * x;
                        int p = result.Screen[offset] | result.Screen[offset + 1] << 8;
                        row[4 * x] = (byte)((p & 31) * 255 / 31);
                        row[4 * x + 1] = (byte)(((p >> 5) & 63) * 255 / 63);
                        row[4 * x + 2] = (byte)((p >> 11) * 255 / 31);
                        row[4 * x + 3] = 255;
                    }
                    Marshal.Copy(row, 0, target.Address + y * target.RowBytes, row.Length);
                }
            }
            var previous = Screen;
            Screen = bitmap;
            previous?.Dispose();
        }
    });

    public async Task ImportAsync(Stream stream, CancellationToken token)
    {
        var records = await Task.Run(() => WeavePackets.ImportAsync(stream, token), token);
        foreach (var record in records.Reverse()) Add(record);
        Packet = records.FirstOrDefault(x => x.Located);
        Status = LocalizationService.Instance.Format("Tools.WeaveLoaded", records.Count);
    }

    [RelayCommand]
    private void Locate()
    {
        if (Packet?.Located == true) _map(Packet);
    }

    [RelayCommand]
    private void Clear()
    {
        Packet = null;
        Packets.Clear();
    }
}

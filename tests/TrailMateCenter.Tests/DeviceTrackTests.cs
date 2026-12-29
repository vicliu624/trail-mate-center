using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using TrailMateCenter.Protocol;
using TrailMateCenter.Services;
using TrailMateCenter.ViewModels;
using TrailMateCenter.Views;

namespace TrailMateCenter.Tests;

[Collection("Navigation UI")]
public sealed class DeviceTrackTests
{
    private static readonly byte[] Source = "lat,lon,ts,sat\n31,121,1,4\n32,122,2,6\n"u8.ToArray();
    private readonly List<int> _operations = [];
    private readonly CancellationTokenSource _cancel = new();
    private string _scenario = "";
    private byte[]? _snapshot;

    private Task<byte[]> Exchange(byte[] raw, CancellationToken token)
    {
        int op = raw[38];
        _operations.Add(op);
        raw[38] = 0;
        var body = Assert.IsType<object?[]>(ManagementWire.DecodeReply(raw));
        object?[] result;
        switch (op)
        {
            case 0: result = [1, 512, 320, 1, new object[] { 80, 81, 86, 87, 88 }, 7]; break;
            case 80:
                if (body[0] == null) result = [5, 32, new object[] { "hike.csv", 2, Source.Length, 0 }];
                else
                {
                    Assert.Equal(new object[] { 5, 32 }, (object[])body[0]!);
                    result = [_scenario == "changed" ? 6 : 5, null, null];
                }
                break;
            case 86:
                _snapshot = (byte[])body[0]!;
                Assert.Equal(5, body[1]);
                Assert.Equal("hike.csv", body[2]);
                if (_scenario == "cancel") _cancel.Cancel();
                result = [_snapshot, _scenario == "cancel" ? 1 : 3, Source.Length, Source.Length, 2];
                break;
            case 81:
                var start = (int)body[1]!;
                Assert.Equal(_snapshot, (byte[])body[0]!);
                var hash = SHA256.HashData(Source);
                if (_scenario == "corrupt") hash[0] ^= 1;
                if (start > 0) Assert.Equal(hash, (byte[])body[3]!);
                result = [_snapshot, Source.Length, hash, 2, Source[start..Math.Min(start + 20, Source.Length)], start];
                break;
            case 87:
            case 88:
                Assert.Equal(_snapshot, (byte[])body[0]!);
                result = [];
                break;
            default: throw new InvalidOperationException();
        }
        return Task.FromResult(ManagementWire.Encode(1, raw[4..20], raw[22..38], 0, result));
    }

    [Theory]
    [InlineData("changed")]
    [InlineData("cancel")]
    [InlineData("corrupt")]
    public async Task RejectInvalidOrCancelledSnapshots(string scenario)
    {
        _scenario = scenario;
        var tracks = new DeviceTracks(new ManagementSession(Exchange, default));
        if (scenario == "changed")
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => tracks.ListAsync(default));
            Assert.DoesNotContain(86, _operations);
            return;
        }
        var entry = Assert.Single(await tracks.ListAsync(default));
        var download = tracks.DownloadAsync(entry, null, _cancel.Token);
        if (scenario == "cancel") await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download);
        else await Assert.ThrowsAsync<InvalidDataException>(() => download);
        Assert.Equal(scenario == "cancel" ? 87 : 88, _operations.Last());
    }

    [AvaloniaFact]
    public async Task VerifiedTrackReachesDashboardAndPreservesOriginal()
    {
        var map = new MapViewModel();
        var vm = new OutdoorViewModel(new ManagementSession(Exchange, default), map.ShowDeviceTrack);
        var view = new OutdoorView { DataContext = vm };
        var window = new Window { Content = view, Width = 900, Height = 760 };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            await vm.RefreshCommand.ExecuteAsync(null);
            Assert.True(vm.CanDownload, vm.Status);
            await vm.DownloadCommand.ExecuteAsync(null);
            Assert.True(vm.CanMap, vm.Status);
            Assert.Equal(88, _operations.Last());
            vm.ShowTrackCommand.Execute(null);
            Assert.True(map.FocusSelectedOfflineRoute());
            using var output = new MemoryStream();
            await vm.WriteOriginalAsync(output, default);
            Assert.Equal(Source, output.ToArray());
            Assert.Contains(view.GetVisualDescendants().OfType<Button>(), b => b.Command == vm.ShowTrackCommand);
        }
        finally { window.Close(); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BinaryLayoutsUseLittleEndianAndRejectTruncation(bool arduino)
    {
        int stride = arduino ? 16 : 20;
        var prefix = Encoding.ASCII.GetBytes(arduino ? "TRK1" : "TMTRK1");
        byte[] data = [.. prefix, .. new byte[2 * stride]];
        int start = prefix.Length + (arduino ? 0 : 4);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(start), 310000000);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(start + 4), -1210000000);
        Assert.Equal(new TrackPoint(-121, 31), Assert.Single(TrackGeometry.Read(data, 3))[0]);
        Assert.Throws<InvalidDataException>(() => TrackGeometry.Read(data[..^1], 3));
    }

    [Theory]
    [InlineData(0, "<kml><LineString><coordinates>121,31 122,32</coordinates></LineString></kml>")]
    [InlineData(0, "<kml><Track><coord>121 31 0</coord><coord>122 32 1</coord></Track></kml>")]
    [InlineData(1, "<gpx><trk><trkseg><trkpt lat='31' lon='121'/><trkpt lat='32' lon='122'/></trkseg></trk></gpx>")]
    [InlineData(2, "time,lat,lon,alt_m,speed_mps,satellites\n,31,121,0,0,4\n,32,122,1,1,4\n")]
    public void RecordingFormatsRespectCoordinateOrder(int format, string text)
    {
        Assert.Equal(new[] { new TrackPoint(121, 31), new TrackPoint(122, 32) },
            Assert.Single(TrackGeometry.Read(Encoding.UTF8.GetBytes(text), format)));
    }
}

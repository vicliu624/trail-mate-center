using System.Security.Cryptography;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Org.BouncyCastle.Math.EC.Rfc8032;
using TrailMateCenter.Protocol;
using TrailMateCenter.Services;
using TrailMateCenter.ViewModels;
using TrailMateCenter.Views;

namespace TrailMateCenter.Tests;

[Collection("Navigation UI")]
public sealed class CacheDraftTests
{
    private readonly byte[] _seed = RandomNumberGenerator.GetBytes(32);
    private readonly byte[] _key = RandomNumberGenerator.GetBytes(64);
    private readonly byte[] _id = RandomNumberGenerator.GetBytes(16);
    private readonly List<byte> _uploaded = [];
    private readonly string _description = new('山', 400);
    private const ulong Version = 5000000000;
    private bool _foreign;
    private bool _stale;
    private byte[]? _newDraft;

    public CacheDraftTests() => Ed25519.GeneratePublicKey(_seed, 0, _key, 32);

    private Task<byte[]> Exchange(byte[] raw, CancellationToken token)
    {
        int op = raw[38];
        raw[38] = 0;
        var body = Assert.IsType<object?[]>(ManagementWire.DecodeReply(raw));
        var owner = raw[4..20];
        var hash = SHA256.HashData(_key)[..16];
        var address = SHA256.HashData((byte[])[.. SHA256.HashData("lxmf.delivery"u8)[..10], .. hash])[..16];
        byte[]? author = _foreign ? new byte[64] : null;
        object?[] result;
        switch (op)
        {
            case 0: result = [1, 512, 320, 1, new object[] { 1, 2, 32, 33, 35, 64, 65, 66 }, 7]; break;
            case 1: result = [_key, hash, address, 3]; break;
            case 2:
                byte[] signature = new byte[64];
                byte[] proof = [.. "trailmate.hostlink.author/v1\0"u8,
                    .. ManagementWire.Encode(1, owner, body[0], _key, 3)];
                Ed25519.Sign(_seed, 0, proof, 0, proof.Length, signature, 0);
                result = [_key, hash, address, 3, signature];
                break;
            case 64:
                Assert.Equal(3, body[2]);
                if ((int)body[0]! == 0)
                    result = [Version, 0, 1, new object?[] { _id, Version, author, "峰", 0, -340000000, -700000000,
                        null, new object[] { 1, 1, 0 } }];
                else
                {
                    Assert.Equal(Version, body[1]);
                    result = [_stale ? Version + 1 : Version, 1, 1, null];
                }
                break;
            case 65:
                var start = (int)body[1]!;
                Assert.Equal(Version, start == 0 ? Version : (ulong)body[3]!);
                var draft = ManagementWire.EncodeDraft(author, null, new object[] { 0, -340000000, -700000000,
                    "峰", _description, "hint", 3, 4, 2 }, Version);
                result = [_id, Version, draft.Length, start, draft[start..Math.Min(draft.Length, start + 320)]];
                break;
            case 32:
                Assert.Equal(2, body[1]);
                result = [body[0], 320, 0, 0];
                break;
            case 33:
                Assert.Equal(_uploaded.Count, body[1]);
                _uploaded.AddRange((byte[])body[2]!);
                result = [body[0], 320, _uploaded.Count, 0];
                break;
            case 35: result = [body[0], 320, _uploaded.Count, 1]; break;
            case 66:
                if (_newDraft != null)
                {
                    Assert.Equal(_newDraft, (byte[])body[1]!);
                    Assert.Equal(0, body[2]);
                    Assert.Equal(3, body[3]);
                    result = [body[0], _newDraft, 1];
                    break;
                }
                Assert.Equal(_id, (byte[])body[1]!);
                Assert.Equal(Version, body[2]);
                Assert.Equal(3, body[3]);
                result = [body[0], _id, Version + 1];
                break;
            default: throw new InvalidOperationException();
        }
        return Task.FromResult(ManagementWire.Encode(1, owner, raw[22..38], 0, result));
    }

    [AvaloniaFact]
    public async Task NewDraftIsExplicitAndRoundTripsAllFields()
    {
        CacheEntry? marker = null;
        var vm = new GeocacheViewModel(new ManagementSession(Exchange, default), e => marker = e);
        var window = new Window { Content = new GeocacheView { DataContext = vm }, Width = 900, Height = 780 };
        try
        {
            window.Show();
            await vm.NewDraftCommand.ExecuteAsync(null);
            Dispatcher.UIThread.RunJobs();
            Assert.True(vm.Editable, vm.Status);
            Assert.True(vm.Dirty);
            _newDraft = Convert.FromHexString(vm.Selected!.Id);
            Assert.Equal(16, _newDraft.Length);
            vm.Name = "Ridge";
            vm.Latitude = "-34.1234567";
            vm.Confirmed = true;
            await vm.SaveCommand.ExecuteAsync(null);
            Assert.Empty(_uploaded);
            Assert.False(vm.Pending);
            vm.Longitude = "180";
            vm.Confirmed = true;
            await vm.SaveCommand.ExecuteAsync(null);
            Assert.Empty(_uploaded);
            vm.Longitude = "179.9999999";
            vm.Difficulty = 5;
            vm.Terrain = 8;
            vm.State = 1;
            vm.Size = 3;
            vm.Confirmed = true;
            vm.Description = "Walk";
            Assert.False(vm.Confirmed);
            vm.MapCommand.Execute(null);
            Assert.Equal(-341234567, marker!.LatitudeE7);
            Assert.Equal(1799999999, marker.LongitudeE7);
            vm.Confirmed = true;
            await vm.SaveCommand.ExecuteAsync(null);
            Assert.False(vm.Pending, vm.Status);
            Assert.False(vm.Dirty);
            var saved = Assert.IsType<object?[]>(ManagementWire.DecodeDraft(_uploaded.ToArray()));
            Assert.Equal(1, saved[3]);
            Assert.Equal(new object[] { 1, -341234567, 1799999999, "Ridge", "Walk", "", 7, 10, 3 },
                (object[])saved[2]!);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task DiscardDoesNotWriteAndDirtyDraftSurvivesRefresh()
    {
        var vm = new GeocacheViewModel(new ManagementSession(Exchange, default), _ => { });
        await vm.NewDraftCommand.ExecuteAsync(null);
        vm.Name = "Pending";
        await vm.RefreshCommand.ExecuteAsync(null);
        Assert.Equal("Pending", vm.Name);
        vm.DiscardCommand.Execute(null);
        Assert.False(vm.Loaded);
        Assert.Empty(vm.Entries);
        Assert.Empty(_uploaded);
    }

    [AvaloniaFact]
    public async Task MapAndEditDraftPreservesMetadata()
    {
        CacheEntry? marker = null;
        var vm = new GeocacheViewModel(new ManagementSession(Exchange, default), entry => marker = entry);
        var window = new Window { Content = new GeocacheView { DataContext = vm }, Width = 880, Height = 720 };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            await vm.RefreshCommand.ExecuteAsync(null);
            Assert.True(vm.Located, vm.Status);
            vm.MapCommand.Execute(null);
            Assert.Equal(-340000000, marker!.LatitudeE7);
            await vm.ReadCommand.ExecuteAsync(null);
            Assert.True(vm.Editable, vm.Status);
            Assert.Equal(_description, vm.Description);
            vm.Name = "new";
            vm.Confirmed = true;
            await vm.SaveCommand.ExecuteAsync(null);
            Assert.False(vm.Pending, vm.Status);
            var result = Assert.IsType<object?[]>(ManagementWire.DecodeDraft(_uploaded.ToArray()));
            Assert.Null(result[0]);
            Assert.Null(result[1]);
            Assert.Equal(Version + 1, result[3]);
            Assert.Equal(new object[] { 0, -340000000, -700000000, "new", _description, "hint", 3, 4, 2 },
                (object[])result[2]!);
        }
        finally { window.Close(); }
    }

    [Fact]
    public async Task ForeignAuthorIsReadOnlyAndChangedCatalogFails()
    {
        var cache = new DeviceCaches(new ManagementSession(Exchange, default));
        _foreign = true;
        var item = Assert.Single(await cache.ListAsync(default));
        var draft = await cache.ReadAsync(item, default);
        Assert.False(cache.Editable(item));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            cache.SaveAsync(draft, "new", "", "", RandomNumberGenerator.GetBytes(16), default));
        Assert.Empty(_uploaded);
        _stale = true;
        await Assert.ThrowsAsync<InvalidDataException>(() => cache.ListAsync(default));
    }

    [Fact]
    public void SignedWireValuesAndFrameLimit()
    {
        Assert.Equal(new byte[] { 0x95, 0xff, 0xe0, 0xd0, 0xdf, 0xd1, 0xff, 0x7f, 0xd2, 0xff, 0xff, 0x7f, 0xff },
            ManagementWire.Encode(-1, -32, -33, -129, -32769));
        Assert.Throws<InvalidDataException>(() => ManagementWire.Encode(_description));
        Assert.Throws<InvalidDataException>(() => ManagementWire.DecodeDocument(ManagementWire.EncodeDraft(_description)));
    }
}

using System.Security.Cryptography;
using Avalonia.Headless.XUnit;
using TrailMateCenter.Protocol;
using TrailMateCenter.Services;
using TrailMateCenter.ViewModels;
using Field = TrailMateCenter.Services.DeviceConfiguration.Setting;

namespace TrailMateCenter.Tests;

[Collection("Navigation UI")]
public sealed class SettingsCollectionTests
{
    private const string Password = "Center config test";

    [Fact]
    public void InterfaceSlotsMoveWithExtensionsAndRespectTypeCapacity()
    {
        var fields = new List<Field> { new("rt.net.interface_count", "u8", "0") };
        for (int i = 0; i < 6; i++)
        {
            var prefix = $"rt.net.interface.{i}.";
            foreach (var item in new[] { ("id","str",""), ("type","u8","0"), ("enabled","bool","0"),
                ("target_host","str",""), ("target_port","u16","4242"), ("group_id","str","reticulum"),
                ("discovery_port","u16","29716"), ("data_port","u16","42671"), ("future","extra", i.ToString()) })
                fields.Add(new(prefix + item.Item1, item.Item2, item.Item3));
        }
        var rows = new SettingsCollection(fields, false);
        rows.Change("add", -1, 0);
        rows.Change("access", 0, 0);
        rows.Change("add", -1, 1);
        Assert.Throws<InvalidOperationException>(() => rows.Change("add", -1, 1));
        rows.Change("up", 1, 0);
        rows.Validate();
        var updated = rows.Apply(fields);
        Assert.Equal("1", updated.Single(f => f.Key == "rt.net.interface.0.future").Value);
        Assert.Contains(updated, f => f.Key == "rt.net.interface.1.ifac_size");
        rows.Change("remove", 0, 0);
        Assert.Equal(1, rows.Count);
        var reduced = rows.Apply(updated);
        Assert.Equal(6, reduced.Count(f => f.Key.EndsWith(".id")));
        Assert.Contains(reduced, f => f.Key == "rt.net.interface.0.ifac_size");
    }

    [Fact]
    public void DuplicateNetworkNamesAreRejected()
    {
        Field[] fields = [new("wifi.profile_count", "u8", "0")];
        var rows = new SettingsCollection(fields, true);
        rows.Change("add", -1, 0);
        rows.Change("add", -1, 0);
        var result = rows.Apply(fields);
        foreach (var name in result.Where(f => f.Key.EndsWith(".ssid"))) name.Value = "Hill";
        Assert.Throws<InvalidDataException>(() => new SettingsCollection(result, true).Validate());
    }

    [AvaloniaFact]
    public async Task EncryptedRestoreIsStagedAndStillUsesOriginalDeviceHash()
    {
        var original = "TMSET7\nschema.version=u16:7\ndocument.kind=enum:working\ndevice.node_name=str:old\nwifi.profile_count=u8:0\nEND\n"u8.ToArray();
        byte[]? id = null;
        var sent = new List<byte>();
        var calls = new List<int>();
        var session = new ManagementSession((raw, token) =>
        {
            int op = raw[38];
            raw[38] = 0;
            calls.Add(op);
            var request = Assert.IsType<object?[]>(ManagementWire.DecodeReply(raw));
            object?[] result;
            int status = 0;
            switch (op)
            {
                case 0: result = [1, 512, 320, 1, new object[] { 17, 20, 21, 32, 33, 36 }, 7]; break;
                case 17: result = [0, original.Length, SHA256.HashData(original), original]; break;
                case 32: id = (byte[])request[0]!; result = [id, 320, 0, 0]; break;
                case 33: sent.AddRange((byte[])request[2]!); result = [id, 320, sent.Count, 0]; break;
                case 20: result = [id, 320, sent.Count, 1]; break;
                case 21: Assert.Equal(SHA256.HashData(original), (byte[])request[1]!); status = 4; result = []; break;
                case 36: result = []; break;
                default: throw new InvalidOperationException();
            }
            return Task.FromResult(ManagementWire.Encode(1, raw[4..20], raw[22..38], status, result));
        }, default);
        var vm = new NativeSettingsViewModel(session);
        await vm.ReadCommand.ExecuteAsync(null);
        var folder = Environment.GetEnvironmentVariable("TRAILMATE_TEST_SETTINGS_DIR");
        var file = folder == null ? ConfigurationArchive.Export([
            new("schema.version","u16","7"),new("document.kind","enum","working"),
            new("device.node_name","str","%E5%B1%B1%20B"),new("wifi.profile_count","u8","2"),
            new("wifi.profile.0.ssid","str","Hill"),new("wifi.profile.0.password","str","demo"),
            new("wifi.profile.1.ssid","str","River"),new("wifi.profile.1.password","str","sample")], null, Password)
            : File.ReadAllBytes(Path.Combine(folder, "site.tmbak"));
        await Assert.ThrowsAnyAsync<CryptographicException>(() => vm.ImportAsync(file, "wrong password"));
        Assert.Empty(vm.Items);
        await vm.ImportAsync(file, Password);
        Assert.Equal(2, vm.Items.Count);
        Assert.DoesNotContain(32, calls);
        var exported = await vm.BackupAsync(Password);
        if (folder != null) File.WriteAllBytes(Path.Combine(folder, "center.tmbak"), exported);
        vm.ChangeCollectionCommand.Execute("down");
        Assert.Contains("River", vm.Items[0].Label);
        vm.ReviewCommand.Execute(null);
        Assert.True(vm.Reviewing, vm.Status);
        Assert.Contains("wifi.profile_count", vm.Status);
        await vm.CommitCommand.ExecuteAsync(null);
        Assert.Equal(36, calls.Last());
        Assert.Contains("wifi.profile.0.ssid=str:River", System.Text.Encoding.UTF8.GetString(sent.ToArray()));
    }
}

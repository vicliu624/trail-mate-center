using System.Security.Cryptography;
using System.Text;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using TrailMateCenter.Protocol;
using TrailMateCenter.Services;
using TrailMateCenter.ViewModels;
using TrailMateCenter.Views;
using Field = TrailMateCenter.Services.DeviceConfiguration.Setting;

namespace TrailMateCenter.Tests;

[Collection("Navigation UI")]
public sealed class ModuleEditorTests
{
    private static Field[] Fields(byte[] bytes)
    {
        var result = new List<Field>
        {
            new("schema.version", "u16", "7"), new("document.kind", "enum", "working"),
            new("device.node_name", "str", "Example"), new("mt_module.format", "str", "pb-v1"),
            new("mt_module.size", "u16", bytes.Length.ToString()), new("mt_module.chunk_count", "u8", "3")
        };
        for (int i = 0; i < 3; i++)
            result.Add(new Field($"mt_module.chunk.{i}", "b64", Convert.ToBase64String(bytes.Skip(i * 240).Take(240).ToArray())));
        return result.ToArray();
    }

    private static ManagementSession Fixture(byte[] document)
    {
        return new ManagementSession((raw, token) =>
        {
            int op = raw[38];
            raw[38] = 0;
            var request = Assert.IsType<object?[]>(ManagementWire.DecodeReply(raw));
            int start = op == 17 ? (int)request[0]! : 0;
            object[] body = op switch
            {
                0 => [1, 512, 320, 1, new object[] { 17 }, 7],
                17 => [start, document.Length, SHA256.HashData(document), document[start..Math.Min(document.Length, start + 320)]],
                _ => throw new InvalidOperationException()
            };
            return Task.FromResult(ManagementWire.Encode(1, raw[4..20], raw[22..38], 0, body));
        }, default);
    }

    [AvaloniaFact]
    public async Task NativeStagesAndReviewsAThreeChunkWebDocument()
    {
        string? folder = Environment.GetEnvironmentVariable("TRAILMATE_MODULE_DIR");
        byte[] raw = [64, 1, 0xd0, 5, 0x81, 0, .. ModuleWire.Bytes(91, new byte[468])];
        raw = MeshtasticModules.Change(raw, "mqtt", "add");
        raw = MeshtasticModules.Change(raw, "paxcounter", "add");
        raw = MeshtasticModules.Change(raw, "remote_hardware", "add");
        raw = MeshtasticModules.Change(raw, "remote_hardware.available_pins", "add");
        var document = folder == null ? ConfigurationArchive.Document(Fields(raw), false) :
            File.ReadAllBytes(Path.Combine(folder, "site-module.tms"));
        var vm = new NativeSettingsViewModel(Fixture(document));
        var view = new NativeSettingsView { DataContext = vm };
        var window = new Window { Content = view, Width = 840, Height = 820 };
        try
        {
            window.Show();
            await vm.ReadCommand.ExecuteAsync(null);
            Dispatcher.UIThread.RunJobs();
            var editor = Assert.IsType<ModuleEditorViewModel>(vm.Modules);
            Assert.DoesNotContain(vm.Fields, x => x.Key.StartsWith("mt_module."));
            Assert.DoesNotContain(editor.Rows, x => x.Path.EndsWith(".ble_threshold"));
            void Edit(string path, string value, string action = "set")
            {
                editor.Selected = editor.Rows.Single(x => x.Path == path);
                editor.Input = value;
                editor.StageCommand.Execute(action);
                Assert.False(vm.Reviewing);
            }
            Edit("mqtt.address", "山顶.local");
            vm.ReviewCommand.Execute(null);
            Assert.True(vm.Reviewing, vm.Status);
            Assert.Contains("mqtt.address", vm.Status);
            Assert.DoesNotContain("山顶.local", vm.Status);
            Edit("paxcounter.wifi_threshold", "-78");
            Edit("remote_hardware.available_pins[0].gpio_pin", "15");
            Edit("remote_hardware.available_pins", "", "add");
            Edit("remote_hardware.available_pins[1].name", "Relay");
            vm.ReviewCommand.Execute(null);
            Assert.True(vm.Reviewing, vm.Status);
            Assert.Contains("available_pins[1].name", vm.Status);
            var encrypted = await vm.BackupAsync("test module pass");
            var fields = ConfigurationArchive.Import(encrypted, "test module pass").Fields;
            var modified = MeshtasticModules.Read(fields);
            Assert.InRange(modified.Length, 481, 673);
            Assert.Equal("山顶.local", MeshtasticModules.Describe(modified).Single(x => x.Path == "mqtt.address").Value);
            if (folder != null) File.WriteAllBytes(Path.Combine(folder, "center-module.tms"), ConfigurationArchive.Document(fields, false));
        }
        finally { window.Close(); }
    }

    [Fact]
    public void PatchPreservesUnknownBytesAndCombinesDuplicateMessages()
    {
        byte[] raw = [10, 2, 8, 1, 10, 4, 0xd0, 5, 0x81, 0, 0x93, 3, 8, 1, 0x94, 3];
        var result = MeshtasticModules.Change(raw, "mqtt.enabled", "set", "0");
        Assert.Equal(new byte[] { 10, 6, 8, 0, 0xd0, 5, 0x81, 0, 0x93, 3, 8, 1, 0x94, 3 }, result);
        Assert.Throws<InvalidDataException>(() => MeshtasticModules.Change(raw, "mqtt.address", "set", new string('山', 22)));
        Assert.Throws<InvalidDataException>(() => MeshtasticModules.Describe([10, 5, 8]));
        Assert.Throws<InvalidDataException>(() => MeshtasticModules.Describe([8, 1]));
        Assert.Throws<InvalidDataException>(() => MeshtasticModules.Describe(Enumerable.Repeat((byte)255, 11).ToArray()));
        Assert.Throws<InvalidOperationException>(() => MeshtasticModules.Change(raw, "version", "set", "9"));
        Assert.Throws<InvalidOperationException>(() => MeshtasticModules.Change(raw, "paxcounter.ble_threshold", "set", "1"));
    }

    [Fact]
    public void PinCapacityAndPwmGuard()
    {
        byte[] raw = [64, 1, 82, 0, 26, 0];
        raw = MeshtasticModules.Change(raw, "external_notification.use_pwm", "set", "1");
        Assert.Throws<InvalidOperationException>(() => MeshtasticModules.Change(raw, "external_notification.output", "set", "42"));
        for (int i = 0; i < 4; i++) raw = MeshtasticModules.Change(raw, "remote_hardware.available_pins", "add");
        Assert.Throws<InvalidOperationException>(() => MeshtasticModules.Change(raw, "remote_hardware.available_pins", "add"));
        raw = MeshtasticModules.Change(raw, "remote_hardware.available_pins[2]", "remove");
        Assert.Equal(3, MeshtasticModules.Describe(raw).Single(x => x.Path == "remote_hardware.available_pins").Count);
        raw = MeshtasticModules.Change(raw, "serial", "add");
        Assert.Throws<InvalidDataException>(() => MeshtasticModules.Change(raw, "serial.baud", "set", "9999"));
    }

    [Fact]
    public void RestoreKeepsLocalVersionAndBluetoothAndIsAtomicOnBadInput()
    {
        var target = Fields([64, 2, 114, 2, 32, 7]);
        var other = Fields([64, 1, 114, 4, 24, 3, 32, 5]);
        MeshtasticModules.Restore(target, other);
        Assert.Equal(new byte[] { 64, 2, 114, 4, 24, 3, 32, 7 }, MeshtasticModules.Read(target));
        var before = MeshtasticModules.Read(target);
        Assert.Throws<InvalidDataException>(() => MeshtasticModules.Stage(target, new byte[674]));
        Assert.Equal(before, MeshtasticModules.Read(target));
        other[^1].Value = "QQ==";
        Assert.Throws<InvalidDataException>(() => MeshtasticModules.Restore(target, other));
        Assert.Equal(before, MeshtasticModules.Read(target));
    }
}

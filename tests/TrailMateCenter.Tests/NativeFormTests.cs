using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using TrailMateCenter.Localization;
using TrailMateCenter.Protocol;
using TrailMateCenter.Services;
using TrailMateCenter.ViewModels;
using TrailMateCenter.Views;

namespace TrailMateCenter.Tests;

[Collection("Navigation UI")]
public sealed class NativeFormTests
{
    [AvaloniaTheory]
    [InlineData("zh-CN")]
    [InlineData("en-US")]
    public async Task FormUsesLocalizedDescriptorsAndPreservesInput(string language)
    {
        LocalizationService.Instance.ApplyCulture(new CultureInfo(language));
        var data = Encoding.UTF8.GetBytes("TMSET7\nschema.version=u16:7\ndocument.kind=enum:working\n" +
            "device.node_name=str:%E5%B1%B1%20A\nmt.use_preset=bool:1\nmt.spread_factor=u8:9\n" +
            "protocol.active=u8:1\nmc.channel.0.enabled=bool:1\nui.display.brightness=i32:80\n" +
            "wifi.profile.0.password=str:secret\nEND\n");
        var session = new ManagementSession((raw, token) =>
        {
            object[] result = raw[38] == 0 ? [1, 512, 320, 1, new object[] { 17 }, 7] : [0, data.Length, SHA256.HashData(data), data];
            return Task.FromResult(ManagementWire.Encode(1, raw[4..20], raw[22..38], 0, result));
        }, default);
        var vm = new NativeSettingsViewModel(session);
        var window = new Window { Content = new NativeSettingsView { DataContext = vm }, Width = 850, Height = 650 };
        try
        {
            window.Show();
            await vm.ReadCommand.ExecuteAsync(null);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(9, vm.Fields.Count);
            vm.Group = 1;
            var name = Assert.Single(vm.Rows);
            Assert.NotEqual(name.Field.Key, name.Label);
            Assert.Equal("山 A", vm.Value);
            vm.Value = "海 B";
            Assert.Equal("%E6%B5%B7%20B", name.Field.Value);
            vm.Group = 2;
            vm.Row = vm.Rows.Single(x => x.Field.Key == "mt.spread_factor");
            Assert.False(vm.Editable);
            vm.Row = vm.Rows.Single(x => x.Field.Key == "mt.use_preset");
            Assert.True(vm.UseToggle);
            vm.Toggle = false;
            vm.Row = vm.Rows.Single(x => x.Field.Key == "mt.spread_factor");
            Assert.True(vm.Editable);
            vm.Row = vm.Rows.Single(x => x.Field.Key == "protocol.active");
            Assert.True(vm.UseChoices);
            vm.Choice = vm.Row.Options.Single(x => x.Value == "2");
            Assert.Equal("2", vm.Row.Field.Value);
            vm.Row = vm.Rows.Single(x => x.Field.Key == "mc.channel.0.enabled");
            Assert.False(vm.Editable);
            vm.Group = 8;
            Assert.NotEqual('\0', vm.Mask);
            vm.Group = 7;
            vm.Value = "300";
            vm.ReviewCommand.Execute(null);
            Assert.False(vm.Reviewing);
            vm.Value = "200";
            vm.ReviewCommand.Execute(null);
            Assert.True(vm.Reviewing, vm.Status);
            vm.Group = 0;
            vm.Filter = name.Label;
            Assert.Equal("海 B", vm.Value);
        }
        finally { window.Close(); }
    }
}

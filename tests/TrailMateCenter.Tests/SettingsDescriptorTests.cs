using Avalonia.Headless.XUnit;
using TrailMateCenter.ViewModels;
using Field = TrailMateCenter.Services.DeviceConfiguration.Setting;

namespace TrailMateCenter.Tests;

[Collection("Navigation UI")]
public sealed class SettingsDescriptorTests
{
    [AvaloniaFact]
    public void RepeatedReviewSynchronizesOnlyActiveChannel()
    {
        var mirror = new Field("mc.base.secondary_psk", "b64", Convert.ToBase64String(new byte[32]));
        var channel = new Field("mc.channel.1.key", "b64", Convert.ToBase64String(new byte[16]));
        Field[] fields = [mirror, channel, new("mc.active_slot", "u8", "1")];
        channel.Value = Convert.ToBase64String(Enumerable.Repeat((byte)7, 16).ToArray());
        SettingsPresentation.Validate(fields);
        var first = mirror.Value;
        SettingsPresentation.Validate(fields);
        Assert.Equal(first, mirror.Value);
        Assert.Equal(Enumerable.Repeat((byte)7, 16).Concat(new byte[16]), Convert.FromBase64String(first));
        channel.Value = channel.Original;
        SettingsPresentation.Validate(fields);
        Assert.Equal(mirror.Original, mirror.Value);
    }

    [AvaloniaFact]
    public void RejectOverlongUnicodeAndInvalidFallbackNumbers()
    {
        var name = new Field("device.short_name", "str", "");
        name.Value = SettingsPresentation.Encode(name, "一二三四五六");
        Assert.Throws<InvalidDataException>(() => SettingsPresentation.Validate([name]));
        var number = new Field("future.value", "u8", "0") { Value = "256" };
        Assert.Throws<InvalidDataException>(() => SettingsPresentation.Validate([number]));
    }
}

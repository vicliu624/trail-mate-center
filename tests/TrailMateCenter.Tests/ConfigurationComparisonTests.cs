using TrailMateCenter.Services;
using Field = TrailMateCenter.Services.DeviceConfiguration.Setting;

namespace TrailMateCenter.Tests;

public sealed class ConfigurationComparisonTests
{
    [Fact]
    public void ReadbackReportsChangedKeysOnlyAndPreservesUnknownTypes()
    {
        Field[] expected = [new("private", "str", "abc"), new("ratio", "f32", "1.0"),
            new("name", "str", "%41"), new("future", "extra", "01"), new("removed", "u8", "1")];
        Field[] actual = [new("ratio", "f32", "1"), new("name", "str", "A"),
            new("private", "str", "def"), new("future", "extra", "1"), new("added", "bool", "0")];
        Assert.Equal(new[] { "added", "future", "private", "removed" },
            ConfigurationComparison.Differences(expected, actual));
    }
}

using System.Globalization;
using System.Text.RegularExpressions;

namespace TrailMateCenter.Services;

public static class ConfigurationComparison
{
    private static object Comparable(DeviceConfiguration.Setting field)
    {
        var raw = field.Value;
        return field.Type switch
        {
            "bool" when raw is "0" or "1" => raw == "1",
            "str" when Regex.IsMatch(raw, @"^(?:[A-Za-z0-9_./:-]|%[A-Fa-f0-9]{2})*\z") =>
                Uri.UnescapeDataString(raw),
            "b64" => Convert.ToHexString(Convert.FromBase64String(raw)),
            "f32" => float.Parse(raw, NumberStyles.Float, CultureInfo.InvariantCulture),
            "u8" or "u16" or "u32" or "i8" or "i32" =>
                long.Parse(raw, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture),
            _ => raw
        };
    }

    // Compare typed values so reordered records and equivalent encodings do not
    // produce false differences. Only field names are eligible for status text.
    public static IReadOnlyList<string> Differences(IEnumerable<DeviceConfiguration.Setting> expected,
        IEnumerable<DeviceConfiguration.Setting> actual)
    {
        var before = expected.ToDictionary(x => x.Key, StringComparer.Ordinal);
        var after = actual.ToDictionary(x => x.Key, StringComparer.Ordinal);
        return before.Keys.Union(after.Keys).Where(key =>
            !before.TryGetValue(key, out var first) || !after.TryGetValue(key, out var second) ||
            first.Type != second.Type || !Equals(Comparable(first), Comparable(second)))
            .Order(StringComparer.Ordinal).ToArray();
    }
}

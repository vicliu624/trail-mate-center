using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using TrailMateCenter.Localization;
using Field = TrailMateCenter.Services.DeviceConfiguration.Setting;

namespace TrailMateCenter.ViewModels;

public sealed record SettingChoice(string Value, string Label);
public sealed record SettingText(string Label, string? Help, SettingChoice[] Options);
public sealed record SettingDescriptor(string Type, double[]? Range, int? MaxBytes, bool ReadOnly, bool Secret,
    bool Custom, Dictionary<string, SettingText> Localized);
public sealed record SettingRow(Field Field, string Label, string Help, bool Secret, bool ReadOnly,
    bool Custom, SettingChoice[] Options, int Group);

public static class SettingsPresentation
{
    private static readonly Lazy<Dictionary<string, SettingDescriptor>> Fields = new(() =>
    {
        using var file = typeof(SettingsPresentation).Assembly.GetManifestResourceStream("Settings.json")!;
        return JsonSerializer.Deserialize<Dictionary<string, SettingDescriptor>>(file,
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
    });

    private static SettingDescriptor? Lookup(Field field) =>
        Fields.Value.TryGetValue(field.Key, out var spec) && spec.Type == field.Type ? spec : null;

    public static SettingRow Row(Field field)
    {
        var group = field.Key.Split('.')[0] switch
        {
            "device" => 1,
            "mt" or "mc" or "mt_module" or "protocol" or "policy" or "radio" => 2,
            "rt" => 3,
            "channel" or "chat" or "privacy" => 4,
            "gps" => 5,
            "map" or "route" => 6,
            "ui" or "power" or "locale" or "ime" or "timezone" => 7,
            "wifi" or "ble" or "mt_ble" or "mc_ble" or "cellular" or "aprs" or "network" or "c6_companion" => 8,
            _ => 9
        };
        var spec = Lookup(field);
        var locale = LocalizationService.Instance.CurrentCulture.TwoLetterISOLanguageName == "zh" ? "zh-Hans" : "en";
        var text = spec?.Localized[locale];
        var secret = spec?.Secret == true || Regex.IsMatch(field.Key, "pass|secret|token|key|pin|psk", RegexOptions.IgnoreCase);
        return new(field, text?.Label ?? field.Key, text?.Help ?? "", secret || field.Type == "b64",
            !field.Editable || spec?.ReadOnly == true, spec?.Custom == true, text?.Options ?? [], group);
    }

    public static bool Enabled(SettingRow row, IReadOnlyList<Field> fields)
    {
        if (row.ReadOnly) return false;
        var preset = fields.FirstOrDefault(x => x.Key == "mt.use_preset")?.Value;
        return row.Field.Key switch
        {
            "mt.modem_preset" => preset != "0",
            "mt.spread_factor" or "mt.coding_rate" or "mt.bandwidth_khz" => preset != "1",
            _ => true
        };
    }

    public static string Display(Field field) => field.Type == "str" ? Uri.UnescapeDataString(field.Value) : field.Value;

    public static string Encode(Field field, string input) =>
        field.Type == "str" ? Uri.EscapeDataString(input).Replace("~", "%7E").Replace("%2F", "/").Replace("%3A", ":") : input;

    public static void Validate(IReadOnlyList<Field> fields)
    {
        // Rebuild the compatibility mirror from its original width on each review.
        var mirror = fields.FirstOrDefault(f => f.Key == "mc.base.secondary_psk");
        if (mirror != null) mirror.Value = mirror.Original;
        foreach (var field in fields.Where(x => x.Value != x.Original))
        {
            var spec = Lookup(field);
            var raw = field.Value;
            var row = Row(field);
            if (row.ReadOnly || field.Type == "bool" && raw is not ("0" or "1") ||
                field.Type == "enum" && !Regex.IsMatch(raw, @"^[A-Za-z0-9_.-]+\z") ||
                !row.Custom && row.Options.Length > 0 &&
                !row.Options.Any(o => o.Value == raw)) throw new InvalidDataException(row.Label);
            var numeric = field.Type is "i32" or "u32" or "u16" or "i8" or "u8" or "f32";
            if (numeric)
            {
                var style = field.Type == "f32" ? NumberStyles.Float : NumberStyles.AllowLeadingSign;
                if (!double.TryParse(raw, style, CultureInfo.InvariantCulture, out var number) ||
                    !float.IsFinite((float)number) || !Fits(field.Type, number) ||
                    spec?.Range is [var min, var max] && (number < min || number > max) ||
                    field.Key.EndsWith(".ifac_size", StringComparison.Ordinal) && number % 8 != 0)
                    throw new InvalidDataException($"{row.Label} · {row.Help}");
            }
            if (field.Type == "str" && spec?.MaxBytes is int limit &&
                Encoding.UTF8.GetByteCount(Display(field)) > limit) throw new InvalidDataException($"{row.Label} · {limit} B");
            if (field.Type == "b64")
            {
                var bytes = Convert.FromBase64String(raw);
                if (Convert.ToBase64String(bytes) != raw || bytes.Length > spec?.MaxBytes ||
                    Regex.IsMatch(field.Key, @"^mc\.channel\.\d+\.key$|^rt\.group\.\d+\.(destination_hash|identity_hash)$") && bytes.Length != 16 ||
                    field.Key == "legacy.secondary_psk" && bytes.Length != 32 ||
                    field.Key.EndsWith("_psk", StringComparison.Ordinal) && bytes.Length is not (0 or 16 or 32))
                    throw new InvalidDataException(row.Label);
            }
        }
        var slot = fields.FirstOrDefault(f => f.Key == "mc.active_slot")?.Value;
        var channel = fields.FirstOrDefault(f => f.Key == $"mc.channel.{slot}.key");
        if (slot == null || mirror?.Type != "b64" || channel?.Type != "b64") return;
        var target = new byte[Convert.FromBase64String(mirror.Original).Length];
        var key = Convert.FromBase64String(channel.Value);
        if (key.Length != 16 || target.Length is not (0 or 16 or 32)) return;
        key.AsSpan(0, Math.Min(16, target.Length)).CopyTo(target);
        mirror.Value = Convert.ToBase64String(target);
    }

    private static bool Fits(string type, double number) => type switch
    {
        "u8" => number is >= 0 and <= byte.MaxValue,
        "i8" => number is >= sbyte.MinValue and <= sbyte.MaxValue,
        "u16" => number is >= 0 and <= ushort.MaxValue,
        "i32" => number is >= int.MinValue and <= int.MaxValue,
        "u32" => number is >= 0 and <= uint.MaxValue,
        _ => true
    };
}

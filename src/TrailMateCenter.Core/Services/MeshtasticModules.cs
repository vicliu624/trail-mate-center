using System.Globalization;
using System.Text;
using System.Text.Json;
using TrailMateCenter.Protocol;
using Field = TrailMateCenter.Services.DeviceConfiguration.Setting;

namespace TrailMateCenter.Services;

public sealed record ModuleChoice(long Value, string Label);
public sealed record ModuleDescriptor(string Name, int Number, string Type, string Cardinality,
    long? Min, long? Max, int? MaxBytes, int? MaxCount, bool ReadOnly, bool Visible,
    Dictionary<string, string> Labels, string? Unit, bool Precision, Dictionary<string, ModuleChoice[]> Choices,
    ModuleDescriptor[] Children);

public sealed record ModuleEntry(string Path, string Label, string Value, bool Present, bool Enabled,
    ModuleDescriptor Descriptor, int? Index, int Count)
{
    public bool IsMessage => Descriptor.Type == "MESSAGE";
    public bool Repeated => Descriptor.Cardinality == "REPEATED";
    public bool CanAdd => IsMessage && Enabled && (Repeated ? Index == null && Count < Descriptor.MaxCount : !Present);
    public bool CanRemove => IsMessage && Enabled && Present && (!Repeated || Index != null);
}

public static class MeshtasticModules
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly Lazy<ModuleDescriptor[]> Schema = new(() =>
    {
        using var stream = typeof(MeshtasticModules).Assembly.GetManifestResourceStream("ModuleSchema.json")!;
        return JsonSerializer.Deserialize<ModuleDescriptor[]>(stream, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
    });

    public static bool Supported(IEnumerable<Field> fields) =>
        fields.Any(f => f.Key == "mt_module.format" && f.Type == "str" && f.Value == "pb-v1");

    public static byte[] Read(IReadOnlyList<Field> fields)
    {
        Field Get(string suffix, string type) =>
            fields.SingleOrDefault(f => f.Key == "mt_module." + suffix && f.Type == type)
            ?? throw new InvalidDataException("mt_module." + suffix);
        if (!Supported(fields) || Get("chunk_count", "u8").Value != "3" ||
            !int.TryParse(Get("size", "u16").Value, NumberStyles.None, CultureInfo.InvariantCulture, out int size) ||
            size is < 1 or > 673) throw new InvalidDataException("mt_module.size");
        var bytes = new byte[size];
        for (int i = 0; i < 3; i++)
        {
            string raw = Get("chunk." + i, "b64").Value;
            var chunk = Convert.FromBase64String(raw);
            if (chunk.Length != Math.Clamp(size - i * 240, 0, 240) || Convert.ToBase64String(chunk) != raw)
                throw new InvalidDataException("mt_module.chunk." + i);
            if (chunk.Length > 0) chunk.CopyTo(bytes, i * 240);
        }
        return bytes;
    }

    private static string Decode(ModuleDescriptor field, ModuleWire frame)
    {
        if (frame.Wire != (field.Type == "STRING" ? 2 : 0)) throw new InvalidDataException(field.Name);
        var n = frame.Scalar;
        if (field.Type == "STRING")
        {
            if (frame.Content.Length > field.MaxBytes || frame.Content.Contains((byte)0))
                throw new InvalidDataException(field.Name);
            return Utf8.GetString(frame.Content);
        }
        if (field.Type == "BOOL") return n == 0 ? "0" : "1";
        if (field.Type == "INT32")
        {
            if (n > uint.MaxValue && n < 0xffffffff80000000UL) throw new InvalidDataException(field.Name);
            return unchecked((int)n).ToString(CultureInfo.InvariantCulture);
        }
        if (n > (ulong)(field.Max ?? uint.MaxValue)) throw new InvalidDataException(field.Name);
        return n.ToString(CultureInfo.InvariantCulture);
    }

    private static byte[] Encode(ModuleDescriptor field, string value)
    {
        if (field.Type == "STRING")
        {
            if (value.Contains('\0') || Utf8.GetByteCount(value) > field.MaxBytes)
                throw new InvalidDataException($"{field.Name} · {field.MaxBytes} B");
            return ModuleWire.Bytes(field.Number, Utf8.GetBytes(value));
        }
        if (!long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long n) ||
            n < (field.Min ?? 0) || n > (field.Max ?? uint.MaxValue) || field.Type == "BOOL" && n > 1 ||
            field.Type == "UENUM" && !field.Choices["en"].Any(c => c.Value == n))
            throw new InvalidDataException(field.Name);
        return ModuleWire.Numeric(field.Number, unchecked((ulong)n));
    }

    private sealed record Step(ModuleDescriptor Field, int? Row);

    public static IReadOnlyList<ModuleEntry> Describe(byte[] source, string locale = "en") =>
        Inspect(source, locale, null, out _);

    private static List<ModuleEntry> Inspect(byte[] source, string locale, string? target, out Step[]? path)
    {
        if (source.Length is 0 or > 673) throw new InvalidDataException("Module size");
        var result = new List<ModuleEntry>();
        Step[]? selected = null;
        void Walk(byte[] data, ModuleDescriptor[] schema, string prefix, string label, Step[] parents)
        {
            var wire = ModuleWire.Read(data);
            bool pwm = prefix == "external_notification." &&
                wire.LastOrDefault(x => x.Number == schema.Single(f => f.Name == "use_pwm").Number)?.Scalar > 0;
            foreach (var field in schema)
            {
                var frames = wire.Where(x => x.Number == field.Number).ToArray();
                var key = prefix + field.Name;
                string caption = label + field.Labels[locale];
                bool enabled = !field.ReadOnly && !(pwm && field.Name is "output_ms" or "output" or "active");
                bool message = field.Type == "MESSAGE";
                bool repeated = field.Cardinality == "REPEATED";
                if (message && (frames.Any(f => f.Wire != 2) || repeated && frames.Length > field.MaxCount))
                    throw new InvalidDataException(key);
                var value = field.Type == "STRING" || message ? "" : "0";
                if (!message) foreach (var frame in frames) value = Decode(field, frame);
                if (!field.Visible) continue;
                Step[] chain = [.. parents, new(field, null)];
                if (key == target) selected = chain;
                result.Add(new(key, caption, value, frames.Length != 0, enabled, field, null, frames.Length));
                if (!message || frames.Length == 0) continue;
                if (!repeated)
                {
                    Walk(frames.SelectMany(x => x.Content).ToArray(), field.Children, key + ".", caption + " / ", chain);
                    continue;
                }
                for (int i = 0; i < frames.Length; i++)
                {
                    string rowKey = $"{key}[{i}]";
                    string rowCaption = $"{caption} · {i + 1}";
                    Step[] row = [.. parents, new(field, i)];
                    if (rowKey == target) selected = row;
                    result.Add(new(rowKey, rowCaption, "", true, enabled, field, i, frames.Length));
                    Walk(frames[i].Content, field.Children, rowKey + ".", rowCaption + " / ", row);
                }
            }
        }
        Walk(source, Schema.Value, "", "", []);
        path = selected;
        return result;
    }

    public static byte[] Change(byte[] source, string key, string action, string value = "")
    {
        var entry = Inspect(source, "en", key, out var path).SingleOrDefault(x => x.Path == key);
        if (entry == null || path == null || !entry.Enabled) throw new InvalidOperationException(key);
        byte[]? replacement = action switch
        {
            "set" when !entry.IsMessage => Encode(entry.Descriptor, value),
            "add" when entry.CanAdd => ModuleWire.Bytes(entry.Descriptor.Number, []),
            "remove" when entry.CanRemove => null,
            _ => throw new InvalidOperationException(key)
        };
        byte[] Patch(byte[] data, int depth)
        {
            var step = path[depth];
            int number = step.Field.Number;
            if (depth + 1 == path.Length)
                return ModuleWire.Replace(data, number, action == "add" && entry.Repeated ? entry.Count : step.Row, replacement);
            var children = ModuleWire.Read(data).Where(x => x.Number == number).ToArray();
            byte[] child = step.Row is int index ? children[index].Content : children.SelectMany(f => f.Content).ToArray();
            return ModuleWire.Replace(data, number, step.Row, ModuleWire.Bytes(number, Patch(child, depth + 1)));
        }
        var result = Patch(source, 0);
        Describe(result);
        return result;
    }

    public static void Stage(IReadOnlyList<Field> fields, byte[] bytes)
    {
        Read(fields);
        Describe(bytes);
        var replacements = new Dictionary<string, string> { ["mt_module.size"] = bytes.Length.ToString(CultureInfo.InvariantCulture) };
        for (int i = 0; i < 3; i++)
            replacements["mt_module.chunk." + i] = Convert.ToBase64String(bytes, Math.Min(bytes.Length, i * 240),
                Math.Clamp(bytes.Length - i * 240, 0, 240));
        var candidate = fields.Select(f => new Field(f.Key, f.Type, replacements.GetValueOrDefault(f.Key, f.Value)));
        ConfigurationArchive.Document(candidate, false);
        foreach (var field in fields)
            if (replacements.TryGetValue(field.Key, out var raw)) field.Value = raw;
    }

    // On import preserve device-owned version fields and hidden Bluetooth
    // compatibility data even if the incoming backup omits their parent.
    public static void Restore(IReadOnlyList<Field> target, IReadOnlyList<Field> source)
    {
        var original = Read(target);
        var incoming = Read(source);
        Describe(original);
        Describe(incoming);
        byte[] Preserve(byte[] current, byte[] backup, ModuleDescriptor[] schema)
        {
            var first = ModuleWire.Read(current);
            foreach (var field in schema)
            {
                var matching = first.Where(x => x.Number == field.Number).ToArray();
                if (!field.Visible || field.ReadOnly)
                {
                    backup = ModuleWire.Replace(backup, field.Number, null,
                        matching.Length == 0 ? null : matching.SelectMany(x => x.Raw).ToArray());
                }
                else if (field.Type == "MESSAGE" && field.Cardinality != "REPEATED" &&
                         field.Children.Any(child => !child.Visible || child.ReadOnly))
                {
                    var old = matching.SelectMany(x => x.Content).ToArray();
                    var child = ModuleWire.Read(backup).Where(x => x.Number == field.Number).SelectMany(x => x.Content).ToArray();
                    var updated = Preserve(old, child, field.Children);
                    if (!child.SequenceEqual(updated))
                        backup = ModuleWire.Replace(backup, field.Number, null, ModuleWire.Bytes(field.Number, updated));
                }
            }
            return backup;
        }
        Stage(target, Preserve(original, incoming, Schema.Value));
    }
}

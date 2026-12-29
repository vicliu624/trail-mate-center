using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Field = TrailMateCenter.Services.DeviceConfiguration.Setting;

namespace TrailMateCenter.ViewModels;

public sealed record CollectionItem(int Index, string Label);

public sealed class SettingsCollection
{
    private readonly bool _wifi;
    private readonly string _prefix;
    private readonly string _countKey;
    private readonly List<Dictionary<string, Field>> _slots = [];
    private static readonly string[] Access = ["network_name", "passphrase", "ifac_size"];
    public int Count { get; private set; }

    public SettingsCollection(IReadOnlyList<Field> fields, bool wifi)
    {
        _wifi = wifi;
        _prefix = wifi ? "wifi.profile." : "rt.net.interface.";
        _countKey = wifi ? "wifi.profile_count" : "rt.net.interface_count";
        var counter = fields.SingleOrDefault(f => f.Key == _countKey);
        if (counter?.Type != "u8" || !byte.TryParse(counter.Value, out var count) || count > (wifi ? 10 : 6))
            throw new InvalidDataException(_countKey);
        Count = count;
        for (int i = 0; i < (wifi ? count : 6); i++) _slots.Add([]);
        foreach (var field in fields.Where(f => f.Key.StartsWith(_prefix, StringComparison.Ordinal)))
        {
            var parts = field.Key[_prefix.Length..].Split('.', 2);
            if (parts.Length != 2 || !int.TryParse(parts[0], out int index) || index < 0 || index >= _slots.Count ||
                index.ToString(CultureInfo.InvariantCulture) != parts[0] || !_slots[index].TryAdd(parts[1], field))
                throw new InvalidDataException(field.Key);
        }
        foreach (var slot in _slots)
        {
            foreach (var pair in Defaults())
                if (!slot.TryGetValue(pair.Key, out var field) || field.Type != pair.Value.Type)
                    throw new InvalidDataException(_prefix + pair.Key);
            if (!wifi && Access.Any(slot.ContainsKey) && (slot.GetValueOrDefault("ifac_size")?.Type != "u16" ||
                slot.GetValueOrDefault("passphrase")?.Type != "str" || slot.GetValueOrDefault("network_name")?.Type != "str"))
                throw new InvalidDataException(_prefix + "ifac_size");
        }
    }

    private Dictionary<string, Field> Defaults()
    {
        Dictionary<string, Field> result = [];
        void Add(string name, string type, string value) => result.Add(name, new(name, type, value));
        if (_wifi)
        {
            Add("ssid", "str", "");
            Add("password", "str", "");
        }
        else
        {
            Add("id", "str", "");
            Add("type", "u8", "0");
            Add("enabled", "bool", "0");
            Add("target_host", "str", "");
            Add("target_port", "u16", "4242");
            Add("group_id", "str", "reticulum");
            Add("discovery_port", "u16", "29716");
            Add("data_port", "u16", "42671");
        }
        return result;
    }

    private string Identity(Dictionary<string, Field> slot) => SettingsPresentation.Display(slot[_wifi ? "ssid" : "id"]);

    public CollectionItem[] Items() => _slots.Take(Count).Select((slot, i) =>
        new CollectionItem(i, $"{i + 1} · {Identity(slot)}")).ToArray();

    public string Prefix(int index) => $"{_prefix}{index}.";

    public int Change(string action, int index, int type)
    {
        if (action == "add")
        {
            if (Count >= (_wifi ? 10 : 6)) throw new InvalidOperationException(_countKey);
            var slot = Defaults();
            if (_wifi) _slots.Add(slot);
            else
            {
                if (type is < 0 or > 2 || _slots.Take(Count).Count(x => x["type"].Value == type.ToString()) >= (type == 2 ? 3 : 1))
                    throw new InvalidOperationException("Interface type limit");
                int n = 1;
                while (_slots.Take(Count).Any(x => Identity(x) == $"center-{n}")) n++;
                slot["id"].Value = $"center-{n}";
                slot["type"].Value = type.ToString(CultureInfo.InvariantCulture);
                foreach (var pair in _slots[Count])
                    if (!Access.Contains(pair.Key)) slot.TryAdd(pair.Key, pair.Value);
                _slots[Count] = slot;
            }
            return Count++;
        }
        if (index < 0 || index >= Count) throw new InvalidOperationException(_prefix);
        if (action == "remove")
        {
            _slots.RemoveAt(index);
            Count--;
            if (!_wifi) _slots.Insert(Count, Defaults());
            return Math.Min(index, Count - 1);
        }
        if (!_wifi && action is "access" or "noaccess")
        {
            var slot = _slots[index];
            foreach (var key in Access)
            {
                if (action == "noaccess") slot.Remove(key);
                else slot.TryAdd(key, key == "ifac_size" ? new(key, "u16", "0") : new(key, "str", ""));
            }
            return index;
        }
        int next = action switch { "up" => index - 1, "down" => index + 1, _ => -1 };
        if (next < 0 || next >= Count) return index;
        (_slots[index], _slots[next]) = (_slots[next], _slots[index]);
        return next;
    }

    public void Validate()
    {
        var identities = new HashSet<string>(StringComparer.Ordinal);
        int[] remaining = [1, 1, 3];
        for (int i = 0; i < Count; i++)
        {
            var row = _slots[i];
            var key = Prefix(i);
            string Value(string suffix) => SettingsPresentation.Display(row[suffix]);
            string id = Identity(row);
            if (string.IsNullOrEmpty(id) || !identities.Add(id) || Encoding.UTF8.GetByteCount(id) > (_wifi ? 32 : 23))
                throw new InvalidDataException(key + (_wifi ? "ssid" : "id"));
            if (_wifi)
            {
                if (Encoding.UTF8.GetByteCount(Value("password")) > 64)
                    throw new InvalidDataException(key + "password");
                continue;
            }
            if (!int.TryParse(Value("type"), out var type) || type is < 0 or > 2 || --remaining[type] < 0)
                throw new InvalidDataException(key + "type");
            if (type == 2 && (!Regex.IsMatch(Value("target_host"), @"^[^\s/?#]+$") ||
                !ushort.TryParse(Value("target_port"), out var port) || port == 0))
                throw new InvalidDataException(key + "target_host/target_port");
            if (type == 1 && (Value("group_id").Length == 0 ||
                !ushort.TryParse(Value("discovery_port"), out var discovery) || discovery is 0 or 65535 ||
                !ushort.TryParse(Value("data_port"), out var data) || data == 0 || data == discovery || data == discovery + 1))
                throw new InvalidDataException(key + "group_id/discovery_port/data_port");
            if (!row.ContainsKey("ifac_size")) continue;
            bool enabled = Value("network_name").Length > 0 || Value("passphrase").Length > 0;
            if (!ushort.TryParse(Value("ifac_size"), out var bits) ||
                (enabled ? bits is < 8 or > 512 || bits % 8 != 0 : bits != 0))
                throw new InvalidDataException(key + "ifac_size");
        }
    }

    public void Restore(SettingsCollection source)
    {
        if (source._wifi != _wifi) throw new InvalidDataException(_prefix);
        source.Validate();
        var known = Defaults().Keys.Concat(_wifi ? Array.Empty<string>() : Access).ToHashSet();
        var originals = _slots.Take(Count).Where(r => Identity(r).Length > 0)
            .ToDictionary(Identity, StringComparer.Ordinal);
        var updated = new List<Dictionary<string, Field>>();
        for (int i = 0; i < source._slots.Count; i++)
        {
            var input = source._slots[i];
            var slot = input.Where(p => known.Contains(p.Key)).ToDictionary();
            var original = i < source.Count ? originals.GetValueOrDefault(Identity(input)) :
                i >= Count && i < _slots.Count ? _slots[i] : null;
            if (original != null)
                foreach (var pair in original) slot.TryAdd(pair.Key, pair.Value);
            updated.Add(slot);
        }
        Count = source.Count;
        _slots.Clear();
        _slots.AddRange(updated);
    }

    public Field[] Apply(IReadOnlyList<Field> fields)
    {
        var result = fields.Where(f => !f.Key.StartsWith(_prefix, StringComparison.Ordinal))
            .Select(f => f.Key == _countKey ? new Field(_countKey, "u8", Count.ToString(CultureInfo.InvariantCulture)) : f).ToList();
        for (int i = 0; i < _slots.Count; i++)
            foreach (var (suffix, field) in _slots[i])
                result.Add(new(Prefix(i) + suffix, field.Type, field.Value));
        return result.ToArray();
    }
}

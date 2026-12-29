using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TrailMateCenter.Services;
using Field = TrailMateCenter.Services.DeviceConfiguration.Setting;

namespace TrailMateCenter.ViewModels;

public sealed partial class NativeSettingsViewModel
{
    private Field[] _baseline = [];
    [ObservableProperty] private bool _loaded;
    [ObservableProperty] private int _collectionKind;
    [ObservableProperty] private int _interfaceType = 2;
    [ObservableProperty] private bool _isInterface;
    [ObservableProperty] private IReadOnlyList<CollectionItem> _items = [];
    [ObservableProperty] private CollectionItem? _item;
    [ObservableProperty] private bool _collectionAvailable;

    private void Attach(DeviceConfiguration? document)
    {
        _document = document;
        _baseline = document?.Settings.Select(f => new Field(f.Key, f.Type, f.Value)).ToArray() ?? [];
        Loaded = document != null;
        Reviewing = false;
        RefreshFields();
        RefreshItems();
    }

    partial void OnCollectionKindChanged(int value)
    {
        IsInterface = value == 1;
        RefreshItems();
    }

    private void RefreshItems(int index = 0)
    {
        Items = [];
        Item = null;
        CollectionAvailable = false;
        if (_document == null) return;
        var key = IsInterface ? "rt.net.interface_count" : "wifi.profile_count";
        if (!_document.Settings.Any(f => f.Key == key)) return;
        var collection = new SettingsCollection(_document.Settings, !IsInterface);
        Items = collection.Items();
        Item = Items.ElementAtOrDefault(index);
        CollectionAvailable = true;
    }

    [RelayCommand]
    private void ChangeCollection(string action)
    {
        if (_document == null || Busy || !CollectionAvailable) return;
        Reviewing = false;
        try
        {
            var collection = new SettingsCollection(_document.Settings, !IsInterface);
            var index = Item?.Index ?? -1;
            if (action != "edit")
            {
                index = collection.Change(action, index, InterfaceType);
                _document = _document.Reshape(collection.Apply(_document.Settings));
                RefreshItems(index);
            }
            Group = IsInterface ? 3 : 8;
            Filter = index < 0 ? "" : collection.Prefix(index);
            RefreshFields();
            Status = Locale.GetString("Tools.LocalOnly");
        }
        catch (Exception ex) { Status = ex.Message; }
    }

    private void ValidateCandidate(IReadOnlyList<Field> fields)
    {
        if (MeshtasticModules.Supported(fields)) MeshtasticModules.Describe(MeshtasticModules.Read(fields));
        var original = _baseline.ToDictionary(f => f.Key);
        var check = fields.Select(f => new Field(f.Key, f.Type,
            original.TryGetValue(f.Key, out var prior) ? prior.Value : f.Original)
        { Value = f.Value }).ToArray();
        foreach (var counter in check.Where(f => f.Key is "wifi.profile_count" or "rt.net.interface_count"))
        {
            var collection = new SettingsCollection(fields, counter.Key == "wifi.profile_count");
            collection.Validate();
        }
        // Collection counters and inactive slots are owned by the structural editor.
        var activeCount = fields.FirstOrDefault(f => f.Key == "rt.net.interface_count")?.Value;
        var active = int.TryParse(activeCount, out var count) ? count : 6;
        var editable = check.Where(f => f.Key is not ("wifi.profile_count" or "rt.net.interface_count") &&
            !(f.Key.StartsWith("rt.net.interface.", StringComparison.Ordinal) &&
              int.TryParse(f.Key.Split('.')[3], out var slot) && slot >= active)).ToArray();
        SettingsPresentation.Validate(editable);
        var mirror = editable.FirstOrDefault(f => f.Key == "mc.base.secondary_psk");
        if (mirror != null) fields.Single(f => f.Key == mirror.Key).Value = mirror.Value;
    }

    public async Task<byte[]> BackupAsync(string password)
    {
        if (_document == null || Busy) throw new InvalidOperationException();
        Busy = true;
        try
        {
            ValidateCandidate(_document.Settings);
            var snapshot = _document.Settings.Select(f => new Field(f.Key, f.Type, f.Value)).ToArray();
            return await Task.Run(() => ConfigurationArchive.Export(snapshot, _author, password));
        }
        finally { Busy = false; }
    }

    public async Task ImportAsync(byte[] archive, string password)
    {
        if (_document == null || Busy) throw new InvalidOperationException();
        Busy = true;
        Reviewing = false;
        try
        {
            var imported = await Task.Run(() => ConfigurationArchive.Import(archive, password));
            var fields = _document.Settings.Select(f => new Field(f.Key, f.Type, f.Value)).ToArray();
            foreach (var wifi in new[] { true, false })
            {
                var key = wifi ? "wifi.profile_count" : "rt.net.interface_count";
                if (!fields.Any(f => f.Key == key) || !imported.Fields.Any(f => f.Key == key)) continue;
                var target = new SettingsCollection(fields, wifi);
                target.Restore(new SettingsCollection(imported.Fields, wifi));
                fields = target.Apply(fields);
            }
            var current = fields.ToDictionary(f => f.Key);
            var skipped = 0;
            var restoreModules = MeshtasticModules.Supported(fields) && MeshtasticModules.Supported(imported.Fields);
            if (restoreModules) MeshtasticModules.Restore(fields, imported.Fields);
            foreach (var value in imported.Fields)
            {
                if (restoreModules && value.Key.StartsWith("mt_module.", StringComparison.Ordinal)) continue;
                if (value.Key is "schema.version" or "document.kind" or "wifi.profile_count" or "rt.net.interface_count" ||
                    value.Key.StartsWith("wifi.profile.") || value.Key.StartsWith("rt.net.interface.")) continue;
                if (!current.TryGetValue(value.Key, out var target) || SettingsPresentation.Row(target).ReadOnly ||
                    value.Key.StartsWith("mt_module.") || value.Key.Contains("ble.", StringComparison.OrdinalIgnoreCase))
                {
                    skipped++;
                    continue;
                }
                if (value.Type != target.Type) throw new InvalidDataException(value.Key);
                target.Value = value.Value;
            }
            ValidateCandidate(fields);
            var candidate = _document.Reshape(fields);
            var differences = ConfigurationComparison.Differences(_baseline, candidate.Settings);
            _document = candidate;
            RefreshFields();
            RefreshItems();
            Status = Locale.Format("Tools.Imported", differences.Count, skipped,
                imported.Fingerprint ?? "—", _author?.Fingerprint.ToLowerInvariant() ?? "—");
        }
        finally { Busy = false; }
    }
}

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System.Security.Cryptography;
using TrailMateCenter.Localization;
using TrailMateCenter.Services;

namespace TrailMateCenter.ViewModels;

public sealed partial class NativeSettingsViewModel(ManagementSession session) : ObservableObject
{
    private DeviceConfiguration? _document;
    private DeviceAuthor? _author;
    private byte[]? _reviewed;
    private static LocalizationService Locale => LocalizationService.Instance;
    [ObservableProperty] private string _filter = "";
    [ObservableProperty] private string _status = "";
    [ObservableProperty] private bool _busy;
    [ObservableProperty] private bool _reviewing;
    [ObservableProperty] private IReadOnlyList<DeviceConfiguration.Setting> _fields = [];
    [ObservableProperty] private DeviceConfiguration.Setting? _selected;
    [ObservableProperty] private string _value = "";
    [ObservableProperty] private bool _editable;
    [ObservableProperty] private char _mask;
    [ObservableProperty] private int _group;
    [ObservableProperty] private IReadOnlyList<SettingRow> _rows = [];
    [ObservableProperty] private SettingRow? _row;
    [ObservableProperty] private SettingChoice? _choice;
    [ObservableProperty] private bool _toggle;
    [ObservableProperty] private bool _useToggle;
    [ObservableProperty] private bool _useChoices;
    [ObservableProperty] private bool _useText;
    private bool _loading;
    [ObservableProperty] private ModuleEditorViewModel? _modules;

    partial void OnGroupChanged(int value) => RefreshFields();
    partial void OnRowChanged(SettingRow? value) => Selected = value?.Field;
    partial void OnChoiceChanged(SettingChoice? value)
    {
        if (!_loading && Editable && value != null) Value = value.Value;
    }
    partial void OnToggleChanged(bool value)
    {
        if (!_loading && Editable && UseToggle) Value = value ? "1" : "0";
    }

    partial void OnSelectedChanged(DeviceConfiguration.Setting? value)
    {
        _loading = true;
        try
        {
            var spec = value == null ? null : SettingsPresentation.Row(value);
            Editable = spec != null && _document != null && SettingsPresentation.Enabled(spec, _document.Settings);
            Mask = spec?.Secret == true ? '●' : '\0';
            Value = value == null ? "" : SettingsPresentation.Display(value);
            UseToggle = value?.Type == "bool";
            Toggle = Value == "1";
            Choice = spec?.Options.FirstOrDefault(o => o.Value == Value);
            UseChoices = !UseToggle && spec?.Options.Length > 0;
            UseText = spec != null && !UseToggle && (!UseChoices || spec.Custom || Choice == null);
        }
        finally { _loading = false; }
    }

    partial void OnValueChanged(string value)
    {
        if (_loading || !Editable || Selected == null) return;
        Selected.Value = SettingsPresentation.Encode(Selected, value ?? "");
        _loading = true;
        try { Choice = Row?.Options.FirstOrDefault(o => o.Value == value); }
        finally { _loading = false; }
        Reviewing = false;
    }

    partial void OnFilterChanged(string value) => RefreshFields();

    private void RefreshFields()
    {
        if (_document == null || !MeshtasticModules.Supported(_document.Settings)) Modules = null;
        else if (Modules?.Matches(_document) != true)
            Modules = new ModuleEditorViewModel(_document, () =>
            {
                Reviewing = false;
                _reviewed = null;
                Status = Locale.GetString("Tools.LocalOnly");
            });
        var current = Selected?.Key;
        Rows = _document?.Settings.Where(field => !field.Key.StartsWith("mt_module.", StringComparison.Ordinal))
            .Select(SettingsPresentation.Row).Where(r =>
            (Group <= 0 || r.Group == Group) && (r.Field.Key.Contains(Filter ?? "", StringComparison.OrdinalIgnoreCase) ||
             r.Label.Contains(Filter ?? "", StringComparison.OrdinalIgnoreCase))).ToArray() ?? [];
        Fields = Rows.Select(r => r.Field).ToArray();
        Row = Rows.FirstOrDefault(r => r.Field.Key == current) ?? Rows.FirstOrDefault();
    }

    [RelayCommand(IncludeCancelCommand = true)]
    private async Task ReadAsync(CancellationToken token)
    {
        if (Busy) return;
        Busy = true;
        Reviewing = false;
        Status = "…";
        try
        {
            var caps = await session.DiscoverAsync(token);
            var author = caps.Operations.Contains(1) && caps.Operations.Contains(2)
                ? await DeviceAuthor.ProveAsync(session, token) : null;
            var snapshot = await DeviceConfiguration.ReadAsync(session, token);
            _author = author;
            Attach(snapshot);
            Status = Locale.Format("Tools.Loaded", snapshot.Settings.Count);
        }
        catch (Exception ex) { Status = ex.Message; }
        finally { Busy = false; }
    }

    [RelayCommand]
    private void Review()
    {
        if (_document == null || Busy) return;
        Reviewing = false;
        try
        {
            ValidateCandidate(_document.Settings);
            var changed = ConfigurationComparison.Differences(_baseline, _document.Settings).ToList();
            if (Modules != null && changed.Any(key => key.StartsWith("mt_module.", StringComparison.Ordinal)))
            {
                var before = MeshtasticModules.Describe(MeshtasticModules.Read(_baseline)).ToDictionary(e => e.Path);
                var after = MeshtasticModules.Describe(MeshtasticModules.Read(_document.Settings)).ToDictionary(e => e.Path);
                var names = before.Keys.Union(after.Keys).Where(key => !before.TryGetValue(key, out var old) ||
                    !after.TryGetValue(key, out var next) || old.Present != next.Present || old.Value != next.Value)
                    .Select(key => "mt_module." + key).ToArray();
                if (names.Length != 0)
                {
                    changed.RemoveAll(key => key.StartsWith("mt_module.", StringComparison.Ordinal));
                    changed.AddRange(names);
                }
            }
            if (changed.Count == 0) { Status = Locale.GetString("Tools.NoChanges"); return; }
            _reviewed = SHA256.HashData(_document.Prepare());
            Status = Locale.Format("Tools.ConfirmFields", string.Join(", ", changed));
            Reviewing = true;
        }
        catch (Exception ex) { Status = ex.Message; }
    }

    [RelayCommand]
    private async Task CommitAsync()
    {
        if (_document == null || _reviewed == null || Busy || !Reviewing) return;
        Busy = true;
        Reviewing = false;
        Status = "…";
        try
        {
            if (_author != null && await DeviceAuthor.ProveAsync(session, session.Lifetime) != _author)
                throw new InvalidOperationException(Locale.GetString("Tools.AuthorChanged"));
            var submitted = _document;
            var restart = await submitted.CommitAsync(_reviewed, null, session.Lifetime);
            Attach(null);
            var saved = Locale.GetString(restart ? "Tools.Restart" : "Tools.Saved");
            Status = saved;
            try
            {
                var actual = await DeviceConfiguration.ReadAsync(session, session.Lifetime);
                if (_author != null && await DeviceAuthor.ProveAsync(session, session.Lifetime) != _author)
                    throw new InvalidOperationException(Locale.GetString("Tools.AuthorChanged"));
                var differences = ConfigurationComparison.Differences(submitted.Settings, actual.Settings);
                Attach(actual);
                Status = saved + " " + (differences.Count > 0
                    ? Locale.Format("Tools.ReadbackDiff", string.Join(", ", differences))
                    : Locale.GetString(_author == null ? "Tools.ReadbackUnverified" : "Tools.ReadbackMatch"));
            }
            catch (Exception ex) { Status = saved + " " + Locale.Format("Tools.ReadbackError", ex.Message); }
        }
        catch (Exception ex) { Status = Locale.Format("Tools.CheckSave", ex.Message); }
        finally { Busy = false; }
    }
}

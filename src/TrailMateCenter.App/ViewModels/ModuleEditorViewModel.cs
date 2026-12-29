using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TrailMateCenter.Localization;
using TrailMateCenter.Services;

namespace TrailMateCenter.ViewModels;

public sealed partial class ModuleEditorViewModel : ObservableObject
{
    private readonly Action _modified;
    private readonly DeviceConfiguration _document;
    private IReadOnlyList<ModuleEntry> _all = [];
    private static LocalizationService Loc => LocalizationService.Instance;
    private bool _loading;
    [ObservableProperty] private string _filter = "";
    [ObservableProperty] private string _status = "";
    [ObservableProperty] private string _help = "";
    [ObservableProperty] private string _size = "";
    [ObservableProperty] private IReadOnlyList<ModuleEntry> _rows = [];
    [ObservableProperty] private ModuleEntry? _selected;
    [ObservableProperty] private string _input = "";
    [ObservableProperty] private bool _toggle;
    [ObservableProperty] private char _mask;
    [ObservableProperty] private IReadOnlyList<ModuleChoice> _choices = [];
    [ObservableProperty] private ModuleChoice? _choice;
    [ObservableProperty] private bool _showChoices;
    [ObservableProperty] private bool _showToggle;
    [ObservableProperty] private bool _showInput;
    [ObservableProperty] private bool _canSet;
    [ObservableProperty] private bool _confirmRemove;
    [ObservableProperty] private string _unit = "";

    public ModuleEditorViewModel(DeviceConfiguration document, Action modified)
    {
        _document = document;
        _modified = modified;
        try { Load(null); }
        catch (Exception ex) { Status = ex.Message; }
    }

    internal bool Matches(DeviceConfiguration? document) => document == _document;
    private static string Language => Loc.CurrentCulture.TwoLetterISOLanguageName == "zh" ? "zh-Hans" : "en";

    private void Load(string? path)
    {
        var bytes = MeshtasticModules.Read(_document.Settings);
        _all = MeshtasticModules.Describe(bytes, Language);
        Size = $"{bytes.Length} / 673 B";
        Refresh(path);
    }

    private void Refresh(string? path)
    {
        Selected = null;
        Rows = _all.Where(e => e.Label.Contains(Filter ?? "", StringComparison.OrdinalIgnoreCase) ||
            e.Path.Contains(Filter ?? "", StringComparison.OrdinalIgnoreCase)).ToArray();
        Selected = Rows.FirstOrDefault(e => e.Path == path) ?? Rows.FirstOrDefault();
    }

    partial void OnFilterChanged(string value) => Refresh(Selected?.Path);

    partial void OnChoiceChanged(ModuleChoice? value)
    {
        if (!_loading && value != null) Input = value.Value.ToString(CultureInfo.InvariantCulture);
    }

    partial void OnSelectedChanged(ModuleEntry? value)
    {
        _loading = true;
        try
        {
            ConfirmRemove = false;
            var spec = value?.Descriptor;
            Input = value?.Value ?? "";
            Mask = spec?.Name is "password" or "psk" or "key" ? '●' : '\0';
            Choices = spec?.Choices[Language] ?? [];
            Choice = Choices.FirstOrDefault(c => c.Value.ToString(CultureInfo.InvariantCulture) == Input);
            Toggle = Input == "1";
            ShowToggle = spec?.Type == "BOOL";
            ShowChoices = Choices.Count != 0;
            ShowInput = value is { IsMessage: false } && !ShowToggle && (!ShowChoices || spec!.Precision || Choice == null);
            CanSet = value is { Enabled: true, IsMessage: false };
            Unit = spec?.Unit switch { "seconds" => "s", "minutes" => "min", "milliseconds" => "ms", _ => "" };
            Help = value switch
            {
                null => "",
                { Enabled: false, Descriptor.ReadOnly: false } => Loc.GetString("Tools.ModulePWM"),
                { Enabled: false } => Loc.GetString("Tools.ModuleLocked"),
                { Repeated: true, Index: null } => $"{value.Count} / {spec!.MaxCount}",
                { IsMessage: true } => Loc.GetString(value.Present ? "Tools.ModulePresent" : "Tools.ModuleAbsent"),
                _ when spec!.MaxBytes.HasValue => $"UTF-8 ≤ {spec.MaxBytes} B",
                _ when spec!.Max.HasValue => $"{spec.Min ?? 0} … {spec.Max} {Unit}",
                _ => spec!.Type
            };
        }
        finally { _loading = false; }
    }

    [RelayCommand]
    private void Stage(string action)
    {
        if (Selected is not { } entry || (action == "remove" && !ConfirmRemove)) return;
        try
        {
            var before = MeshtasticModules.Read(_document.Settings);
            var input = ShowToggle ? (Toggle ? "1" : "0") : Input;
            var updated = MeshtasticModules.Change(before, entry.Path, action, input);
            MeshtasticModules.Stage(_document.Settings, updated);
            _modified();
            Load(entry.Path);
            Status = Loc.GetString("Tools.LocalOnly");
        }
        catch (Exception ex) { Status = ex.Message; }
    }
}

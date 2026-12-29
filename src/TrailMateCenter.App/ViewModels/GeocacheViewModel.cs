using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System.Security.Cryptography;
using System.Globalization;
using System.ComponentModel;
using Mapsui.Projections;
using TrailMateCenter.Localization;
using TrailMateCenter.Services;

namespace TrailMateCenter.ViewModels;

public sealed partial class GeocacheViewModel(ManagementSession session, Action<CacheEntry> show,
    MapViewModel? deviceMap = null) : ObservableObject
{
    private readonly DeviceCaches _service = new(session);
    private readonly CachePublication _publication = new(session, Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "TrailMateCenter", "cache-publications"));
    private static LocalizationService Loc => LocalizationService.Instance;
    private CacheDraft? _draft;
    private byte[]? _operation;
    private CancellationTokenSource? _running;
    [ObservableProperty] private IReadOnlyList<CacheEntry> _entries = [];
    [ObservableProperty] private CacheEntry? _selected;
    [ObservableProperty] private string _name = "";
    [ObservableProperty] private string _description = "";
    [ObservableProperty] private string _hint = "";
    [ObservableProperty] private string _details = "";
    [ObservableProperty] private string _status = "";
    [ObservableProperty] private bool _busy;
    [ObservableProperty] private bool _located;
    [ObservableProperty] private bool _editable;
    [ObservableProperty] private bool _loaded;
    [ObservableProperty] private bool _confirmed;
    [ObservableProperty] private bool _pending;
    [ObservableProperty] private bool _dirty;
    [ObservableProperty] private string _latitude = "";
    [ObservableProperty] private string _longitude = "";
    [ObservableProperty] private int _state;
    [ObservableProperty] private int _difficulty;
    [ObservableProperty] private int _terrain;
    [ObservableProperty] private int _size;
    public string[] Ratings { get; } = Enumerable.Range(2, 9).Select(i => (i / 2m).ToString("0.0", CultureInfo.InvariantCulture)).ToArray();

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (Loaded && Editable && e.PropertyName is nameof(Name) or nameof(Description) or nameof(Hint) or
            nameof(Latitude) or nameof(Longitude) or nameof(State) or nameof(Difficulty) or nameof(Terrain) or nameof(Size))
        {
            Dirty = true;
            Confirmed = false;
            Located = !string.IsNullOrWhiteSpace(Latitude) && !string.IsNullOrWhiteSpace(Longitude);
        }
    }

    private static string Degrees(int? coordinate) =>
        coordinate.HasValue ? (coordinate.Value / 10000000m).ToString("F7", CultureInfo.InvariantCulture) : "";

    private static int? E7(string value, bool latitude)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (!decimal.TryParse(value.Trim(), NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture, out var number) || number < (latitude ? -90 : -180) ||
            number > (latitude ? 90 : 179.9999999m) || decimal.Round(number, 7) != number)
            throw new InvalidDataException(Loc.GetString("Tools.InvalidCoordinate"));
        return (int)(number * 10000000m);
    }

    private CacheDraft Capture()
    {
        if (_draft == null) throw new InvalidOperationException();
        var lat = E7(Latitude, true);
        var lon = E7(Longitude, false);
        if (lat.HasValue != lon.HasValue) throw new InvalidDataException(Loc.GetString("Tools.InvalidCoordinate"));
        return new(_draft.Entry with { Name = Name, State = State, LatitudeE7 = lat, LongitudeE7 = lon },
            Description.ReplaceLineEndings("\n"), Hint.ReplaceLineEndings("\n"), Difficulty + 2, Terrain + 2, Size);
    }

    private void Display(CacheDraft draft)
    {
        Loaded = false;
        _draft = draft;
        Name = draft.Entry.Name;
        Description = draft.Description;
        Hint = draft.Hint;
        State = draft.Entry.State;
        Latitude = Degrees(draft.Entry.LatitudeE7);
        Longitude = Degrees(draft.Entry.LongitudeE7);
        Difficulty = draft.DifficultyX2 - 2;
        Terrain = draft.TerrainX2 - 2;
        Size = draft.Size;
        Editable = _service.Editable(draft.Entry);
        Confirmed = false;
        Loaded = true;
        Dirty = draft.Entry.Generation == 0;
    }

    [RelayCommand]
    private Task NewDraftAsync() => RunAsync(async token =>
    {
        if (Dirty || Pending) return;
        var draft = await _service.NewAsync(token);
        Selected = null;
        Entries = Entries.Where(e => e.Generation != 0).Prepend(draft.Entry).ToArray();
        Selected = draft.Entry;
        Display(draft);
        Status = Loc.GetString("Tools.CacheLocal");
    });

    [RelayCommand]
    private void FromMap()
    {
        if (!Editable || Pending || deviceMap == null) return;
        var center = deviceMap.Map.Navigator.Viewport;
        var (lon, lat) = SphericalMercator.ToLonLat(center.CenterX, center.CenterY);
        Latitude = lat.ToString("F7", CultureInfo.InvariantCulture);
        Longitude = lon.ToString("F7", CultureInfo.InvariantCulture);
    }

    [RelayCommand]
    private void Discard()
    {
        if (Busy) return;
        _operation = null;
        Dirty = Pending = false;
        Selected = null;
        Entries = Entries.Where(e => e.Generation > 0).ToArray();
        Status = Loc.GetString("Tools.CacheDiscarded");
    }

    partial void OnSelectedChanged(CacheEntry? value)
    {
        ClearReview();
        Loaded = Editable = Confirmed = false;
        _draft = null;
        Located = value?.Located == true;
        Name = Description = Hint = "";
        Details = value == null ? "" : Loc.Format("Tools.CacheDetails",
            Located ? $"{value.LatitudeE7 / 1e7:F7}, {value.LongitudeE7 / 1e7:F7}" : "—", value.Latest, value.Confirmed);
    }

    private async Task RunAsync(Func<CancellationToken, Task> action)
    {
        if (Busy) return;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(session.Lifetime);
        _running = cts;
        Busy = true;
        Status = "…";
        try { await action(cts.Token); }
        catch (Exception ex) { Status = Pending ? Loc.Format("Tools.CachePending", ex.Message) : ex.Message; }
        finally { Busy = false; _running = null; }
    }

    [RelayCommand]
    private void Cancel() => _running?.Cancel();

    [RelayCommand]
    private Task RefreshAsync() => RunAsync(async token =>
    {
        if (Dirty || Pending) return;
        Selected = null;
        Entries = [];
        Entries = await _service.ListAsync(token);
        Selected = Entries.FirstOrDefault();
        Pending = false;
        _operation = null;
        Status = Loc.Format("Tools.CacheCount", Entries.Count);
    });

    [RelayCommand]
    private void Map()
    {
        try
        {
            var entry = Loaded ? Capture().Entry : Selected;
            if (entry is { Located: true }) show(entry);
        }
        catch (Exception ex) { Status = ex.Message; }
    }

    [RelayCommand]
    private Task ReadAsync() => RunAsync(async token =>
    {
        if (Selected == null || Pending || Dirty) return;
        var draft = await _service.ReadAsync(Selected, token);
        Display(draft);
        Status = Loc.Format("Tools.CacheRatings", draft.DifficultyX2 / 2.0, draft.TerrainX2 / 2.0,
            draft.Size, Editable ? Loc.GetString("Tools.CacheEditable") : Loc.GetString("Tools.CacheReadOnly"));
    });

    [RelayCommand]
    private Task SaveAsync() => RunAsync(async token =>
    {
        if (_draft == null || !Confirmed || !Editable) return;
        Confirmed = false;
        var edit = Capture();
        var id = _operation ?? RandomNumberGenerator.GetBytes(16);
        await _service.SaveEditAsync(_draft, edit, id, () =>
        {
            _operation = id;
            Pending = Dirty = true;
        }, token);
        _operation = null;
        Dirty = Pending = false;
        Selected = null;
        Entries = [];
        Status = Loc.GetString("Tools.CacheSaved");
    });
}

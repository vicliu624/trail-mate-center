using Avalonia.Controls;
using Avalonia.Interactivity;
using Mapsui;
using Mapsui.Layers;
using Mapsui.Projections;
using Mapsui.Widgets.ButtonWidgets;
using TrailMateCenter.Localization;
using TrailMateCenter.Services;
using TrailMateCenter.ViewModels;

namespace TrailMateCenter.Views;

public partial class RouteMapWindow : Window
{
    private static LocalizationService Loc => LocalizationService.Instance;
    private readonly OutdoorViewModel? _owner;
    private readonly string _original = "";
    internal RouteSketch Sketch { get; private set; } = new("");

    public RouteMapWindow()
    {
        InitializeComponent();
        var map = new Mapsui.Map { CRS = "EPSG:3857", BackColor = Mapsui.Styles.Color.FromArgb(255, 18, 37, 53) };
        map.Layers.Add(new Layer
        {
            Name = "Route editor",
            Style = null,
            DataSource = new TmapMapProvider(1),
            Attribution = new HyperlinkWidget { Text = "© OpenStreetMap contributors", Url = "https://www.openstreetmap.org/copyright" }
        });
        Surface.Map = map;
        map.Navigator.RotationLock = true;
        Editor.Navigator = map.Navigator;
        Editor.Changed += Refresh;
        map.Navigator.ViewportChanged += (_, _) => { Editor.InvalidateVisual(); UpdatePosition(); };
        Opened += (_, _) => { Editor.Sketch = Sketch; Fit(); Refresh(null); };
        Closed += (_, _) => { Editor.Navigator = null; map.Dispose(); };
    }

    public RouteMapWindow(OutdoorViewModel owner) : this()
    {
        _owner = owner;
        _original = owner.Coordinates;
        Sketch = new RouteSketch(_original);
        Heading.Text = string.IsNullOrWhiteSpace(owner.RouteTitle) ? Loc.GetString("Tools.EditMap") : owner.RouteTitle;
    }

    private void UpdatePosition()
    {
        var view = Surface.Map.Navigator.Viewport;
        var (x, y) = SphericalMercator.ToLonLat(view.CenterX, view.CenterY);
        var point = Sketch.Selected is { } v ? Sketch.Lines[v.Segment][v.Index] : new TrackPoint(x, y);
        var label = Sketch.Selected is { } selected
            ? Loc.Format("Tools.Vertex", selected.Segment + 1, selected.Index + 1)
            : Loc.GetString("Tools.MapCenter");
        PointCaption.Text = label;
        CoordinateText.Text = FormattableString.Invariant($"{point.Longitude:F7}°, {point.Latitude:F7}°");
    }

    private void Refresh(string? error)
    {
        UndoEdit.IsEnabled = Sketch.CanUndo;
        RedoEdit.IsEnabled = Sketch.CanRedo;
        DeletePoint.IsEnabled = ReverseLine.IsEnabled = Sketch.Selected.HasValue;
        SplitLine.IsEnabled = Sketch.CanSplit;
        JoinLine.IsEnabled = Sketch.CanJoin;
        NewLine.IsEnabled = Sketch.Valid;
        ApplyChanges.IsEnabled = Sketch.Valid && Sketch.CanUndo;
        Stats.Text = Loc.Format("Tools.SketchStats", Sketch.Count, Sketch.Lines.Count);
        Help.Text = error ?? Loc.GetString(Editor.StartNext ? "Tools.NextPoint" :
            Editor.IsHitTestVisible ? "Tools.DrawHint" : "Tools.PanHint");
        UpdatePosition();
        Editor.InvalidateVisual();
    }

    private void Fit()
    {
        var nav = Surface.Map.Navigator;
        if (Sketch.Count == 0)
        {
            if (_owner?.EditingViewport is { Resolution: > 0 } view)
                nav.CenterOnAndZoomTo(new MPoint(view.CenterX, view.CenterY), view.Resolution, 0, null);
            return;
        }
        double west = double.MaxValue, east = double.MinValue, south = double.MaxValue, north = double.MinValue;
        foreach (var point in Sketch.Lines.SelectMany(line => line))
        {
            var (x, y) = SphericalMercator.FromLonLat(point.Longitude, Math.Clamp(point.Latitude, -85.05112878, 85.05112878));
            west = Math.Min(west, x);
            east = Math.Max(east, x);
            south = Math.Min(south, y);
            north = Math.Max(north, y);
        }
        var margin = Math.Max(50, Math.Max(east - west, north - south) * 0.12);
        nav.ZoomToBox(new MRect(west - margin, south - margin, east + margin, north + margin), MBoxFit.Fit, 0, null);
    }

    private void Zoom(object? sender, RoutedEventArgs args)
    {
        if (sender is not Button button) return;
        var nav = Surface.Map.Navigator;
        if (button.Tag is "fit") Fit();
        else nav.ZoomTo(nav.Viewport.Resolution * (button.Tag is "in" ? .5 : 2), 0, null);
    }

    private void SetMode(object? sender, RoutedEventArgs args)
    {
        Editor.StartNext = false;
        Editor.IsHitTestVisible = DrawMode.IsChecked == true;
        Refresh(null);
    }

    private void Edit(object? sender, RoutedEventArgs args)
    {
        if (sender is not Button button) return;
        bool start = Editor.StartNext;
        Editor.StartNext = false;
        switch (button.Tag)
        {
            case "segment":
                DrawMode.IsChecked = Editor.IsHitTestVisible = true;
                Editor.StartNext = !start;
                break;
            case "split": Sketch.Split(); break;
            case "join": Sketch.Join(); break;
            case "delete": Sketch.Delete(); break;
            case "reverse": Sketch.Reverse(); break;
            case "undo": Sketch.Undo(); break;
            case "redo": Sketch.Redo(); break;
        }
        Refresh(null);
    }

    private void Cancel(object? sender, RoutedEventArgs args) => Close();

    private void Apply(object? sender, RoutedEventArgs args)
    {
        try { _owner?.ApplyMapChanges(_original, Sketch); Close(); }
        catch (Exception ex) { Refresh(ex.Message); }
    }
}

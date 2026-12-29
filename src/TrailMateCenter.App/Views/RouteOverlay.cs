using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Mapsui.Extensions;
using Mapsui.Manipulations;
using Mapsui.Projections;
using TrailMateCenter.Services;
using TrailMateCenter.ViewModels;

namespace TrailMateCenter.Views;

public sealed class RouteOverlay : Control
{
    private static readonly Pen Outline = new(Brush.Parse("#E5091726"), 7);
    private static readonly Pen PathPen = new(Brush.Parse("#38DBBD"), 3.5);
    private static readonly Pen Rim = new(Brush.Parse("#132D40"), 2);
    private static readonly IBrush Start = Brush.Parse("#7AF59D");
    private static readonly IBrush End = Brush.Parse("#FF9470");
    private static readonly IBrush Selected = Brush.Parse("#FFDD70");
    private static readonly IBrush PointFill = Brush.Parse("#F1FAFF");
    private static readonly Pen GridLine = new(Brush.Parse("#495F8CA3"), 1);
    private static readonly Pen CenterMark = new(Brush.Parse("#ADD0EAF6"), 1.5);
    private static readonly IBrush GridText = Brush.Parse("#C2DAEAF8");
    private static readonly Typeface GridFont = new("Segoe UI");
    private Point? _press;
    private Point? _preview;
    private RouteVertex? _drag;
    private IPointer? _pointer;
    internal RouteSketch? Sketch { get; set; }
    internal Mapsui.Navigator? Navigator { get; set; }
    internal bool StartNext { get; set; }
    internal event Action<string?>? Changed;

    internal static Point Project(TrackPoint point, Mapsui.Viewport viewport)
    {
        var (x, y) = SphericalMercator.FromLonLat(point.Longitude, Math.Clamp(point.Latitude, -85.05112878, 85.05112878));
        var screen = viewport.WorldToScreen(x, y);
        return new Point(screen.X, screen.Y);
    }

    private TrackPoint Coordinate(Point p)
    {
        var world = Navigator!.Viewport.ScreenToWorld(new ScreenPosition(p.X, p.Y));
        var (lon, lat) = SphericalMercator.ToLonLat(world.X, world.Y);
        return new TrackPoint(Math.Clamp(lon, -180, 180), Math.Clamp(lat, -85.05112878, 85.05112878));
    }

    private static double Squared(Point a, Point b) =>
        (a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y);

    private RouteVertex? Hit(Point cursor, bool edge)
    {
        if (Sketch == null || Navigator == null) return null;
        var viewport = Navigator.Viewport;
        double best = edge ? 64 : 121;
        RouteVertex? match = null;
        for (int s = 0; s < Sketch.Lines.Count; s++)
        {
            var line = Sketch.Lines[s];
            Point previous = default;
            for (int i = 0; i < line.Count; i++)
            {
                var p = Project(line[i], viewport);
                var distance = Squared(cursor, p);
                if (edge)
                {
                    distance = double.PositiveInfinity;
                    double length = Squared(previous, p);
                    if (i > 0 && length > 0 && Math.Abs(line[i].Longitude - line[i - 1].Longitude) <= 180)
                    {
                        var t = Math.Clamp(((cursor.X - previous.X) * (p.X - previous.X) +
                            (cursor.Y - previous.Y) * (p.Y - previous.Y)) / length, 0, 1);
                        distance = Squared(cursor, new Point(previous.X + (p.X - previous.X) * t, previous.Y + (p.Y - previous.Y) * t));
                    }
                }
                previous = p;
                if (distance < best) { best = distance; match = new(s, i); }
            }
        }
        return match;
    }

    private static void DrawReference(DrawingContext context, Mapsui.Viewport view, Rect area)
    {
        if (!double.IsFinite(view.Resolution) || area.Width <= 0 || area.Height <= 0) return;
        static double Step(double minimum)
        {
            var magnitude = Math.Pow(10, Math.Floor(Math.Log10(Math.Max(minimum, 1e-7))));
            var fraction = minimum / magnitude;
            return magnitude * (fraction <= 1 ? 1 : fraction <= 2 ? 2 : fraction <= 5 ? 5 : 10);
        }
        void Label(string text, Point at) => context.DrawText(new FormattedText(text,
            System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight, GridFont, 11, GridText), at);
        var center = area.Center;
        var (_, lat) = SphericalMercator.ToLonLat(view.CenterX, view.CenterY);
        var metres = view.Resolution * Math.Max(0.08, Math.Cos(lat * Math.PI / 180));
        var dx = Math.Min(90, Step(115 * view.Resolution / 111319.49));
        var dy = Math.Min(45, Step(72 * metres / 111319.49));
        var (left, bottom) = SphericalMercator.ToLonLat(view.CenterX - center.X * view.Resolution,
            view.CenterY - center.Y * view.Resolution);
        for (double lon = Math.Ceiling(Math.Max(-180, left) / dx) * dx; lon <= 180; lon += dx)
        {
            var x = Project(new(lon, 0), view).X;
            if (x > area.Width) break;
            context.DrawLine(GridLine, new(x, 0), new(x, area.Height));
            if (x > 50 && x < area.Width - 95) Label($"{lon:0.#######}°", new(x + 5, 8));
        }
        for (double yLat = Math.Ceiling(Math.Max(-85, bottom) / dy) * dy; yLat <= 85; yLat += dy)
        {
            var y = Project(new(0, yLat), view).Y;
            if (y < 0) break;
            context.DrawLine(GridLine, new(0, y), new(area.Width, y));
            if (y > 25 && y < area.Height - 48) Label($"{yLat:0.#######}°", new(7, y - 16));
        }
        context.DrawLine(CenterMark, center - new Point(7, 0), center + new Point(7, 0));
        context.DrawLine(CenterMark, center - new Point(0, 7), center + new Point(0, 7));
        var length = Step(55 * metres);
        var pixels = length / metres;
        var x0 = area.Width - pixels - 22;
        var y0 = area.Height - 40;
        context.DrawLine(CenterMark, new(x0, y0), new(x0 + pixels, y0));
        context.DrawLine(CenterMark, new(x0, y0 - 5), new(x0, y0 + 1));
        context.DrawLine(CenterMark, new(x0 + pixels, y0 - 5), new(x0 + pixels, y0 + 1));
        Label(length >= 1000 ? $"{length / 1000:0.##} km" : $"{length:0.##} m", new(x0, y0 - 22));
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var area = new Rect(Bounds.Size);
        context.DrawRectangle(Brushes.Transparent, null, area);
        if (Sketch == null || Navigator == null || Navigator.Viewport.Resolution <= 0) return;
        var view = Navigator.Viewport;
        DrawReference(context, view, area);
        var geometry = new StreamGeometry();
        var markers = new List<(Point Point, IBrush Fill)>();
        Point? selected = null;
        using (var pen = geometry.Open())
        {
            for (int s = 0; s < Sketch.Lines.Count; s++)
            {
                var segment = Sketch.Lines[s];
                Point? lastMarker = null;
                for (int i = 0; i < segment.Count; i++)
                {
                    var key = new RouteVertex(s, i);
                    var point = _drag == key && _preview.HasValue ? _preview.Value : Project(segment[i], view);
                    bool gap = i > 0 && Math.Abs(segment[i].Longitude - segment[i - 1].Longitude) > 180;
                    if (gap) pen.EndFigure(false);
                    if (i == 0 || gap) pen.BeginFigure(point, false);
                    else pen.LineTo(point);
                    if (Sketch.Selected == key) selected = point;
                    if (!area.Contains(point) || lastMarker.HasValue && i != segment.Count - 1 &&
                        Squared(lastMarker.Value, point) < 81) continue;
                    markers.Add((point, i == 0 ? Start : i == segment.Count - 1 ? End : PointFill));
                    lastMarker = point;
                }
                if (segment.Count > 0) pen.EndFigure(false);
            }
        }
        context.DrawGeometry(null, Outline, geometry);
        context.DrawGeometry(null, PathPen, geometry);
        foreach (var mark in markers) context.DrawEllipse(mark.Fill, Rim, mark.Point, 4.5, 4.5);
        if (selected.HasValue) context.DrawEllipse(Selected, Rim, selected.Value, 8, 8);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        if (Sketch == null || Navigator == null || _pointer != null ||
            !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        _press = e.GetPosition(this);
        _pointer = e.Pointer;
        _drag = StartNext ? null : Hit(_press.Value, false);
        if (_drag.HasValue) Sketch.Select(_drag.Value);
        e.Pointer.Capture(this);
        e.Handled = true;
        InvalidateVisual();
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        if (e.Pointer != _pointer || !_drag.HasValue) return;
        _preview = e.GetPosition(this);
        InvalidateVisual();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        if (_press == null || e.Pointer != _pointer || Sketch == null) return;
        string? error = null;
        try
        {
            var p = e.GetPosition(this);
            if (new Rect(Bounds.Size).Contains(p))
            {
                if (_drag is { } hit)
                {
                    if (Squared(_press.Value, p) > 9) Sketch.Move(hit, Coordinate(p));
                }
                else if (Squared(_press.Value, p) <= 36)
                {
                    if (!StartNext && Hit(p, true) is { } edge) Sketch.Insert(edge, Coordinate(p));
                    else Sketch.Append(Coordinate(p), StartNext);
                    StartNext = false;
                }
            }
        }
        catch (InvalidDataException ex) { error = ex.Message; }
        finally
        {
            e.Pointer.Capture(null);
            e.Handled = true;
            InvalidateVisual();
            Changed?.Invoke(error);
        }
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        _press = _preview = null;
        _drag = null;
        _pointer = null;
        InvalidateVisual();
        base.OnPointerCaptureLost(e);
    }
}

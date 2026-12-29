using System.Collections.Immutable;
using System.Globalization;
using TrailMateCenter.Localization;
using TrailMateCenter.Services;

namespace TrailMateCenter.ViewModels;

public readonly record struct RouteVertex(int Segment, int Index);

// Persistent lists share untouched points across edits. Dragging commits one
// change at release, even for recordings close to the 100,000 point limit.
public sealed class RouteSketch
{
    private sealed record State(ImmutableList<ImmutableList<TrackPoint>> Lines, RouteVertex? Selection, int Count);
    private State _state;
    private readonly List<State> _undo = [];
    private readonly Stack<State> _redo = new();
    public IReadOnlyList<ImmutableList<TrackPoint>> Lines => _state.Lines;
    public RouteVertex? Selected => _state.Selection;
    public int Count => _state.Count;
    public bool CanUndo => _undo.Count != 0;
    public bool CanRedo => _redo.Count != 0;
    public bool Valid => Count >= 2 && Lines.All(s => s.Count >= 2);
    public bool CanSplit => Selected is { } p && p.Index >= 2 && p.Index <= Lines[p.Segment].Count - 2;
    public bool CanJoin => Selected is { Segment: > 0 };

    public RouteSketch(string coordinates)
    {
        var source = Parse(coordinates);
        _state = new(source.Select(x => x.ToImmutableList()).ToImmutableList(), null, source.Sum(x => x.Length));
    }

    internal static List<TrackPoint[]> Parse(string coordinates)
    {
        var result = new List<TrackPoint[]>();
        var segment = new List<TrackPoint>();
        int count = 0, number = 0;
        foreach (var line in coordinates.ReplaceLineEndings("\n").Split('\n'))
        {
            number++;
            if (string.IsNullOrWhiteSpace(line))
            {
                if (segment.Count != 0) result.Add(segment.ToArray());
                segment.Clear();
                continue;
            }
            var pair = line.Split(',');
            if (pair.Length != 2 || !double.TryParse(pair[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var x) ||
                !double.TryParse(pair[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var y) ||
                !double.IsFinite(x) || !double.IsFinite(y) || Math.Abs(x) > 180 || Math.Abs(y) > 90 || ++count > 100000)
                throw new InvalidDataException(LocalizationService.Instance.Format("Tools.StudioLine", number));
            segment.Add(new(x, y));
        }
        if (segment.Count != 0) result.Add(segment.ToArray());
        return result;
    }

    public void Select(RouteVertex vertex)
    {
        _ = Lines[vertex.Segment][vertex.Index];
        _state = _state with { Selection = vertex };
    }

    private void Commit(ImmutableList<ImmutableList<TrackPoint>> lines, RouteVertex? selected, int delta = 0)
    {
        if (Count + delta > 100000) throw new InvalidDataException("100000");
        _undo.Add(_state);
        if (_undo.Count > 80) _undo.RemoveAt(0);
        _redo.Clear();
        _state = new(lines, selected, Count + delta);
    }

    private static TrackPoint Checked(TrackPoint p)
    {
        if (!double.IsFinite(p.Longitude) || !double.IsFinite(p.Latitude) ||
            Math.Abs(p.Longitude) > 180 || Math.Abs(p.Latitude) > 90)
            throw new InvalidDataException(LocalizationService.Instance.GetString("Tools.InvalidCoordinate"));
        return p;
    }

    public void Append(TrackPoint point, bool newLine = false)
    {
        if (newLine || Lines.Count == 0)
        {
            Commit(_state.Lines.Add(ImmutableList.Create(Checked(point))), new(Lines.Count, 0), 1);
            return;
        }
        int line = Selected?.Segment ?? Lines.Count - 1;
        Insert(new(line, Lines[line].Count), point);
    }

    public void Insert(RouteVertex at, TrackPoint point)
    {
        var updated = Lines[at.Segment].Insert(at.Index, Checked(point));
        Commit(_state.Lines.SetItem(at.Segment, updated), at, 1);
    }

    public void Move(RouteVertex at, TrackPoint point)
    {
        if (Lines[at.Segment][at.Index] == point) return;
        var updated = Lines[at.Segment].SetItem(at.Index, Checked(point));
        Commit(_state.Lines.SetItem(at.Segment, updated), at);
    }

    public void Delete()
    {
        if (Selected is not { } p) return;
        var updated = Lines[p.Segment].RemoveAt(p.Index);
        if (updated.Count == 0) Commit(_state.Lines.RemoveAt(p.Segment), null, -1);
        else Commit(_state.Lines.SetItem(p.Segment, updated), new(p.Segment, Math.Min(p.Index, updated.Count - 1)), -1);
    }

    public void Split()
    {
        if (!CanSplit || Selected is not { } p) return;
        var line = Lines[p.Segment];
        var lines = _state.Lines.SetItem(p.Segment, line.GetRange(0, p.Index))
            .Insert(p.Segment + 1, line.GetRange(p.Index, line.Count - p.Index));
        Commit(lines, new(p.Segment + 1, 0));
    }

    public void Join()
    {
        if (!CanJoin || Selected is not { } p) return;
        var previous = Lines[p.Segment - 1];
        var lines = _state.Lines.RemoveAt(p.Segment).SetItem(p.Segment - 1, previous.AddRange(Lines[p.Segment]));
        Commit(lines, new(p.Segment - 1, previous.Count + p.Index));
    }

    public void Reverse()
    {
        if (Selected is not { } p) return;
        var line = Lines[p.Segment];
        Commit(_state.Lines.SetItem(p.Segment, line.Reverse()), new(p.Segment, line.Count - p.Index - 1));
    }

    public void Undo()
    {
        if (!CanUndo) return;
        _redo.Push(_state);
        _state = _undo[^1];
        _undo.RemoveAt(_undo.Count - 1);
    }

    public void Redo()
    {
        if (!CanRedo) return;
        _undo.Add(_state);
        _state = _redo.Pop();
    }

    public string Serialize()
    {
        if (!Valid) throw new InvalidDataException(LocalizationService.Instance.GetString("Tools.SketchIncomplete"));
        return string.Join("\n\n", Lines.Select(points => string.Join("\n", points.Select(p =>
            FormattableString.Invariant($"{p.Longitude:F7}, {p.Latitude:F7}")))));
    }
}

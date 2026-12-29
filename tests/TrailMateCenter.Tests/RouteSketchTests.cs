using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using System.Globalization;
using TrailMateCenter.Localization;
using TrailMateCenter.Services;
using TrailMateCenter.ViewModels;
using TrailMateCenter.Views;

namespace TrailMateCenter.Tests;

[Collection("Navigation UI")]
public sealed class RouteSketchTests
{
    private static OutdoorViewModel Device(ManagementSession session) =>
        new(session, (_, _) => throw new InvalidOperationException("No dashboard navigation expected"));

    private static ManagementSession Session() => new((_, _) => throw new InvalidOperationException("No USB write expected"), default);

    [Fact]
    public void SplitJoinReverseAndDeleteRespectSegmentBoundaries()
    {
        var sketch = new RouteSketch("1,1\n2,2\n3,3\n4,4");
        sketch.Select(new(0, 1));
        Assert.False(sketch.CanSplit);
        sketch.Select(new(0, 2));
        sketch.Split();
        Assert.Equal(2, sketch.Lines.Count);
        Assert.True(sketch.CanJoin);
        sketch.Reverse();
        Assert.Equal(4, sketch.Lines[1][0].Longitude);
        sketch.Join();
        Assert.Single(sketch.Lines);
        sketch.Undo();
        sketch.Undo();
        sketch.Delete();
        Assert.False(sketch.Valid);
        Assert.Throws<InvalidDataException>(() => sketch.Serialize());
        sketch.Undo();
        Assert.True(sketch.Valid);
        sketch.Redo();
        Assert.False(sketch.Valid);
        sketch.Append(new(5, 5));
        Assert.True(sketch.Valid);
        Assert.False(sketch.CanRedo);
        Assert.Equal(2, RouteSketch.Parse(sketch.Serialize()).Count);
    }

    [AvaloniaFact]
    public async Task DraftSessionIsIsolatedAndSignedReviewCannotSurviveEdits()
    {
        var session = Session();
        var vm = Device(session);
        vm.RouteTitle = "Example";
        vm.Coordinates = "1,2\n3,4";
        await vm.ReviewRouteCommand.ExecuteAsync(null);
        vm.SignConsent = true;
        var original = vm.Coordinates;
        var sketch = new RouteSketch(original);
        sketch.Move(new(0, 1), new(4, 5));
        Assert.True(vm.Reviewed);
        Assert.Equal(original, vm.Coordinates);
        vm.ApplyMapChanges(original, sketch);
        Assert.False(vm.Reviewed);
        Assert.False(vm.SignConsent);
        Assert.Equal(4, vm.Draft().Segments[0][1].Longitude);
        Assert.Throws<InvalidOperationException>(() => vm.ApplyMapChanges(original, sketch));
        session.Stop();
        Assert.Throws<InvalidOperationException>(() => vm.ApplyMapChanges(vm.Coordinates, sketch));
    }

    [AvaloniaTheory]
    [InlineData("zh-CN", 780, 600)]
    [InlineData("en-US", 1040, 740)]
    public void PointerEditingStagesUntilApplied(string locale, int width, int height)
    {
        LocalizationService.Instance.ApplyCulture(new CultureInfo(locale));
        var vm = Device(Session());
        vm.RouteTitle = "Ridgeline";
        var window = new RouteMapWindow(vm) { Width = width, Height = height };
        try
        {
            window.Show();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            var editor = window.FindControl<RouteOverlay>("Editor")!;
            var sketch = window.Sketch;
            Assert.True(editor.Bounds.Width > 600 && editor.Bounds.Height > 240);
            Point At(double x, double y) => editor.TranslatePoint(
                new Point(x * editor.Bounds.Width, y * editor.Bounds.Height), window)!.Value;
            void Drag(Point from, Point to)
            {
                window.MouseMove(from);
                window.MouseDown(from, MouseButton.Left);
                window.MouseMove(to, RawInputModifiers.LeftMouseButton);
                window.MouseUp(to, MouseButton.Left);
                Dispatcher.UIThread.RunJobs();
            }
            void Click(Point p) => Drag(p, p);
            void Press(string name)
            {
                var button = window.FindControl<Button>(name)!;
                Assert.True(button.IsEffectivelyEnabled, name);
                Click(button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value);
            }
            Click(At(.36, .37));
            Click(At(.64, .63));
            Assert.Equal(2, sketch.Count);
            Click(At(.5, .5));
            Assert.Equal(3, sketch.Count);
            var old = sketch.Lines[0][1];
            Drag(At(.5, .5), At(.51, .31));
            Assert.Equal(3, sketch.Count);
            Assert.NotEqual(old, sketch.Lines[0][1]);
            Press("UndoEdit");
            Assert.Equal(old, sketch.Lines[0][1]);
            Press("RedoEdit");
            Press("NewLine");
            Click(At(.39, .73));
            Assert.False(window.FindControl<Button>("ApplyChanges")!.IsEffectivelyEnabled);
            Click(At(.62, .72));
            Assert.Equal(2, sketch.Lines.Count);
            Assert.Equal("", vm.Coordinates);
            var evidence = Environment.GetEnvironmentVariable("ROUTE_UI_EVIDENCE");
            if (!string.IsNullOrEmpty(evidence))
            {
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                using var image = window.CaptureRenderedFrame();
                Assert.NotNull(image);
                image.Save(Path.Combine(evidence, $"route-map-{locale}.png"));
            }
            Press("DrawMode");
            Assert.False(editor.IsHitTestVisible);
            var before = sketch.Serialize();
            Drag(At(.4, .5), At(.6, .55));
            Assert.Equal(before, sketch.Serialize());
            Press("ApplyChanges");
            Assert.Equal(before, vm.Coordinates);
            Assert.Equal(2, vm.Draft().Segments.Count);
        }
        finally { if (window.IsVisible) window.Close(); }
    }
}

using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using TrailMateCenter.Localization;
using TrailMateCenter.Views;

namespace TrailMateCenter.Tests;

[Collection("Navigation UI")]
public sealed class MainWindowLayoutTests
{
    [AvaloniaTheory]
    [InlineData("zh-CN", 900, 600)]
    [InlineData("en-US", 900, 600)]
    [InlineData("zh-CN", 1280, 800)]
    [InlineData("en-US", 1440, 900)]
    public void ToolbarAndAllWorkspaceHeadersFit(string locale, int width, int height)
    {
        LocalizationService.Instance.ApplyCulture(new CultureInfo(locale));
        var resources = Application.Current!.Resources.MergedDictionaries;
        var root = new Uri("avares://TrailMateCenter.App/");
        var shared = new ResourceInclude(root) { Source = new Uri(root, "Views/SharedTemplates.axaml") };
        resources.Add(shared);
        var window = new MainWindow { Width = width, Height = height };
        try
        {
            window.Show();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            var tabs = window.FindControl<TabControl>("Workspaces")!;
            Assert.Equal(12, tabs.ItemCount);
            var boxes = new List<Rect>();
            foreach (var item in tabs.Items.OfType<TabItem>())
            {
                var point = item.TranslatePoint(default, window)!.Value;
                var rect = new Rect(point, item.Bounds.Size);
                Assert.True(rect.Width >= 50 && rect.Height >= 22 && rect.X >= 0 &&
                    rect.Right <= width + 1 && rect.Bottom < height, $"{item.Header} at {rect}");
                Assert.DoesNotContain(boxes, other => other.Intersects(rect));
                boxes.Add(rect);
            }
            Assert.Equal(12, boxes.Count);
            var port = window.FindControl<ComboBox>("PrimaryPort")!;
            Assert.True(port.Bounds.Width >= 120);
            foreach (var name in new[] { "ConnectDevice", "DisconnectDevice", "Preferences" })
            {
                var button = window.FindControl<Button>(name)!;
                var x = button.TranslatePoint(default, window)!.Value.X;
                Assert.True(x > 0 && x + button.Bounds.Width <= width);
                Assert.False(string.IsNullOrWhiteSpace(button.Content?.ToString()));
            }
            var preferences = window.FindControl<Button>("Preferences")!;
            preferences.Flyout!.ShowAt(preferences);
            Dispatcher.UIThread.RunJobs();
            Assert.True(preferences.Flyout.IsOpen);
            preferences.Flyout.Hide();
            foreach (int index in new[] { 8, 9, 10, 11 })
            {
                tabs.SelectedIndex = index;
                window.UpdateLayout();
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(index, tabs.SelectedIndex);
            }
        }
        finally
        {
            window.Close();
            resources.Remove(shared);
        }
    }
}

using System.Globalization;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using TrailMateCenter.Localization;
using TrailMateCenter.Views;

namespace TrailMateCenter.Tests;

[Collection("Navigation UI")]
public sealed class IdentityViewTests
{
    [AvaloniaTheory]
    [InlineData("zh-CN", "保存加密备份")]
    [InlineData("en-US", "Save encrypted backup")]
    public void ProtocolSwitchClearsConsentAndPasswords(string culture, string label)
    {
        LocalizationService.Instance.ApplyCulture(new CultureInfo(culture));
        var view = new AuthorIdentityView();
        var window = new Window { Content = view, Width = 780, Height = 640 };
        try
        {
            window.Show();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            var export = view.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, label));
            Assert.True(export.IsVisible);
            var passwords = new[] { view.FindControl<TextBox>("Password")!, view.FindControl<TextBox>("Repeat")! };
            foreach (var input in passwords)
            {
                Assert.NotEqual('\0', input.PasswordChar);
                input.Text = "temporary password";
            }
            var consent = view.FindControl<CheckBox>("ExportConsent")!;
            consent.IsChecked = true;
            var selector = view.FindControl<ComboBox>("Kind")!;
            Assert.Equal(0, selector.SelectedIndex);
            selector.SelectedIndex = 2;
            Assert.False(consent.IsChecked);
            Assert.All(passwords, input => Assert.True(string.IsNullOrEmpty(input.Text)));
            Assert.False(view.FindControl<StackPanel>("Confirmation")!.IsVisible);
        }
        finally { window.Close(); }
    }
}

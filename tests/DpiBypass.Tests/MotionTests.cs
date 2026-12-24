using System.Text.RegularExpressions;
using System.Xml.Linq;
using Xunit;

namespace DpiBypass.Tests;

/// <summary>
/// The window's movement goes through one place, and one switch turns it all off.
/// </summary>
/// <remarks>
/// WPF is not available here, so this reads the markup and the source. That things really
/// move, arrive and stand still is checked on a running window by the layout self-test.
/// </remarks>
public sealed class MotionTests
{
    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";

    /// <summary>
    /// A storyboard in a style plays whatever the motion preference says, and keeps hold of
    /// what it animated. The greeting's are the exception: each sits behind that preference.
    /// </summary>
    [Fact]
    public void NothingOutsideTheGreetingMovesOnItsOwn()
    {
        foreach (var path in new[] { RepoFiles.SharedThemeXaml, RepoFiles.MainWindowXaml })
        {
            foreach (var storyboard in XDocument.Load(path).Descendants().Where(e => e.Name.LocalName == "BeginStoryboard"))
            {
                var key = storyboard.Ancestors().Select(e => (string?)e.Attribute(X + "Key")).FirstOrDefault(k => k is not null);
                Assert.StartsWith("Welcome", key);
            }
        }
    }

    [Fact]
    public void OneSwitchCoversEveryMovement()
    {
        var motion = Source("Infrastructure", "Motion.cs");
        var app = Source("App.xaml.cs");

        // Windows' own preference is the ceiling: the app's switch can turn motion further
        // down and never back on over the top of it.
        Assert.Contains(
            "SystemParameters.ClientAreaAnimation && _service?.Settings.ReduceMotion != true",
            app, StringComparison.Ordinal);
        Assert.Contains("Motion.Wanted = wanted", app, StringComparison.Ordinal);
        Assert.Contains("Enabled => Wanted && OnScreen && _paused == 0", motion, StringComparison.Ordinal);

        // Flipping it takes effect at once: the ring and the greeting read the bound one.
        Assert.Contains("Raise(nameof(MotionEnabled))", Source("ViewModels", "MainViewModel.Appearance.cs"), StringComparison.Ordinal);
    }

    /// <summary>An animation that holds its end value beats every later setter.</summary>
    [Fact]
    public void NoAnimationKeepsHoldOfWhatItMoved()
    {
        var animations = Regex.Matches(
            Source("Infrastructure", "Motion.cs"),
            @"new (Double|Color)Animation(UsingKeyFrames)?\([^;]*?;|DoubleAnimationUsingKeyFrames Path[^;]*?;",
            RegexOptions.Singleline);

        Assert.True(animations.Count >= 4);
        foreach (Match animation in animations)
        {
            Assert.True(
                animation.Value.Contains("FillBehavior.Stop", StringComparison.Ordinal)
                || animation.Value.Contains("RepeatBehavior.Forever", StringComparison.Ordinal),
                animation.Value);
        }
    }

    /// <summary>
    /// A value given with SetCurrentValue is gone when the animation over it ends: switches
    /// slid back, and everything that had faded out came back lit. The layout self-test
    /// watches it happen on a running window; this keeps the call from returning.
    /// </summary>
    [Fact]
    public void WhereSomethingArrivedIsNotForgotten()
        => Assert.DoesNotContain(".SetCurrentValue(", Source("Infrastructure", "Motion.cs"), StringComparison.Ordinal);

    /// <summary>A click moves the keyboard as well, and leaves no ring behind.</summary>
    [Fact]
    public void AFocusRingAsksHowTheFocusGotThere()
    {
        var markup = File.ReadAllText(RepoFiles.SharedThemeXaml);

        Assert.DoesNotContain("Property=\"IsKeyboardFocused\"", markup, StringComparison.Ordinal);
        Assert.Contains("Property=\"infra:KeyboardFocus.IsVisible\"", markup, StringComparison.Ordinal);
    }

    [Fact]
    public void EveryPageHasTheSameEntrance()
    {
        var pages = XDocument.Load(RepoFiles.MainWindowXaml).Descendants()
            .Where(e => e.Name.LocalName == "TabItem")
            .Select(tab => tab.Descendants().First(e => e.Name.LocalName is "ScrollViewer" or "Grid"
                && e.Ancestors().All(a => a.Name.LocalName != "TabItem.Header")))
            .ToArray();

        Assert.Equal(6, pages.Length);
        Assert.All(pages, page => Assert.True(
            (string?)page.Attribute("Style") == "{StaticResource PageSurfaceStyle}"
            || page.Attributes().Any(a => a.Name.LocalName == "Motion.Entrance" && a.Value == "True")));
    }

    private static string Source(params string[] path)
        => File.ReadAllText(RepoFiles.Find(["src", "DpiBypass.App", .. path]));
}

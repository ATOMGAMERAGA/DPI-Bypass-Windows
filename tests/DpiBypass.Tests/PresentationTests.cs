using System.Collections.ObjectModel;
using System.Collections.Specialized;
using DpiBypass.Core.Presentation;
using Xunit;

namespace DpiBypass.Tests;

public sealed class PresentationTests
{
    [Fact]
    public void AnAnswerOutlivesTheEngineRepeatingItself()
    {
        var clock = new Clock();
        var line = new StandingLine(clock);

        Assert.Equal("Kapalı.", line.Engine("Kapalı."));
        line.Answer("Silindi.", "Kapalı.");

        clock.Now += TimeSpan.FromMinutes(5);
        Assert.Equal("Silindi.", line.Engine("Kapalı."));
    }

    [Fact]
    public void AnAnswerGetsItsReadingTimeAndThenGivesWay()
    {
        var clock = new Clock();
        var line = new StandingLine(clock);
        line.Answer("Ölçülemedi.", "Kapalı.");

        clock.Now += TimeSpan.FromSeconds(1);
        Assert.Equal("Ölçülemedi.", line.Engine("Açık"));

        clock.Now += TimeSpan.FromSeconds(20);
        Assert.Equal("Açık", line.Engine("Açık"));
        Assert.Equal("Kapalı.", line.Engine("Kapalı."));
    }

    [Fact]
    public void ForgettingAnAnswerGivesTheLineBack()
    {
        var line = new StandingLine();
        line.Answer("Silindi.", "Kapalı.");
        line.Forget();
        Assert.Equal("Kapalı.", line.Engine("Kapalı."));
    }

    [Theory]
    [InlineData("a,b,c", "a,b,c", 0)]
    [InlineData("a,b,c", "a,c", 1)]
    [InlineData("a,c", "a,b,c", 1)]
    [InlineData("a,b,c", "c,a,b", 1)]
    [InlineData("a,b", "", 2)]
    [InlineData("", "a,b", 2)]
    [InlineData("a,a,b", "a,b", 2)]
    [InlineData("a,b", "a,a,b", 1)]
    [InlineData("a,b,c", "x,b,y", 4)]
    public void AListIsTurnedIntoAnotherByTouchingOnlyWhatDiffers(string from, string to, int changes)
    {
        var shown = new ObservableCollection<string>(Split(from));
        var seen = new List<NotifyCollectionChangedAction>();
        shown.CollectionChanged += (_, change) => seen.Add(change.Action);

        Assert.Equal(changes > 0, shown.Become(Split(to)));

        Assert.Equal(Split(to), shown);
        Assert.Equal(changes, seen.Count);
        Assert.DoesNotContain(NotifyCollectionChangedAction.Reset, seen);
    }

    [Theory]
    [InlineData("50", 50d)]
    [InlineData(" 7,5 ", 7.5)]
    [InlineData("7.5", 7.5)]
    [InlineData("100 Mbps", 100d)]
    [InlineData("16 mbit/s", 16d)]
    public void ALineSpeedIsReadTheWayItIsTyped(string typed, double speed)
    {
        Assert.True(LinkSpeedInput.TryRead(typed, out var read));
        Assert.Equal(speed, read);
    }

    [Theory]
    [InlineData("hızlı")]
    [InlineData("0")]
    [InlineData("-5")]
    [InlineData("1.000,5")]
    [InlineData("999999999")]
    public void WhatIsNoSpeedIsNotReadAsNone(string typed) => Assert.False(LinkSpeedInput.TryRead(typed, out _));

    [Fact]
    public void AnEmptyBoxMeansMeasureItYourself()
    {
        Assert.True(LinkSpeedInput.TryRead(" ", out var read));
        Assert.Null(read);
    }

    private static string[] Split(string text) => text.Split(',', StringSplitOptions.RemoveEmptyEntries);

    private sealed class Clock : TimeProvider
    {
        public TimeSpan Now { get; set; } = TimeSpan.FromHours(1);

        public override long GetTimestamp() => Now.Ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    }
}

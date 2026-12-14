using DiscCheck.Core.Burning;
using FluentAssertions;

namespace DiscCheck.Core.Tests.Burning;

/// <summary>Storico filters on Burn_Jobs: drive, medium manufacturer, write speed (v2 Requirement 12.4).</summary>
public class BurnJobFilterTests
{
    private static readonly BurnJobRecord Job = new(1, "hash", "Album", 1, "97m24s01f", "Taiyo Yuden", 2822, false,
        new DateTimeOffset(2026, 12, 14, 10, 0, 0, TimeSpan.Zero), null, BurnJobStatus.Completed, null, null, null, BurnOutcome.Ready);

    [Theory]
    [InlineData(null, null, null, true)]
    [InlineData("taiyo", null, null, true)]
    [InlineData("Verbatim", null, null, false)]
    [InlineData(null, 16.0, null, true)]
    [InlineData(null, 24.0, null, false)]
    [InlineData(null, null, "px-760", true)]
    [InlineData(null, null, "iHAS", false)]
    [InlineData("97m24s01f", 16.0, "PLEXTOR", true)]
    public void Matches_CombinesDriveMediumAndSpeed(string? medium, double? speed, string? drive, bool expected)
    {
        var filter = new HistoryFilter(medium, speed, Drive: drive);

        filter.Matches(Job, "PLEXTOR PX-760A").Should().Be(expected);
    }

    [Fact]
    public void DriveFilter_MakesTheFilterActive()
    {
        new HistoryFilter(Drive: "x").IsActive.Should().BeTrue();
        BurnJobFormat.SpeedX(2822).Should().Be(16.0);
    }
}

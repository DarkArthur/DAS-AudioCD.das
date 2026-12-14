using DiscCheck.Burn;
using DiscCheck.Scsi;
using FluentAssertions;

namespace DiscCheck.Scsi.Tests;

/// <summary>Erasing a CD-RW (v2 Requirement 9.8) on the simulated writer.</summary>
public class DiscEraserTests
{
    private static DiscEraser Eraser(FakeBurner drive)
    {
        var now = TimeSpan.Zero;
        return new DiscEraser(drive, d => now += d, () => now += TimeSpan.FromMilliseconds(5));
    }

    private static FakeBurner WrittenCdRw() => new()
    {
        DiscInformation = FakeBurner.DiscInformationWith(status: 2, erasable: true),
        DiscInformationAfterBlank = FakeBurner.DiscInformationWith(status: 0, erasable: true),
    };

    [Fact]
    public void Erase_WrittenCdRw_BlanksWaitsAndChecks()
    {
        var drive = WrittenCdRw();
        drive.Fail(0x00, FakeBurner.Check(0x02, 0x04, 0x07), FakeBurner.Check(0x02, 0x04, 0x07));

        var result = Eraser(drive).Erase(BlankType.Minimal);

        result.Succeeded.Should().BeTrue(result.Message);
        drive.BlankCdb.Should().Equal(0xA1, 0x11, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        drive.Cdbs.Count(c => c[0] == 0x00).Should().Be(3);
        drive.TrayPrevented.Should().BeFalse();
        drive.UnlockCalled.Should().BeTrue();
    }

    [Fact]
    public void Erase_CdR_IsRefusedWithoutBlank()
    {
        var drive = new FakeBurner { DiscInformation = FakeBurner.DiscInformationWith(status: 2, erasable: false) };

        var result = Eraser(drive).Erase(BlankType.Full);

        result.Succeeded.Should().BeFalse();
        result.Message.Should().Contain("non è riscrivibile");
        drive.BlankCdb.Should().BeNull();
        drive.UnlockCalled.Should().BeTrue();
    }

    [Fact]
    public void Erase_StillWrittenAfterwards_Fails()
    {
        var drive = WrittenCdRw();
        drive.DiscInformationAfterBlank = FakeBurner.DiscInformationWith(status: 1, erasable: true);

        var result = Eraser(drive).Erase(BlankType.Minimal);

        result.Succeeded.Should().BeFalse();
        result.Message.Should().Contain("completa");
    }

    [Fact]
    public void Erase_DriveError_IsAValueAndReleasesTheTray()
    {
        var drive = WrittenCdRw().Fail(0xA1, FakeBurner.Check(0x05, 0x24, 0x00));

        var result = Eraser(drive).Erase(BlankType.Full);

        result.Succeeded.Should().BeFalse();
        result.Message.Should().StartWith("Comando di cancellazione (BLANK) non riuscito");
        drive.TrayPrevented.Should().BeFalse();
    }

    [Fact]
    public void Erase_CancelledBefore_DoesNotBlank()
    {
        var drive = WrittenCdRw();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var result = Eraser(drive).Erase(BlankType.Minimal, cts.Token);

        result.Succeeded.Should().BeFalse();
        drive.BlankCdb.Should().BeNull();
    }

    [Fact]
    public void Erase_NeverReady_TimesOut()
    {
        var drive = WrittenCdRw();
        drive.Fail(0x00, Enumerable.Repeat(FakeBurner.Check(0x02, 0x04, 0x07), 1000).ToArray());

        var result = Eraser(drive).Erase(BlankType.Minimal);

        result.Succeeded.Should().BeFalse();
        result.Message.Should().Contain("tempo massimo");
    }
}

using DiscCheck.Burn;
using DiscCheck.Core;
using DiscCheck.Core.Burning;
using DiscCheck.Scsi;
using FluentAssertions;

namespace DiscCheck.Scsi.Tests;

/// <summary>Write commands (v2 task 2.1) on the Fake_Transport.</summary>
public class WriteCommandsTests
{
    [Fact]
    public void Cdbs_AndPayloads()
    {
        var fake = new FakeScsiTransport().Then(FakeScsiTransport.Response.Good([])).Then(FakeScsiTransport.Response.Good([]))
            .Then(FakeScsiTransport.Response.Good([])).Then(FakeScsiTransport.Response.Good([])).Then(FakeScsiTransport.Response.Good([]))
            .Then(FakeScsiTransport.Response.Good([])).Then(FakeScsiTransport.Response.Good([]));

        MmcCommands.ModeSelect10(fake, new byte[] { 0x85, 0x02, 0xAA, 0xBB }).IsSuccess.Should().BeTrue();
        MmcCommands.SendCueSheet(fake, new byte[16]).IsSuccess.Should().BeTrue();
        MmcCommands.Write10(fake, -150, 2, new byte[2 * 2352]).IsSuccess.Should().BeTrue();
        MmcCommands.SynchronizeCache(fake, immediate: true).IsSuccess.Should().BeTrue();
        MmcCommands.Blank(fake, BlankType.Minimal, immediate: true).IsSuccess.Should().BeTrue();
        MmcCommands.PreventAllowMediumRemoval(fake, prevent: true).IsSuccess.Should().BeTrue();
        MmcCommands.SetCdSpeed(fake, MmcCommands.MaxSpeed, 2822).IsSuccess.Should().BeTrue();

        var c = fake.Calls;
        c[0].Cdb.Should().Equal(0x55, 0x10, 0, 0, 0, 0, 0, 0, 12, 0);
        c[0].DataOut.Should().Equal(0, 0, 0, 0, 0, 0, 0, 0, 0x05, 0x02, 0xAA, 0xBB); // PS bit cleared
        c[1].Cdb.Should().Equal(0x5D, 0, 0, 0, 0, 0, 0, 0, 16, 0);
        c[2].Cdb.Should().Equal(0x2A, 0, 0xFF, 0xFF, 0xFF, 0x6A, 0, 0, 2, 0); // LBA -150, two's complement
        c[2].Direction.Should().Be(DataDirection.Out);
        c[2].DataOut.Should().HaveCount(4704);
        c[3].Cdb.Should().Equal(0x35, 0x02, 0, 0, 0, 0, 0, 0, 0, 0);
        c[4].Cdb.Should().Equal(0xA1, 0x11, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        c[5].Cdb.Should().Equal(0x1E, 0, 0, 0, 1, 0);
        c[6].Cdb.Should().Equal(0xBB, 0, 0xFF, 0xFF, 0x0B, 0x06, 0, 0, 0, 0, 0, 0);
    }

    [Fact]
    public void Errors_AreValues_AndBadArgumentsThrowBeforeSending()
    {
        var fake = new FakeScsiTransport().Then(FakeScsiTransport.Response.Check(0x05, 0x24, 0x00));
        MmcCommands.SendCueSheet(fake, new byte[8]).Error.Should().BeOfType<MmcError.CommandError>()
            .Which.Sense.Should().Be(new SenseData(0x05, 0x24, 0x00));

        var limited = new FakeScsiTransport { MaxTransferBytes = 65536 };
        var tooBig = () => MmcCommands.Write10(limited, 0, 28, new byte[28 * 2352]);
        tooBig.Should().Throw<ArgumentException>();
        var badCue = () => MmcCommands.SendCueSheet(limited, new byte[7]);
        badCue.Should().Throw<ArgumentException>();
        limited.Calls.Should().BeEmpty();
    }

    [Fact]
    public void WriteParametersForSao_SetsOnlyTheSaoFields()
    {
        var page = MmcParsers.ParseWriteParametersPage(FakeScsiTransport.LoadFixture("dh16afsh-blank-mode-sense-05.bin")).Value;
        var sao = page.ForSao(testWrite: true, bufferUnderrunFree: true);
        sao[0].Should().Be(0x05);
        sao[2].Should().Be(0x40 | 0x10 | 0x02);
        sao[3].Should().Be(0x00);
        sao[4].Should().Be(0x00);
        sao[8].Should().Be(0x00);
        sao.AsSpan(9).ToArray().Should().Equal(page.Page.AsSpan(9).ToArray());
        page.ForSao(testWrite: false, bufferUnderrunFree: false)[2].Should().Be(0x02);
    }
}

/// <summary>BurnSession step by step on the simulated writer (v2 task 2.6).</summary>
public class BurnSessionTests
{
    private sealed class MemoryBlocks(IEnumerable<WriteBlock> blocks) : IWriteBlockSource
    {
        private readonly IEnumerator<WriteBlock> _e = blocks.GetEnumerator();
        public WriteBlock? Next(CancellationToken ct) => _e.MoveNext() ? _e.Current : null;
    }

    private static (TrackLayout Layout, byte[] Cue) Disc()
    {
        var sources = new Dictionary<string, SourceInfo>
        {
            ["a.wav"] = new("a.wav", 588 * 300 + 100, PcmFormat.CdAudio),
            ["b.wav"] = new("b.wav", 588 * 310, PcmFormat.CdAudio),
        };
        var project = new BurnProject
        {
            Tracks =
            [
                new TrackSpec { Segments = [new(new SourceRef("a.wav", null))], SilencePregapFrames = 150 },
                new TrackSpec { Segments = [new(new SourceRef("b.wav", null))] },
            ],
        };
        var layout = TrackLayoutPlanner.Plan(project, p => sources[p].Samples);
        return (layout, CueSheetBuilder.Build(layout));
    }

    private static IWriteBlockSource Blocks(TrackLayout layout, int maxTransfer = 65536) =>
        new MemoryBlocks(WriteBlockPlanner.Plan(-150, layout.TotalFrames, maxTransfer)
            .Select(c => new WriteBlock(c.Lba, c.Sectors, Enumerable.Repeat((byte)(c.Lba & 0xFF), c.Sectors * 2352).ToArray())));

    private static (BurnSession Session, Func<TimeSpan> Now) Session(FakeBurner drive)
    {
        var now = TimeSpan.Zero;
        return (new BurnSession(drive, d => now += d, () => now += TimeSpan.FromMilliseconds(5)), () => now);
    }

    private static BurnOptions TestWrite => new(2822, TestWrite: true);

    [Fact]
    public void TestWrite_RunsTheWholeSequence_AndLeavesTheMediumBlank()
    {
        var drive = new FakeBurner();
        var (layout, cue) = Disc();
        var progress = new List<BurnProgress>();

        var result = Session(drive).Session.Run(cue, layout, Blocks(layout), TestWrite, new SyncProgress(progress.Add));

        result.Status.Should().Be(BurnStatus.Completed, result.Message);
        result.WriteStarted.Should().BeTrue();
        var ops = drive.Cdbs.Select(c => c[0]).ToList();
        ops.TakeWhile(o => o != 0x2A).Should().Equal(0x1E, 0x00, 0x51, 0x46, 0xBB, 0x5A, 0x55, 0x5A, 0x5D);
        ops.SkipWhile(o => o != 0x35).Should().Equal(0x35, 0x00, 0x51, 0x1E);
        ops.Should().Contain(0x5C);
        drive.Cdbs.Last()[0].Should().Be(0x1E);
        drive.TrayPrevented.Should().BeFalse("the tray is released at the end");
        drive.UnlockCalled.Should().BeTrue();

        drive.ModeSelectPage![2].Should().Be(0x40 | 0x10 | 0x02, "BUFE, Test_Write, SAO");
        drive.CueSheet.Should().Equal(cue);
        drive.Writes.First().Lba.Should().Be(-150);
        drive.Writes.Sum(w => w.Sectors).Should().Be(layout.TotalFrames);
        drive.Writes.Should().OnlyContain(w => w.Sectors <= 27);
        drive.Writes.Zip(drive.Writes.Skip(1)).Should().OnlyContain(p => p.First.Lba + p.First.Sectors == p.Second.Lba);
        drive.WrittenData.Should().HaveCount(layout.TotalFrames * 2352);
        progress.Should().Contain(p => p.Step == BurnStep.Writing && p.BufferFillPercent != null);
        progress.Last().Step.Should().Be(BurnStep.Done);
    }

    [Fact]
    public void RealWrite_IsRefusedUntilB3_WithoutSendingCommands()
    {
        var drive = new FakeBurner();
        var (layout, cue) = Disc();
        var result = Session(drive).Session.Run(cue, layout, Blocks(layout), new BurnOptions(2822, TestWrite: false));
        result.Status.Should().Be(BurnStatus.Failed);
        drive.Cdbs.Should().BeEmpty();
    }

    [Fact]
    public void DriveIgnoringTestWrite_StopsBeforeAnyWrite()
    {
        var drive = new FakeBurner { IgnoreTestWriteBit = true };
        var (layout, cue) = Disc();
        var result = Session(drive).Session.Run(cue, layout, Blocks(layout), TestWrite);
        result.Status.Should().Be(BurnStatus.Failed);
        result.Step.Should().Be(BurnStep.WriteParameters);
        result.WriteStarted.Should().BeFalse();
        drive.Cdbs.Should().NotContain(c => c[0] == 0x5D || c[0] == 0x2A);
        drive.TrayPrevented.Should().BeFalse();
    }

    [Fact]
    public void NonBlankMedium_AndLockedVolume_AreRefused()
    {
        var written = new FakeBurner { DiscInformation = FakeScsiTransport.LoadFixture("dh16afsh-read-disc-information.bin") };
        var (layout, cue) = Disc();
        var r1 = Session(written).Session.Run(cue, layout, Blocks(layout), TestWrite);
        r1.Step.Should().Be(BurnStep.Medium);
        r1.Message.Should().Contain("non è vuoto");

        var busy = new FakeBurner { LockSucceeds = false };
        var r2 = Session(busy).Session.Run(cue, layout, Blocks(layout), TestWrite);
        r2.Step.Should().Be(BurnStep.ExclusiveAccess);
        busy.Cdbs.Should().BeEmpty();
    }

    [Fact]
    public void NoDisc_IsReported()
    {
        var drive = new FakeBurner().Fail(0x00, FakeBurner.Check(0x02, 0x3A, 0x00));
        var (layout, cue) = Disc();
        var r = Session(drive).Session.Run(cue, layout, Blocks(layout), TestWrite);
        r.Message.Should().Be("Nessun disco nel drive.");
        drive.TrayPrevented.Should().BeFalse();
    }

    [Fact]
    public void LongWriteInProgress_IsRetried_OtherWriteErrorsStopTheJob()
    {
        var (layout, cue) = Disc();
        var busy = new FakeBurner().Fail(0x2A, FakeBurner.Check(0x02, 0x04, 0x08), FakeBurner.Check(0x02, 0x04, 0x08));
        Session(busy).Session.Run(cue, layout, Blocks(layout), TestWrite).Status.Should().Be(BurnStatus.Completed);
        busy.Writes.Sum(w => w.Sectors).Should().Be(layout.TotalFrames);

        var failing = new FakeBurner();
        var (session, _) = Session(failing);
        failing.Fail(0x2A, Good(), FakeBurner.Check(0x03, 0x0C, 0x00));
        var r = session.Run(cue, layout, Blocks(layout), TestWrite);
        r.Status.Should().Be(BurnStatus.Failed);
        r.Step.Should().Be(BurnStep.Writing);
        r.Lba.Should().Be(-150 + 27);
        r.WriteStarted.Should().BeTrue();
        failing.TrayPrevented.Should().BeFalse();
        failing.Cdbs.Should().NotContain(c => c[0] == 0x35);
    }

    [Fact]
    public void LongWriteBeyondTheLimit_IsAnError()
    {
        var (layout, cue) = Disc();
        var drive = new FakeBurner().Fail(0x2A, Enumerable.Repeat(FakeBurner.Check(0x02, 0x04, 0x08), 1000).ToArray());
        var r = Session(drive).Session.Run(cue, layout, Blocks(layout), TestWrite with { LongWriteRetryLimit = TimeSpan.FromSeconds(1) });
        r.Status.Should().Be(BurnStatus.Failed);
        r.Lba.Should().Be(-150);
    }

    [Fact]
    public void Closing_WaitsWhileTheDriveIsBusy_AndTimesOut()
    {
        var (layout, cue) = Disc();
        var drive = new FakeBurner();
        for (int i = 0; i < 5; i++) drive.ClosingTur.Enqueue(FakeBurner.Check(0x02, 0x04, 0x07));
        Session(drive).Session.Run(cue, layout, Blocks(layout), TestWrite).Status.Should().Be(BurnStatus.Completed);

        var stuck = new FakeBurner();
        for (int i = 0; i < 10_000; i++) stuck.ClosingTur.Enqueue(FakeBurner.Check(0x02, 0x04, 0x07));
        var r = Session(stuck).Session.Run(cue, layout, Blocks(layout), TestWrite with { CloseTimeout = TimeSpan.FromSeconds(5) });
        r.Status.Should().Be(BurnStatus.Failed);
        r.Step.Should().Be(BurnStep.Closing);
    }

    [Fact]
    public void MediumWrittenAfterTestWrite_IsADriveError()
    {
        var (layout, cue) = Disc();
        var drive = new FakeBurner { DiscInformationAfterClose = FakeScsiTransport.LoadFixture("dh16afsh-read-disc-information.bin") };
        var r = Session(drive).Session.Run(cue, layout, Blocks(layout), TestWrite);
        r.Status.Should().Be(BurnStatus.Failed);
        r.Step.Should().Be(BurnStep.CheckAfterTest);
    }

    [Fact]
    public void Cancellation_BeforeAndDuringWriting()
    {
        var (layout, cue) = Disc();
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var before = new FakeBurner();
        Session(before).Session.Run(cue, layout, Blocks(layout), TestWrite, ct: cancelled.Token).Status.Should().Be(BurnStatus.Cancelled);
        before.Cdbs.Should().BeEmpty();

        using var cts = new CancellationTokenSource();
        var during = new FakeBurner();
        int n = 0;
        var source = new MemoryBlocks(WriteBlockPlanner.Plan(-150, layout.TotalFrames, 65536).Select(c =>
        {
            if (++n == 3) cts.Cancel();
            return new WriteBlock(c.Lba, c.Sectors, new byte[c.Sectors * 2352]);
        }));
        var r = Session(during).Session.Run(cue, layout, source, TestWrite, ct: cts.Token);
        r.Status.Should().Be(BurnStatus.Cancelled);
        r.WriteStarted.Should().BeTrue();
        during.TrayPrevented.Should().BeFalse();
        during.UnlockCalled.Should().BeTrue();
    }

    [Fact]
    public void DisconnectedDrive_EndsWithAnError()
    {
        var (layout, cue) = Disc();
        var drive = new FakeBurner().Fail(0x2A, new ScsiResult(0, null, 0, new TransportError.WinError(1167)));
        var r = Session(drive).Session.Run(cue, layout, Blocks(layout), TestWrite);
        r.Status.Should().Be(BurnStatus.Failed);
        r.Error.Should().BeOfType<MmcError.CommandError>().Which.Transport.Should().Be(new TransportError.WinError(1167));
    }

    private static ScsiResult Good() => new(ScsiResult.StatusGood, null, 0, null);

    private sealed class SyncProgress(Action<BurnProgress> report) : IProgress<BurnProgress>
    {
        public void Report(BurnProgress value) => report(value);
    }
}

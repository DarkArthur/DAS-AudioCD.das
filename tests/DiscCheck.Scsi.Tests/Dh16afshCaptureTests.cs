using DiscCheck.Burn;
using DiscCheck.Core;
using DiscCheck.Scsi;
using FluentAssertions;

namespace DiscCheck.Scsi.Tests;

/// <summary>
/// Real responses of the ATAPI DVD A DH16AFSH (fw DS2M, OEM Lite-On) with a finalized CD-R inserted, captured on
/// 2026-12-11 by <c>WriteCapabilitiesHardwareTests</c> (v2 task 1.3, docs/risks.md R4).
/// </summary>
public class Dh16afshCaptureTests
{
    private static byte[] Fixture(string name) => FakeScsiTransport.LoadFixture($"dh16afsh-{name}.bin");

    [Fact]
    public void CdMastering_AllCapabilities_NotCurrentForAWrittenDisc()
    {
        var caps = MmcParsers.ParseCdMasteringFeature(Fixture("get-configuration-002e")).Value!;
        caps.Should().Be(new CdMasteringCapabilities(Current: false, BufferUnderrunFree: true, Sao: true, RawMultiSession: true,
            Raw: true, TestWrite: true, CdRw: true, RwSubcode: true, MaxCueSheetLength: 3328));

        // The same feature is found in the full feature list.
        MmcParsers.ParseCdMasteringFeature(Fixture("get-configuration-all")).Value.Should().Be(caps);
    }

    [Fact]
    public void Page2A_WriteSpeeds32_24_16()
    {
        var p = MmcParsers.ParseModePage2AWrite(Fixture("mode-sense-2a")).Value;
        p.CdRWrite.Should().BeTrue();
        p.CdRwWrite.Should().BeTrue();
        p.TestWrite.Should().BeTrue();
        p.WriteSpeedsKBps.Should().Equal(5645, 4234, 2823);
        MmcParsers.ParseModePage2A(Fixture("mode-sense-2a")).Value.C2PointersSupported.Should().BeTrue();
    }

    [Fact]
    public void WriteParameters_DefaultsArePacketWithBufe()
    {
        var p = MmcParsers.ParseWriteParametersPage(Fixture("mode-sense-05")).Value;
        p.WriteType.Should().Be(WriteType.Packet);
        p.BufferUnderrunFree.Should().BeTrue();
        p.TestWrite.Should().BeFalse();
        p.Page.Should().HaveCount(0x34);
    }

    [Fact]
    public void DiscInformation_AndAtip_OfAFinalizedCdR()
    {
        var info = MmcParsers.ParseDiscInformation(Fixture("read-disc-information")).Value;
        info.Status.Should().Be(RecordingStatus.Complete);
        info.Erasable.Should().BeFalse();
        info.LastPossibleLeadOutLba.Should().BeNull();

        AtipParser.TryParse(Fixture("read-atip"), out var id, out _).Should().BeTrue();
        id.Should().Be(new AtipTime(97, 34, 23));
        AtipParser.TryParseCapacity(Fixture("read-atip"), out var leadOut, out var rw).Should().BeTrue();
        leadOut.Should().Be((79 * 60 + 59) * 75 + 73 - 150);
        rw.Should().BeFalse();

        MmcParsers.ParseBufferCapacity(Fixture("read-buffer-capacity")).Value.TotalBytes.Should().Be(256 * 1024);
    }

    [Fact]
    public void Probe_WrittenDisc_DriveCanWriteButIsNotReady()
    {
        var fake = new FakeScsiTransport()
            .When(WriteQueriesTests.GetCdMasteringCdb, FakeScsiTransport.Response.Good(Fixture("get-configuration-002e")))
            .When(WriteQueriesTests.ModeSense2AWriteCdb, FakeScsiTransport.Response.Good(Fixture("mode-sense-2a")))
            .When(WriteQueriesTests.ModeSense05Cdb, FakeScsiTransport.Response.Good(Fixture("mode-sense-05")))
            .When(WriteQueriesTests.TestUnitReadyCdb, FakeScsiTransport.Response.Good([]))
            .When(WriteQueriesTests.ReadDiscInfoCdb, FakeScsiTransport.Response.Good(Fixture("read-disc-information")))
            .When(WriteQueriesTests.ReadAtipCdb, FakeScsiTransport.Response.Good(Fixture("read-atip")));

        var report = WriteCapabilitiesProbe.Probe(fake);

        report.CanWriteSao.Should().BeTrue();
        report.CanWriteCdText.Should().BeTrue();
        report.WriteSpeedsX.Should().Equal(32, 24, 16);
        report.Media.Should().Be(MediaState.Complete);
        report.MaxLeadOutLba.Should().BeNull();
        report.ReadyForBurn.Should().BeFalse();
    }

    // ---- blank CD-R (second capture, same day) -----------------------------------------------------------

    [Fact]
    public void Blank_CdMasteringIsCurrent_CdRwBitFollowsTheMedium()
    {
        var caps = MmcParsers.ParseCdMasteringFeature(Fixture("blank-get-configuration-002e")).Value!;
        caps.Current.Should().BeTrue();
        caps.Sao.Should().BeTrue();
        caps.RwSubcode.Should().BeTrue();
        caps.CdRw.Should().BeFalse("with a CD-R inserted the drive clears the CD-RW bit");
        MmcParsers.ParseCdMasteringFeature(Fixture("blank-get-configuration-all")).Value.Should().Be(caps);
    }

    [Fact]
    public void Blank_DiscAndTrackInformation()
    {
        var info = MmcParsers.ParseDiscInformation(Fixture("blank-read-disc-information")).Value;
        info.Status.Should().Be(RecordingStatus.Blank);
        info.LastPossibleLeadOutLba.Should().Be(359848);
        info.LastSessionLeadInLba.Should().Be((97 * 60 + 34) * 75 + 23 - 450_150);

        var track = MmcParsers.ParseTrackInformation(Fixture("blank-read-track-information")).Value;
        track.Blank.Should().BeTrue();
        track.NextWritableAddress.Should().Be(0);
        track.FreeBlocks.Should().Be(359846);
    }

    [Fact]
    public void Probe_BlankCdR_IsReadyForBurn()
    {
        var fake = new FakeScsiTransport()
            .When(WriteQueriesTests.GetCdMasteringCdb, FakeScsiTransport.Response.Good(Fixture("blank-get-configuration-002e")))
            .When(WriteQueriesTests.ModeSense2AWriteCdb, FakeScsiTransport.Response.Good(Fixture("blank-mode-sense-2a")))
            .When(WriteQueriesTests.ModeSense05Cdb, FakeScsiTransport.Response.Good(Fixture("blank-mode-sense-05")))
            .When(WriteQueriesTests.TestUnitReadyCdb, FakeScsiTransport.Response.Good([]))
            .When(WriteQueriesTests.ReadDiscInfoCdb, FakeScsiTransport.Response.Good(Fixture("blank-read-disc-information")))
            .When(WriteQueriesTests.ReadAtipCdb, FakeScsiTransport.Response.Good(Fixture("read-atip")));

        var report = WriteCapabilitiesProbe.Probe(fake);

        report.Media.Should().Be(MediaState.Blank);
        report.MaxLeadOutLba.Should().Be(359848);
        report.ReadyForBurn.Should().BeTrue();
        WriteCapabilitiesProbe.Describe(report).Should().Contain("Supporto: CD-R vuoto")
            .And.Contain(l => l.StartsWith("Capacità: 79:59:73"));
    }
}

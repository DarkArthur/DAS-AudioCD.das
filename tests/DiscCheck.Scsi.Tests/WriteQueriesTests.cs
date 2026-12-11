using DiscCheck.Burn;
using DiscCheck.Core;
using DiscCheck.Scsi;
using FluentAssertions;

namespace DiscCheck.Scsi.Tests;

/// <summary>Read-only commands for writing (v2 B1, task 1.2) on synthetic fixtures (tests/Fixtures/README.md).</summary>
public class WriteQueriesTests
{
    private static byte[] Fixture(string name) => FakeScsiTransport.LoadFixture(name);

    internal static readonly byte[] GetCdMasteringCdb = [0x46, 0x02, 0x00, 0x2E, 0, 0, 0, 0, 0x40, 0];
    internal static readonly byte[] ModeSense2AWriteCdb = [0x5A, 0x08, 0x2A, 0, 0, 0, 0, 0x02, 0x00, 0];
    internal static readonly byte[] ModeSense05Cdb = [0x5A, 0x08, 0x05, 0, 0, 0, 0, 0x00, 0x80, 0];
    internal static readonly byte[] ReadDiscInfoCdb = [0x51, 0, 0, 0, 0, 0, 0, 0, 34, 0];
    internal static readonly byte[] ReadAtipCdb = [0x43, 0x00, 0x04, 0, 0, 0, 0, 0x08, 0x00, 0];
    internal static readonly byte[] TestUnitReadyCdb = new byte[6];

    [Fact]
    public void CdMasteringFeature_IsParsed()
    {
        var caps = MmcParsers.ParseCdMasteringFeature(Fixture("get-configuration-cd-mastering.bin")).Value!;
        caps.Should().Be(new CdMasteringCapabilities(Current: true, BufferUnderrunFree: true, Sao: true, RawMultiSession: false,
            Raw: false, TestWrite: true, CdRw: true, RwSubcode: true, MaxCueSheetLength: 4096));
    }

    [Fact]
    public void CdMasteringFeature_AbsentIsNull_TruncatedIsParseError()
    {
        MmcParsers.ParseCdMasteringFeature(Fixture("get-configuration.bin")).Value.Should().BeNull();
        MmcParsers.ParseCdMasteringFeature(Fixture("get-configuration-cd-mastering.bin").AsSpan(0, 14))
            .Error.Should().BeOfType<MmcError.ParseError>();
        MmcParsers.ParseCdMasteringFeature(Fixture("get-configuration-truncated.bin"))
            .Error.Should().BeOfType<MmcError.ParseError>();
    }

    [Fact]
    public void GetCdMasteringFeature_SendsRequestType2FromFeature002E()
    {
        var fake = new FakeScsiTransport().WhenFixture(GetCdMasteringCdb, "get-configuration-cd-mastering.bin");
        MmcCommands.GetCdMasteringFeature(fake).Value!.Sao.Should().BeTrue();
        fake.Calls.Single().Cdb.Should().Equal(GetCdMasteringCdb);
    }

    [Fact]
    public void DiscInformation_BlankCdR()
    {
        var info = MmcParsers.ParseDiscInformation(Fixture("read-disc-information-blank.bin")).Value;
        info.Status.Should().Be(RecordingStatus.Blank);
        info.Erasable.Should().BeFalse();
        info.LastPossibleLeadOutLba.Should().Be((79 * 60 + 59) * 75 + 74 - 150);
        info.LastSessionLeadInLba.Should().Be((97 * 60 + 26) * 75 + 66 - 450_150);
    }

    [Fact]
    public void DiscInformation_CompleteRw_AndTruncated()
    {
        var info = MmcParsers.ParseDiscInformation(Fixture("read-disc-information-complete-rw.bin")).Value;
        info.Status.Should().Be(RecordingStatus.Complete);
        info.Erasable.Should().BeTrue();
        info.LastPossibleLeadOutLba.Should().BeNull();
        info.LastTrackInLastSession.Should().Be(9);

        MmcParsers.ParseDiscInformation(Fixture("read-disc-information-blank.bin").AsSpan(0, 23))
            .Error.Should().Be(new MmcError.ParseError("READ DISC INFORMATION", 24, 23));
    }

    [Fact]
    public void ReadDiscInformation_CommandErrorIsNotParsed()
    {
        var fake = new FakeScsiTransport().When(ReadDiscInfoCdb, FakeScsiTransport.Response.Check(0x02, 0x3A, 0x00));
        MmcCommands.ReadDiscInformation(fake).Error.Should().BeOfType<MmcError.CommandError>();
    }

    [Fact]
    public void TrackInformation_AndTruncated()
    {
        var fake = new FakeScsiTransport().WhenFixture([0x52, 0x01, 0, 0, 0, 0xFF, 0, 0, 36, 0], "read-track-information.bin");
        var t = MmcCommands.ReadTrackInformation(fake, 0xFF).Value;
        t.Should().Be(new TrackInformation(1, 1, 0, true, 0, 0, 359849, 359849));

        MmcParsers.ParseTrackInformation(Fixture("read-track-information.bin").AsSpan(0, 27))
            .Error.Should().BeOfType<MmcError.ParseError>();
    }

    [Fact]
    public void BufferCapacity_AndTruncated()
    {
        var fake = new FakeScsiTransport().WhenFixture([0x5C, 0, 0, 0, 0, 0, 0, 0, 12, 0], "read-buffer-capacity.bin");
        MmcCommands.ReadBufferCapacity(fake).Value.Should().Be(new BufferCapacity(0x200000, 0x1F0000));
        MmcParsers.ParseBufferCapacity(Fixture("read-buffer-capacity.bin").AsSpan(0, 11))
            .Error.Should().BeOfType<MmcError.ParseError>();
    }

    [Fact]
    public void WriteParametersPage_IsParsed_KeepsPageBytes()
    {
        var fake = new FakeScsiTransport().WhenFixture(ModeSense05Cdb, "mode-sense-05.bin");
        var page = MmcCommands.ModeSense10WriteParameters(fake).Value;
        page.WriteType.Should().Be(WriteType.SessionAtOnce);
        page.BufferUnderrunFree.Should().BeTrue();
        page.TestWrite.Should().BeFalse();
        page.TrackMode.Should().Be(0);
        page.Page.Should().HaveCount(52);
        page.Page[0].Should().Be(0x05);

        MmcParsers.ParseWriteParametersPage(Fixture("mode-sense-05.bin").AsSpan(0, 20))
            .Error.Should().BeOfType<MmcError.ParseError>();
        MmcParsers.ParseWriteParametersPage(Fixture("mode-sense-2a-write.bin"))
            .Error.Should().BeOfType<MmcError.ParseError>("page 0x2A is not page 0x05");
    }

    [Fact]
    public void Page2AWrite_ReadsWriteBitsAndSpeedDescriptors()
    {
        var data = MmcParsers.ParseModePage2AWrite(Fixture("mode-sense-2a-write.bin")).Value;
        data.CdRWrite.Should().BeTrue();
        data.CdRwWrite.Should().BeTrue();
        data.TestWrite.Should().BeTrue();
        data.WriteSpeedsKBps.Should().Equal(8467, 5645, 4234, 2822);
        data.MaxWriteSpeedKBps.Should().Be(8467);
        data.CurrentWriteSpeedKBps.Should().Be(7056);

        // Descriptors cut off by a short allocation are ignored; the header bits are still read.
        MmcParsers.ParseModePage2AWrite(Fixture("mode-sense-2a-write.bin").AsSpan(0, 44)).Value.WriteSpeedsKBps.Should().Equal(8467);
        MmcParsers.ParseModePage2AWrite(Fixture("mode-sense-2a-write.bin").AsSpan(0, 11))
            .Error.Should().BeOfType<MmcError.ParseError>();
    }

    [Fact]
    public void AtipCapacity_BlankCdR()
    {
        AtipParser.TryParseCapacity(Fixture("read-atip-blank-cdr.bin"), out var leadOut, out var rw).Should().BeTrue();
        leadOut.Should().Be(359849);
        rw.Should().BeFalse();
        AtipParser.TryParseCapacity(Fixture("read-atip-blank-cdr.bin").AsSpan(0, 14), out _, out _).Should().BeFalse();
    }
}

/// <summary>WriteCapabilitiesProbe on the Fake_Transport (v2 B1, task 1.4).</summary>
public class WriteCapabilitiesProbeTests
{
    private static FakeScsiTransport WriterWithBlankDisc() => new FakeScsiTransport()
        .WhenFixture(WriteQueriesTests.GetCdMasteringCdb, "get-configuration-cd-mastering.bin")
        .WhenFixture(WriteQueriesTests.ModeSense2AWriteCdb, "mode-sense-2a-write.bin")
        .WhenFixture(WriteQueriesTests.ModeSense05Cdb, "mode-sense-05.bin")
        .When(WriteQueriesTests.TestUnitReadyCdb, FakeScsiTransport.Response.Good([]))
        .WhenFixture(WriteQueriesTests.ReadDiscInfoCdb, "read-disc-information-blank.bin")
        .WhenFixture(WriteQueriesTests.ReadAtipCdb, "read-atip-blank-cdr.bin");

    [Fact]
    public void BlankCdR_InASaoWriter_IsReady()
    {
        var report = WriteCapabilitiesProbe.Probe(WriterWithBlankDisc());

        report.CanWriteSao.Should().BeTrue();
        report.CanTestWrite.Should().BeTrue();
        report.BufferUnderrunFree.Should().BeTrue();
        report.CanWriteCdText.Should().BeTrue();
        report.Media.Should().Be(MediaState.Blank);
        report.MaxLeadOutLba.Should().Be(359849);
        report.MediaId.Should().Be(new AtipTime(97, 26, 66));
        report.Rewritable.Should().BeFalse();
        report.WriteSpeedsX.Should().Equal(48, 32, 24, 16);
        report.ReadyForBurn.Should().BeTrue();
        report.Notes.Should().BeEmpty();

        var lines = WriteCapabilitiesProbe.Describe(report);
        lines.Should().Contain("Scrittura SAO: sì").And.Contain("Supporto: CD-R vuoto").And.Contain(l => l.StartsWith("Capacità: 79:59:74"));
    }

    [Fact]
    public void NoDisc_IsReported_WithoutReadingDiscInformation()
    {
        var fake = new FakeScsiTransport()
            .WhenFixture(WriteQueriesTests.GetCdMasteringCdb, "get-configuration-cd-mastering.bin")
            .WhenFixture(WriteQueriesTests.ModeSense2AWriteCdb, "mode-sense-2a-write.bin")
            .WhenFixture(WriteQueriesTests.ModeSense05Cdb, "mode-sense-05.bin")
            .When(WriteQueriesTests.TestUnitReadyCdb, FakeScsiTransport.Response.Check(0x02, 0x3A, 0x00));

        var report = WriteCapabilitiesProbe.Probe(fake);

        report.Media.Should().Be(MediaState.NoDisc);
        report.MaxLeadOutLba.Should().BeNull();
        report.ReadyForBurn.Should().BeFalse();
        fake.Calls.Select(c => c.Cdb[0]).Should().NotContain([0x51, 0x43]);
    }

    [Fact]
    public void ReaderOnlyDrive_HasNoSao_AndNotesTheRefusals()
    {
        var fake = new FakeScsiTransport()
            .WhenFixture(WriteQueriesTests.GetCdMasteringCdb, "get-configuration.bin") // no feature 0x002E
            .When(WriteQueriesTests.ModeSense05Cdb, FakeScsiTransport.Response.Check(0x05, 0x24, 0x00))
            .When(WriteQueriesTests.TestUnitReadyCdb, FakeScsiTransport.Response.Good([]))
            .WhenFixture(WriteQueriesTests.ReadDiscInfoCdb, "read-disc-information-complete-rw.bin");

        var report = WriteCapabilitiesProbe.Probe(fake);

        report.MasteringFeatureReported.Should().BeFalse();
        report.CanWriteSao.Should().BeFalse();
        report.Media.Should().Be(MediaState.Complete);
        report.Erasable.Should().BeTrue();
        report.Notes.Should().Contain(n => n.Contains("0x002E")).And.Contain(n => n.StartsWith("Pagina 0x05"));
    }
}

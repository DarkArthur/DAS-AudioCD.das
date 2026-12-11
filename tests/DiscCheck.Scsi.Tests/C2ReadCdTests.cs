using FluentAssertions;

namespace DiscCheck.Scsi.Tests;

/// <summary>Fallback from READ CD flags 0x12 to 0x14 (OEM Lite-On DH16AFSH, fw DS2M: 0x12 refused from LBA 0).</summary>
public class C2ReadCdTests
{
    private static FakeScsiTransport.Response Good(int sectors, int size) => FakeScsiTransport.Response.Good(new byte[sectors * size]);
    private static FakeScsiTransport.Response MediumError() => FakeScsiTransport.Response.Check(0x03, 0x11, 0x05);

    [Fact]
    public void Success_with_0x12_keeps_0x12()
    {
        var t = new FakeScsiTransport().Then(Good(26, 2646));
        var reader = new C2ReadCd();

        reader.Read(t, 100, 26).IsSuccess.Should().BeTrue();

        reader.Flags.Should().Be(C2ReadCd.FlagsC2Only);
        reader.SectorSize.Should().Be(2646);
        t.Calls.Should().ContainSingle();
    }

    [Fact]
    public void Refused_0x12_accepted_0x14_switches_for_the_following_reads()
    {
        var t = new FakeScsiTransport().Then(MediumError()).Then(Good(26, 2648)).Then(Good(26, 2648));
        (uint Lba, MmcError Error)? fallback = null;
        var reader = new C2ReadCd((lba, e) => fallback = (lba, e));

        var first = reader.Read(t, 0, 26);
        var second = reader.Read(t, 26, 26);

        first.IsSuccess.Should().BeTrue();
        first.Value.Should().HaveCount(26 * 2648);
        second.IsSuccess.Should().BeTrue();
        reader.FellBack.Should().BeTrue();
        reader.SectorSize.Should().Be(2648);
        t.Calls.Select(c => c.Cdb[9]).Should().Equal([0x12, 0x14, 0x14]);
        fallback!.Value.Lba.Should().Be(0u);
    }

    [Fact]
    public void Refused_by_both_returns_the_0x12_error_and_keeps_0x12()
    {
        var t = new FakeScsiTransport().Then(MediumError()).Then(FakeScsiTransport.Response.Check(0x05, 0x24, 0x00));
        var reader = new C2ReadCd();

        var r = reader.Read(t, 0, 26);

        r.IsSuccess.Should().BeFalse();
        r.Error.Should().BeOfType<MmcError.CommandError>().Which.Sense!.Value.Asc.Should().Be(0x11);
        reader.Flags.Should().Be(C2ReadCd.FlagsC2Only);
    }

    [Fact]
    public void Transport_error_is_not_retried()
    {
        var t = new FakeScsiTransport().Then(FakeScsiTransport.Response.Failure(new TransportError.Timeout()));
        var reader = new C2ReadCd();

        reader.Read(t, 0, 26).IsSuccess.Should().BeFalse();

        t.Calls.Should().ContainSingle();
    }

    [Fact]
    public void After_fallback_a_failure_is_not_retried_again()
    {
        var t = new FakeScsiTransport().Then(MediumError()).Then(Good(26, 2648)).Then(MediumError());
        var reader = new C2ReadCd();
        reader.Read(t, 0, 26);

        reader.Read(t, 26, 26).IsSuccess.Should().BeFalse();

        t.Calls.Should().HaveCount(3);
    }
}

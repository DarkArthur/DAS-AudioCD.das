using DiscCheck.Scsi;
using FluentAssertions;

namespace DiscCheck.Scsi.Tests;

/// <summary>
/// READ CD split on adapters with a transfer limit: behind a USB bridge (64 KiB) 26 sectors with C2 pointers
/// (26 x 2646 = 68.796 bytes) were refused by Windows with error 87.
/// </summary>
public class ReadCdTransferLimitTests
{
    private const byte C2Flags = MmcCommands.ReadCdUserData | MmcCommands.ReadCdC2Pointers;
    private const int C2SectorSize = 2646;

    private static uint Lba(byte[] cdb) => (uint)(cdb[2] << 24 | cdb[3] << 16 | cdb[4] << 8 | cdb[5]);
    private static int Count(byte[] cdb) => cdb[6] << 16 | cdb[7] << 8 | cdb[8];

    /// <summary>A GOOD response per expected command, each sector filled with the low byte of its LBA.</summary>
    private static FakeScsiTransport TransportFor(uint lba, params int[] counts)
    {
        var t = new FakeScsiTransport { MaxTransferBytes = 65536 };
        uint next = lba;
        foreach (int n in counts)
        {
            var data = new byte[n * C2SectorSize];
            for (int s = 0; s < n; s++) data.AsSpan(s * C2SectorSize, C2SectorSize).Fill((byte)(next + s));
            t.Then(FakeScsiTransport.Response.Good(data));
            next += (uint)n;
        }
        return t;
    }

    [Fact]
    public void Block_over_the_limit_is_split_and_joined_in_order()
    {
        var t = TransportFor(1000, 24, 2);

        var r = MmcCommands.ReadCd(t, 1000, 26, C2Flags);

        r.IsSuccess.Should().BeTrue();
        r.Value.Should().HaveCount(26 * C2SectorSize);
        for (int s = 0; s < 26; s++)
            r.Value[s * C2SectorSize].Should().Be((byte)(1000 + s));
        t.Calls.Select(c => (Lba(c.Cdb), Count(c.Cdb))).Should().Equal((1000u, 24), (1024u, 2));
        t.Calls.Should().OnlyContain(c => Count(c.Cdb) * C2SectorSize <= 65536);
    }

    [Fact]
    public void Block_within_the_limit_is_a_single_command()
    {
        var t = TransportFor(0, 27);
        t.MaxTransferBytes = int.MaxValue;

        MmcCommands.ReadCd(t, 0, 27, C2Flags).IsSuccess.Should().BeTrue();

        t.Calls.Should().ContainSingle();
    }

    [Fact]
    public void Failure_of_a_part_ends_the_read_with_its_error()
    {
        var t = new FakeScsiTransport { MaxTransferBytes = 65536 }
            .Then(FakeScsiTransport.Response.Good(new byte[24 * C2SectorSize]))
            .Then(FakeScsiTransport.Response.Check(0x03, 0x11, 0x05));

        var r = MmcCommands.ReadCd(t, 0, 26, C2Flags);

        r.IsSuccess.Should().BeFalse();
        t.Calls.Should().HaveCount(2);
    }

    [Theory]
    [InlineData(65536u, 17u, 4096, 65536)] // ICY BOX USB bridge
    [InlineData(65536u, 0u, 4096, 65536)]  // pages not reported
    [InlineData(131072u, 17u, 4096, 65536)] // limited by the physical pages
    [InlineData(0u, 0u, 4096, int.MaxValue)] // nothing reported: no limit
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void MaxTransferFrom_combines_length_and_physical_pages(uint length, uint pages, int pageSize, int expected) =>
        WinScsiPassThrough.MaxTransferFrom(length, pages, pageSize).Should().Be(expected);
}

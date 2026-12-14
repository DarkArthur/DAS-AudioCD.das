using System.Runtime.InteropServices;
using DiscCheck.Core;
using DiscCheck.Scsi.Drives;
using DiscCheck.Verify;
using FluentAssertions;
using NSubstitute;

namespace DiscCheck.Scsi.Tests;

/// <summary>
/// Verification after a Burn_Job against the Disc_Image (v2 Requirements 7.5, 11.2, 12.1): TOC check, offset detection
/// that never guesses on silence, and the bit-perfect comparison at the detected offset.
/// </summary>
public sealed class BurnVerifierTests : IDisposable
{
    private const char Letter = 'E';
    private const int Frames = AudioExtractor.FramesPerSector;
    private const int TrackSectors = 100; // above OffsetDetector.MinTrackFrames
    private const int LeadOut = 2 * TrackSectors;
    private const int Spare = 20;         // readable sectors after the lead-out, for reads shifted by the offset

    private static readonly Toc DiscToc = new([new TocEntry(1, 0, true), new TocEntry(2, TrackSectors, true)], LeadOut);
    private static readonly DriveRecord Drive = new(1, "PLEXTOR", "PX-760A", "1.07", C2Supported: true, ReadOffset: 30, C2Reliable: true);

    private readonly string _dir = Directory.CreateTempSubdirectory("disccheck-burnverify-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    /// <summary>Image PCM from LBA 0 to the lead-out plus spare sectors; <paramref name="silentTrack1"/> zeroes track 1.</summary>
    private static short[] ImagePcm(bool silentTrack1 = false, bool silentTrack2 = false)
    {
        var pcm = VerifierTests.SyntheticPcm(LeadOut + Spare, 11);
        int t = TrackSectors * Frames * 2;
        if (silentTrack1) pcm.AsSpan(0, t).Clear();
        if (silentTrack2) pcm.AsSpan(t, t).Clear();
        pcm.AsSpan(LeadOut * Frames * 2).Clear();
        return pcm;
    }

    /// <summary>What a drive reads: <c>disc[i] == image[i + k]</c>, zero where the image has no sample.</summary>
    private static short[] Shift(short[] image, int k)
    {
        var disc = new short[image.Length];
        for (int i = 0; i < disc.Length / 2; i++)
        {
            int j = i + k;
            if (j < 0 || j >= image.Length / 2) continue;
            disc[2 * i] = image[2 * j];
            disc[2 * i + 1] = image[2 * j + 1];
        }
        return disc;
    }

    private DiscImageReference WriteImage(short[] pcm)
    {
        string path = Path.Combine(_dir, "disc.img");
        File.WriteAllBytes(path, MemoryMarshal.AsBytes(pcm.AsSpan(0, LeadOut * Frames * 2)).ToArray());
        return new DiscImageReference(path, 0, [0, TrackSectors], LeadOut);
    }

    private static BurnVerifier MakeVerifier(short[] disc)
    {
        var factory = Substitute.For<IScsiTransportFactory>();
        factory.Open(Letter).Returns(_ => new VerifierTests.SyntheticDiscTransport(disc));
        var verifier = new Verifier(factory, new SourceReader(Substitute.For<IFlacDecoder>()), Serilog.Core.Logger.None);
        return new BurnVerifier(factory, verifier, Serilog.Core.Logger.None);
    }

    private static BurnVerifyResult Run(BurnVerifier verifier, DiscImageReference image, Toc? toc = null, CancellationToken ct = default) =>
        verifier.Run(Letter, Drive, toc ?? DiscToc, image, "Progetto di prova", 1, null, null, ct);

    [Fact]
    public void Run_DiscEqualToTheImage_IsIdenticalAndDerivesTheWriteOffset()
    {
        var image = ImagePcm();

        var result = Run(MakeVerifier(Shift(image, 0)), WriteImage(image));

        result.Report.Status.Should().Be(VerifyStatus.Completed);
        result.Report.IsDiscIdentical.Should().BeTrue();
        result.CombinedOffset.Should().Be(0);
        result.WriteOffset.Should().Be(-30, "combined = read + write, and the read offset of the drive is +30");
    }

    [Theory]
    [InlineData(48)]
    [InlineData(-6)]
    public void Run_ShiftedDisc_FindsTheOffsetAndIsIdentical(int k)
    {
        var image = ImagePcm();

        var result = Run(MakeVerifier(Shift(image, k)), WriteImage(image));

        result.CombinedOffset.Should().Be(k);
        result.Report.IsDiscIdentical.Should().BeTrue();
    }

    [Fact]
    public void Run_SilentFirstTrack_TakesTheOffsetFromTheNextTrack()
    {
        var image = ImagePcm(silentTrack1: true);

        var result = Run(MakeVerifier(Shift(image, 12)), WriteImage(image));

        result.CombinedOffset.Should().Be(12);
        result.Report.IsDiscIdentical.Should().BeTrue();
    }

    [Fact]
    public void Run_NoTrackGivesAUniqueOffset_IsAnErrorNotADifference()
    {
        var image = ImagePcm(silentTrack1: true, silentTrack2: true);

        var result = Run(MakeVerifier(Shift(image, 0)), WriteImage(image));

        result.Report.Status.Should().Be(VerifyStatus.Error);
        result.Report.Result.Should().Be(VerificationResult.Error, "an unaligned comparison is not proof of a defect");
        result.CombinedOffset.Should().BeNull();
        result.Report.Message.Should().Contain("Offset non rilevabile");
    }

    [Fact]
    public void Run_OneDifferentSample_IsDifferent()
    {
        var image = ImagePcm();
        var disc = Shift(image, 0);
        disc[(TrackSectors + 70) * Frames * 2 + 3] ^= 0x0100; // outside the central block of track 2

        var result = Run(MakeVerifier(disc), WriteImage(image));

        result.Report.Result.Should().Be(VerificationResult.Different);
        result.Report.Tracks[0].Identical.Should().BeTrue();
        result.Report.Tracks[1].DifferentSamples.Should().Be(1);
    }

    [Fact]
    public void Run_TocNotTheLayout_IsDifferentWithoutReadingTheDisc()
    {
        var image = ImagePcm();
        var toc = new Toc([new TocEntry(1, 0, true), new TocEntry(2, TrackSectors + 1, true)], LeadOut);

        var result = Run(MakeVerifier(Shift(image, 0)), WriteImage(image), toc);

        result.Report.Result.Should().Be(VerificationResult.Different);
        result.TocDifference.Should().Contain("Traccia 2").And.Contain($"LBA {TrackSectors + 1}");
    }

    [Fact]
    public void Run_Cancelled_IsCancelled()
    {
        var image = ImagePcm();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var result = Run(MakeVerifier(Shift(image, 0)), WriteImage(image), ct: cts.Token);

        result.Report.Status.Should().Be(VerifyStatus.Cancelled);
        result.Report.Result.Should().BeNull();
    }

    [Fact]
    public void DiscImageReference_SlicesTracksAtTheirStartLbas()
    {
        var image = ImagePcm();
        var reference = WriteImage(image);
        int t = TrackSectors * Frames * 2;

        reference.TrackCount().Should().Be(2);
        reference.TrackFrames().Should().Equal(TrackSectors * Frames, TrackSectors * Frames);
        reference.ReadTrack(1).Should().Equal(image[t..(2 * t)]);
        reference.TocDifference(DiscToc).Should().BeNull();
        reference.TocDifference(DiscToc with { LeadOutLba = LeadOut + 1 }).Should().Contain("Lead-out");
    }

    [Fact]
    public void DiscImageReference_MissingFile_IsASourceFileError()
    {
        var reference = new DiscImageReference(Path.Combine(_dir, "nope.img"), 0, [0], 10);

        var act = () => reference.ReadTrack(0);

        act.Should().Throw<SourceFileException>().Where(e => e.Reason == SourceFileFailure.Unreadable);
    }
}

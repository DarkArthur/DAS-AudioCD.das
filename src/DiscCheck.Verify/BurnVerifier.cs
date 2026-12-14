using DiscCheck.Core;
using DiscCheck.Scsi.Drives;
using Serilog;

namespace DiscCheck.Verify;

/// <summary>
/// Outcome of the verification after a Burn_Job. <see cref="CombinedOffset"/> is the offset found between the disc and the
/// Disc_Image (read offset of the reading drive plus write offset of the burner); <see cref="WriteOffset"/> is derived from
/// it when the read offset is known (v2 Requirement 11.2), and is informative until the Write_Offset is compensated (B4).
/// </summary>
public sealed record BurnVerifyResult(VerifyReport Report, string? TocDifference, int? CombinedOffset, int? WriteOffset);

/// <summary>
/// Bit-perfect verification of a disc just burned against its Disc_Image (v2 Requirements 7.5, 12.1, design decision 4):
/// the TOC read must be the TOC of the layout, the offset is detected on the first track against the image (the write
/// offset of the burner is not known before B4), then <see cref="Verifier"/> compares every track at that offset.
/// </summary>
public sealed class BurnVerifier(IScsiTransportFactory transports, Verifier verifier, ILogger? log = null)
{
    private readonly ILogger _log = log ?? Log.Logger;

    /// <summary>Runs synchronously (call it from a background thread). Device and image errors are values.</summary>
    public BurnVerifyResult Run(char driveLetter, DriveRecord drive, Toc toc, DiscImageReference image, string description,
                                int maxRereads, IProgress<VerifyProgress>? progress, Action<string>? step, CancellationToken ct)
    {
        if (image.TocDifference(toc) is { } difference)
        {
            _log.Warning("Verifica dopo la masterizzazione: TOC diversa dal layout: {Difference}", difference);
            var report = new VerifyReport(VerifyStatus.Completed, VerificationResult.Different, 0, [],
                $"La TOC del disco non è quella del progetto: {difference}");
            return new BurnVerifyResult(report, difference, null, null);
        }

        int combined;
        try
        {
            step?.Invoke("Rilevamento dell'offset sul disco scritto…");
            if (DetectOffset(driveLetter, drive, toc, image, ct) is not int found)
            {
                // Not a proven defect: the comparison could not be aligned, so the outcome stays "Da controllare".
                var report = new VerifyReport(VerifyStatus.Error, VerificationResult.Error, 0, [],
                    "Offset non rilevabile in modo univoco su nessuna traccia (audio assente o ripetitivo al centro delle tracce, o disco diverso dall'immagine).");
                return new BurnVerifyResult(report, null, null, null);
            }
            combined = found;
        }
        catch (OperationCanceledException)
        {
            return new BurnVerifyResult(new VerifyReport(VerifyStatus.Cancelled, null, 0, [], "Verifica annullata."), null, null, null);
        }
        catch (Exception e) when (e is ReadCdException or SourceFileException)
        {
            return new BurnVerifyResult(new VerifyReport(VerifyStatus.Error, VerificationResult.Error, 0, [], e.Message), null, null, null);
        }

        int? write = drive.ReadOffset is int read ? combined - read : null;
        _log.Information("Verifica dopo la masterizzazione: offset combinato {Combined}, di scrittura {Write}", combined, write);
        step?.Invoke("Verifica bit-perfect in corso…");
        var options = new VerifyOptions(driveLetter, drive, toc, description, combined, maxRereads, image);
        return new BurnVerifyResult(verifier.Run(options, progress, ct), null, combined, write);
    }

    /// <summary>
    /// The offset that aligns a track of the disc with the image, from the first track where exactly one offset matches;
    /// a track whose central second is silent or repetitive matches many offsets and is skipped. Null when no track
    /// gives a unique match.
    /// </summary>
    private int? DetectOffset(char driveLetter, DriveRecord drive, Toc toc, DiscImageReference image, CancellationToken ct)
    {
        using var transport = transports.Open(driveLetter);
        var extractor = new AudioExtractor(transport, _log);
        var options = new ExtractOptions(false, 0, drive.CacheKb, toc.LeadOutLba); // plain reads: C2 is not needed to align
        var audio = toc.Tracks.Select((t, i) => (Entry: t, Index: i)).Where(x => x.Entry.IsAudio).ToList();
        for (int n = 0; n < audio.Count; n++)
        {
            ct.ThrowIfCancellationRequested();
            var (entry, index) = audio[n];
            var track = extractor.ExtractTrack(entry.TrackNo, entry.StartLba, toc.TrackSectors(index), options, null, ct);
            var matches = OffsetDetector.FindAll(image.ReadTrack(n), track.Pcm);
            if (matches.Count == 1) return matches[0];
            _log.Information("Offset sulla traccia {Track}: {Count} corrispondenze, provo la traccia successiva", entry.TrackNo, matches.Count);
        }
        return null;
    }
}

namespace DiscCheck.Core.Burning;

/// <summary>Overall outcome of a real Burn_Job (v2 Requirement 12.3): Pronto, Da controllare, Scartare.</summary>
public enum BurnOutcome { Ready, Review, Discard }

/// <summary>State of a Burn_Job as archived (v2 Requirement 12.2).</summary>
public enum BurnJobStatus { Completed, Failed, Cancelled }

/// <summary>Row of <c>burn_jobs</c> (v2 Requirement 12.2, 16.1). <see cref="Id"/> is 0 before the first save.</summary>
public sealed record BurnJobRecord(
    long Id,
    string ProjectHash,
    string? ProjectName,
    long DriveId,
    string? MediaId,
    string? Manufacturer,
    int WriteSpeedKBps,
    bool TestWrite,
    DateTimeOffset StartedAt,
    DateTimeOffset? EndedAt,
    BurnJobStatus Status,
    string? Error,
    long? VerificationId,
    long? ScanId,
    BurnOutcome? Outcome);

/// <summary>Display helpers of a Burn_Job.</summary>
public static class BurnJobFormat
{
    /// <summary>1x of CD audio writing: 75 sectors of 2.352 bytes per second.</summary>
    public const double KBpsPerX = 176.4;

    public static double SpeedX(int kBps) => Math.Round(kBps / KBpsPerX, 1);

    /// <summary>
    /// The tracks whose audio comes from converted files, with the original formats (v2 Requirement 21.12), for example
    /// "2 (da 96.000 Hz, 24 bit, 2 canali)"; empty when no file was converted.
    /// </summary>
    public static IReadOnlyList<string> ConvertedTracks(BurnProject project) =>
        project.Tracks
            .Select((t, i) => (No: i + 1, Formats: t.Segments.Select(s => s.Source.ConvertedFrom?.Format).OfType<string>().Distinct().ToList()))
            .Where(x => x.Formats.Count > 0)
            .Select(x => $"{x.No} (da {string.Join(" + ", x.Formats)})")
            .ToList();
}

/// <summary>Row of <c>burn_tracks</c>: the layout actually written (v2 Requirement 16.1).</summary>
public sealed record BurnTrackRecord(int TrackNo, int StartLba, int LengthFrames, IReadOnlyList<int> IndexLbas, string? Isrc, TrackFlags Flags)
{
    public bool Equals(BurnTrackRecord? other) =>
        other is not null && TrackNo == other.TrackNo && StartLba == other.StartLba && LengthFrames == other.LengthFrames
        && IndexLbas.SequenceEqual(other.IndexLbas) && Isrc == other.Isrc && Flags == other.Flags;

    public override int GetHashCode() => HashCode.Combine(TrackNo, StartLba, LengthFrames, IndexLbas.Count, Isrc, Flags);
}

public interface IBurnRepository
{
    /// <summary>Saves the Burn_Job and its tracks in one transaction; on failure nothing is left behind.</summary>
    long Save(BurnJobRecord job, IReadOnlyList<BurnTrackRecord> tracks);

    /// <summary>Records what happened after the write: verification, scan and overall outcome.</summary>
    void UpdateResult(long id, long? verificationId, long? scanId, BurnOutcome? outcome);

    BurnJobRecord? Get(long id);
    IReadOnlyList<BurnTrackRecord> GetTracks(long burnJobId);

    /// <summary>All Burn_Jobs, most recent first.</summary>
    IReadOnlyList<BurnJobRecord> List();
}

/// <summary>Outcome and the reasons behind it, in Italian for the user.</summary>
public sealed record BurnOutcomeAssessment(BurnOutcome Outcome, IReadOnlyList<string> Reasons);

/// <summary>
/// Overall outcome of a real Burn_Job (v2 Requirement 12.3, Property 11). Pure. "Pronto" needs a successful write, a
/// bit-perfect verification and a scan verdict OK. "Scartare" when the write failed, the verification found different
/// samples or the verdict is KO. Everything else, including a verification or scan that ended in error or was not run,
/// is "Da controllare": a disc is never declared ready without proof.
/// </summary>
public static class BurnOutcomeEvaluator
{
    public static BurnOutcomeAssessment Evaluate(bool writeSucceeded, VerificationResult? verification, Verdict? scanVerdict)
    {
        var discard = new List<string>();
        var review = new List<string>();

        if (!writeSucceeded) discard.Add("La scrittura non è terminata correttamente.");

        switch (verification)
        {
            case VerificationResult.Different: discard.Add("La verifica ha trovato campioni diversi dalla Sorgente."); break;
            case VerificationResult.Error: review.Add("La verifica non si è conclusa: il disco non è stato confrontato con la Sorgente."); break;
            case null: review.Add("La verifica bit-perfect non è stata eseguita."); break;
        }

        switch (scanVerdict)
        {
            case Verdict.KO: discard.Add("La scansione di qualità ha dato esito KO."); break;
            case Verdict.WARN: review.Add("La scansione di qualità ha dato esito WARN."); break;
            case null: review.Add("La scansione di qualità non è stata eseguita."); break;
        }

        if (discard.Count > 0) return new(BurnOutcome.Discard, discard);
        if (review.Count > 0) return new(BurnOutcome.Review, review);
        return new(BurnOutcome.Ready, ["Scrittura riuscita, verifica identica alla Sorgente e scansione OK."]);
    }

    public static string Label(BurnOutcome outcome) => outcome switch
    {
        BurnOutcome.Ready => "Pronto",
        BurnOutcome.Review => "Da controllare",
        _ => "Scartare",
    };
}

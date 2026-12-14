using System.Globalization;

namespace DiscCheck.Core.Burning;

/// <summary>What is known of a Sorgente file: its length and format, or why it cannot be used.</summary>
public sealed record SourceInfo(string Path, long Samples, PcmFormat? Format, string? Error = null)
{
    public bool IsCdAudio => Error is null && Format is { IsCdAudio: true };
}

public enum IssueSeverity { Error, Warning }

/// <summary>An outcome of the validation: severity, track (if any), violated rule and observed value (v2 Requirement 5.1).</summary>
public sealed record ValidationIssue(IssueSeverity Severity, int? Track, string RuleId, string Message);

/// <summary>Validation outcome. <see cref="Layout"/> is null when the project is structurally invalid and cannot be placed.</summary>
public sealed record ValidationResult(IReadOnlyList<ValidationIssue> Issues, TrackLayout? Layout)
{
    public bool HasErrors => Issues.Any(i => i.Severity == IssueSeverity.Error);
    public IEnumerable<ValidationIssue> Errors => Issues.Where(i => i.Severity == IssueSeverity.Error);
    public IEnumerable<ValidationIssue> Warnings => Issues.Where(i => i.Severity == IssueSeverity.Warning);
}

/// <summary>
/// Red Book compliance of a <see cref="BurnProject"/> and of its <see cref="TrackLayout"/> (v2 Requirement 5).
/// Pure: file lengths and formats come in as <see cref="SourceInfo"/>. Rule identifiers are those of the design.
/// </summary>
public static class RedBookValidator
{
    public const string RuleNoTracks = "RB-TRK-NONE";
    public const string RuleSource = "RB-SRC";
    public const string RuleFormat = "RB-FMT";
    public const string RuleSegment = "RB-SEG";
    public const string RuleMaxTracks = "RB-TRK-MAX";
    public const string RuleMinTrack = "RB-TRK-MIN";
    public const string RulePregap1 = "RB-PREGAP1";
    public const string RuleIndex = "RB-IDX";
    public const string RuleIsrc = "RB-ISRC";
    public const string RuleMcn = "RB-MCN";
    public const string RuleCapacity = "RB-CAP";
    public const string RuleCdText = "RB-CDTEXT";
    public const string RuleAlignment = "RB-ALIGN";
    public const string RuleIsrcDuplicate = "RB-ISRC-DUP";
    public const string Rule74Minutes = "RB-74MIN";
    public const string RuleHtoa = "RB-HTOA";
    public const string RuleEmphasis = "RB-EMPH";

    /// <summary>Warning: a converted Sorgente file had samples limited to full scale (v2 Requirement 21.7).</summary>
    public const string RuleClipped = "RB-CLIP";

    /// <param name="sources">Sorgente files by path (case-insensitive lookup is the caller's choice of dictionary).</param>
    /// <param name="maxLeadOutLba">Last possible start of the lead-out of the inserted medium (ATIP), or null if unknown.</param>
    public static ValidationResult Validate(BurnProject project, IReadOnlyDictionary<string, SourceInfo> sources, int? maxLeadOutLba)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(sources);
        var issues = new List<ValidationIssue>();
        bool structural = CheckStructure(project, sources, issues);
        CheckCodesAndText(project, issues);
        if (!structural)
            return new ValidationResult(issues, null);

        var layout = TrackLayoutPlanner.Plan(project, path => sources[path].Samples);
        CheckLayout(project, layout, maxLeadOutLba, issues);
        return new ValidationResult(issues, layout);
    }

    /// <summary>Checks that make the project placeable; returns false if the layout cannot be computed.</summary>
    private static bool CheckStructure(BurnProject project, IReadOnlyDictionary<string, SourceInfo> sources, List<ValidationIssue> issues)
    {
        int before = issues.Count;
        if (project.Tracks.Count == 0)
            issues.Add(Error(null, RuleNoTracks, "Il progetto non contiene tracce."));
        if (project.Tracks.Count > RedBook.MaxTracks)
            issues.Add(Error(null, RuleMaxTracks, $"Al massimo {RedBook.MaxTracks} tracce: il progetto ne contiene {project.Tracks.Count}."));

        var reportedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < project.Tracks.Count; i++)
        {
            int no = i + 1;
            var track = project.Tracks[i];
            if (track.Segments.Count == 0)
            {
                issues.Add(Error(no, RuleSegment, "La traccia non ha audio."));
                continue;
            }

            long audio = 0;
            bool segmentsOk = true;
            foreach (var s in track.Segments)
            {
                if (!sources.TryGetValue(s.Source.Path, out var info) || info.Error is not null)
                {
                    if (reportedFiles.Add(s.Source.Path))
                        issues.Add(Error(no, RuleSource, $"{s.Source.Path}: {info?.Error ?? "file non disponibile"}."));
                    segmentsOk = false;
                    continue;
                }
                if (!info.IsCdAudio)
                {
                    if (reportedFiles.Add(s.Source.Path))
                        issues.Add(Error(no, RuleFormat, $"{s.Source.Path}: richiesti 44.100 Hz, 16 bit, stereo; trovato {Describe(info.Format)}. {ConversionHint(info.Format)}"));
                    segmentsOk = false;
                    continue;
                }
                long end = s.EndSample ?? info.Samples;
                if (s.StartSample < 0 || end > info.Samples || end <= s.StartSample)
                {
                    issues.Add(Error(no, RuleSegment, $"{s.Source.Path}: intervallo {s.StartSample}-{end} fuori dal file ({info.Samples} campioni)."));
                    segmentsOk = false;
                    continue;
                }
                audio += end - s.StartSample;
            }

            if (track.SilencePregapFrames < 0 || track.SilencePostgapFrames < 0)
                issues.Add(Error(no, RuleSegment, "Pause negative non ammesse."));
            if (!segmentsOk) continue;

            if (track.Index1OffsetSamples < 0 || track.Index1OffsetSamples >= audio)
                issues.Add(Error(no, RuleSegment, $"L'indice 1 ({track.Index1OffsetSamples} campioni) è fuori dall'audio della traccia ({audio} campioni)."));

            if (1 + track.ExtraIndexSamples.Count > RedBook.MaxIndex)
                issues.Add(Error(no, RuleIndex, $"Al massimo {RedBook.MaxIndex} indici: la traccia ne ha {1 + track.ExtraIndexSamples.Count}."));
            long previous = 0;
            foreach (long offset in track.ExtraIndexSamples)
            {
                if (offset <= previous || track.Index1OffsetSamples + offset >= audio)
                {
                    issues.Add(Error(no, RuleIndex, "Gli indici devono essere crescenti e cadere dentro l'audio della traccia."));
                    break;
                }
                previous = offset;
            }
        }

        return issues.Count == before;
    }

    private static void CheckCodesAndText(BurnProject project, List<ValidationIssue> issues)
    {
        if (project.Mcn is { } mcn && !MediaCatalogNumber.IsValid(mcn))
            issues.Add(Error(null, RuleMcn, $"Codice UPC/EAN non valido: \"{mcn}\" (13 cifre con cifra di controllo corretta)."));
        CheckText(null, project.DiscText, issues);

        var seenIsrc = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < project.Tracks.Count; i++)
        {
            int no = i + 1;
            var t = project.Tracks[i];
            if (t.Isrc is { } isrc)
            {
                if (!IsrcCode.TryNormalize(isrc, out var normalized))
                    issues.Add(Error(no, RuleIsrc, $"ISRC non valido: \"{isrc}\" (formato CC-XXX-AA-NNNNN)."));
                else if (seenIsrc.TryGetValue(normalized, out int first))
                    issues.Add(Warning(no, RuleIsrcDuplicate, $"ISRC {normalized} già usato dalla traccia {first}."));
                else
                    seenIsrc[normalized] = no;
            }
            if (t.Flags.HasFlag(TrackFlags.PreEmphasis))
                issues.Add(Warning(no, RuleEmphasis, "Pre-enfasi attiva: il lettore applicherà la de-enfasi."));
            foreach (var c in t.Segments.Select(s => s.Source).DistinctBy(s => s.Path, StringComparer.OrdinalIgnoreCase)
                                .Where(s => s.ConvertedFrom is { ClippedSamples: > 0 }))
                issues.Add(Warning(no, RuleClipped,
                    $"{Path.GetFileName(c.Path)}: la conversione ha limitato al fondo scala {c.ConvertedFrom!.ClippedSamples} campioni (picchi tra un campione e l'altro). Il guadagno non è stato cambiato."));
            CheckText(no, t.Text, issues);
        }
    }

    private static void CheckText(int? track, CdTextFields? text, List<ValidationIssue> issues)
    {
        if (text is null) return;
        foreach (var (field, value) in text.NonEmpty())
        {
            int bad = value.AsSpan().IndexOfAnyExceptInRange('\u0000', 'ÿ');
            if (bad >= 0)
                issues.Add(Error(track, RuleCdText,
                    $"CD-Text, campo {field}: il carattere '{value[bad]}' non è rappresentabile in ISO 8859-1."));
        }
    }

    private static void CheckLayout(BurnProject project, TrackLayout layout, int? maxLeadOutLba, List<ValidationIssue> issues)
    {
        var first = layout.Tracks[0];
        if (first.StartLba < 0)
            issues.Add(Error(1, RulePregap1,
                $"Il pregap della traccia 1 deve durare almeno {RedBook.Track1PregapFrames} frame (2 s): dura {first.StartLba + RedBook.Track1PregapFrames} frame."));
        if (project.Tracks[0].Index1OffsetSamples > 0)
            issues.Add(Warning(1, RuleHtoa, $"Audio nascosto prima della traccia 1 (HTOA): {Seconds(project.Tracks[0].Index1OffsetSamples)}."));

        foreach (var t in layout.Tracks)
        {
            if (t.LengthFrames < RedBook.MinTrackFrames)
                issues.Add(Error(t.Number, RuleMinTrack, $"Ogni traccia deve durare almeno 4 s: dura {t.LengthFrames} frame ({t.LengthFrames / 75.0:0.00} s)."));
            if (t.AlignmentShiftSamples != 0)
                issues.Add(Warning(t.Number, RuleAlignment,
                    $"L'inizio della traccia non cade su un confine di frame: l'indice 1 è anticipato di {t.AlignmentShiftSamples} campioni, l'audio non cambia."));
        }

        if (maxLeadOutLba is { } max && layout.LeadOutLba > max)
            issues.Add(Error(null, RuleCapacity,
                $"Il progetto ({Msf(layout.LeadOutLba)}) supera la capacità del supporto ({Msf(max)}). La scrittura oltre la capacità non è ammessa."));
        if (layout.LeadOutLba > RedBook.Frames74Minutes)
            issues.Add(Warning(null, Rule74Minutes, $"Durata totale {Msf(layout.LeadOutLba)}: oltre 74 minuti alcuni lettori e stamperie possono avere problemi."));
    }

    private static string Describe(PcmFormat? f) =>
        f is { } x ? $"{x.SampleRate} Hz, {x.BitsPerSample} bit{(x.IsFloat ? " in virgola mobile" : "")}, {x.Channels} canali" : "formato sconosciuto";

    /// <summary>Whether the file can be converted to 16 bit / 44.1 kHz stereo (v2 Requirement 21.1), as a sentence.</summary>
    public static string ConversionHint(PcmFormat? format) =>
        format is { } f && ConversionPlan.For(ToSourceFormat(f), out _) is not null
            ? "Puoi convertirlo in 16 bit / 44.100 Hz stereo con «Converti…»."
            : "Questo formato non può essere convertito: usa un file FLAC o WAV PCM tra 32.000 e 192.000 Hz.";

    public static SourceFormat ToSourceFormat(PcmFormat f) => new(f.SampleRate, f.Channels, f.BitsPerSample, f.IsFloat);

    /// <summary>The source can be converted (RB-FMT with a conversion plan, v2 Requirement 21.1).</summary>
    public static bool CanConvert(SourceInfo info) =>
        info.Error is null && info.Format is { IsCdAudio: false } f && ConversionPlan.For(ToSourceFormat(f), out _) is not null;

    private static string Seconds(long samples) =>
        (samples / 44100.0).ToString("0.000", CultureInfo.GetCultureInfo("it-IT")) + " s";

    /// <summary>Duration of <paramref name="lba"/> frames from LBA 0 as mm:ss:ff.</summary>
    public static string Msf(int lba)
    {
        int f = Math.Max(0, lba);
        return $"{f / (60 * 75):00}:{f / 75 % 60:00}:{f % 75:00}";
    }

    private static ValidationIssue Error(int? track, string rule, string message) => new(IssueSeverity.Error, track, rule, message);
    private static ValidationIssue Warning(int? track, string rule, string message) => new(IssueSeverity.Warning, track, rule, message);
}

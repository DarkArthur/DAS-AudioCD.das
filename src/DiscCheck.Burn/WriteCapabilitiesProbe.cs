using DiscCheck.Core;
using DiscCheck.Scsi;
using DiscCheck.Scsi.Drives;

namespace DiscCheck.Burn;

/// <summary>Medium in the drive as seen by the write probe.</summary>
public enum MediaState { NoDisc, Blank, Appendable, Complete, Unknown }

/// <summary>
/// What a drive can write and what is in it (v2 Requirement 3). Every field is optional: a command the drive refuses
/// leaves its part null and adds a line to <see cref="Notes"/>.
/// </summary>
public sealed record DriveWriteReport(
    CdMasteringCapabilities? Mastering,
    bool MasteringFeatureReported,
    ModePage2AWriteData? Page2A,
    WriteParametersPage? WriteParameters,
    MediaState Media,
    bool? Erasable,
    int? MaxLeadOutLba,
    AtipTime? MediaId,
    bool? Rewritable,
    IReadOnlyList<string> Notes)
{
    /// <summary>SAO (Disc-At-Once) writing of CD-R: required by the Burn_Job (D8).</summary>
    public bool CanWriteSao => Mastering is { Sao: true } && Page2A is not { CdRWrite: false };

    public bool CanTestWrite => Mastering is { TestWrite: true } || Page2A is { TestWrite: true };

    public bool BufferUnderrunFree => Mastering is { BufferUnderrunFree: true };

    /// <summary>R-W subcode in SAO: needed to write CD-Text in the lead-in.</summary>
    public bool CanWriteCdText => Mastering is { Sao: true, RwSubcode: true };

    /// <summary>Write speeds in "x" (176.4 kB/s rounded as in page 0x2A), fastest first.</summary>
    public IReadOnlyList<int> WriteSpeedsX =>
        Page2A?.WriteSpeedsKBps.Select(k => (int)Math.Round(k / 176.4)).Where(x => x > 0).Distinct().ToList() ?? [];

    /// <summary>A blank disc ready for a SAO Burn_Job.</summary>
    public bool ReadyForBurn => CanWriteSao && Media == MediaState.Blank;
}

/// <summary>
/// Reads the write capabilities of a drive and the state of the medium with read-only commands (v2 Requirement 3):
/// GET CONFIGURATION 0x002E, MODE SENSE 0x2A and 0x05, READ DISC INFORMATION, READ TOC format 4 (ATIP).
/// </summary>
public static class WriteCapabilitiesProbe
{
    public static DriveWriteReport Probe(IScsiTransport transport, AtipTable? atipTable = null)
    {
        ArgumentNullException.ThrowIfNull(transport);
        var notes = new List<string>();

        CdMasteringCapabilities? mastering = null;
        bool reported = false;
        var feature = MmcCommands.GetCdMasteringFeature(transport);
        if (feature.TryGetValue(out var caps))
        {
            mastering = caps;
            reported = caps is not null;
            if (caps is null) notes.Add("Il drive non dichiara la funzione CD Mastering (0x002E): nessuna scrittura SAO.");
        }
        else
        {
            notes.Add($"GET CONFIGURATION 0x002E: {ScsiErrorMessages.Describe(feature.Error!)}");
        }

        ModePage2AWriteData? page2A = null;
        var p2a = MmcCommands.ModeSense10Page2AWrite(transport);
        if (p2a.TryGetValue(out var p2aValue)) page2A = p2aValue;
        else notes.Add($"Pagina 0x2A: {ScsiErrorMessages.Describe(p2a.Error!)}");

        WriteParametersPage? writeParameters = null;
        var p05 = MmcCommands.ModeSense10WriteParameters(transport);
        if (p05.TryGetValue(out var p05Value)) writeParameters = p05Value;
        else notes.Add($"Pagina 0x05: {ScsiErrorMessages.Describe(p05.Error!)}");

        var media = MediaState.Unknown;
        bool? erasable = null;
        int? maxLeadOut = null;
        var ready = MmcCommands.TestUnitReady(transport);
        if (!ready.IsSuccess && ready.Error is MmcError.CommandError { Sense: var sense } && ScsiErrorMessages.IsNoDisc(sense))
        {
            media = MediaState.NoDisc;
        }
        else
        {
            var info = MmcCommands.ReadDiscInformation(transport);
            if (info.TryGetValue(out var disc))
            {
                media = disc.Status switch
                {
                    RecordingStatus.Blank => MediaState.Blank,
                    RecordingStatus.Appendable => MediaState.Appendable,
                    RecordingStatus.Complete => MediaState.Complete,
                    _ => MediaState.Unknown,
                };
                erasable = disc.Erasable;
                if (disc.Status == RecordingStatus.Blank) maxLeadOut = disc.LastPossibleLeadOutLba;
            }
            else if (info.Error is MmcError.CommandError { Sense: var s2 } && ScsiErrorMessages.IsNoDisc(s2))
            {
                media = MediaState.NoDisc;
            }
            else
            {
                notes.Add($"READ DISC INFORMATION: {ScsiErrorMessages.Describe(info.Error!)}");
            }
        }

        AtipTime? mediaId = null;
        bool? rewritable = null;
        if (media is not MediaState.NoDisc)
        {
            var atip = MmcCommands.ReadToc(transport, 4);
            if (atip.TryGetValue(out var atipData))
            {
                if (AtipParser.TryParse(atipData, out var time, out _)) mediaId = time;
                if (AtipParser.TryParseCapacity(atipData, out var leadOut, out var rw))
                {
                    rewritable = rw;
                    if (media == MediaState.Blank) maxLeadOut ??= leadOut;
                }
            }
            else if (media == MediaState.Blank)
            {
                notes.Add($"ATIP: {ScsiErrorMessages.Describe(atip.Error!)}");
            }
        }

        if (mediaId is not null && atipTable is not null)
            notes.Add($"Supporto: {atipTable.Lookup(mediaId)} (ATIP {mediaId}).");

        return new DriveWriteReport(mastering, reported, page2A, writeParameters, media, erasable, maxLeadOut, mediaId, rewritable, notes);
    }

    /// <summary>Italian summary lines for the Masterizza view.</summary>
    public static IReadOnlyList<string> Describe(DriveWriteReport r)
    {
        static string YesNo(bool v) => v ? "sì" : "no";
        var lines = new List<string>
        {
            $"Scrittura SAO: {YesNo(r.CanWriteSao)}",
            $"Test_Write (simulazione): {YesNo(r.CanTestWrite)}",
            $"Protezione buffer underrun: {YesNo(r.BufferUnderrunFree)}",
            $"CD-Text (sottocanale R-W in SAO): {YesNo(r.CanWriteCdText)}",
            r.WriteSpeedsX.Count > 0 ? $"Velocità di scrittura: {string.Join(", ", r.WriteSpeedsX.Select(x => $"{x}x"))}" : "Velocità di scrittura: non dichiarate",
            "Supporto: " + r.Media switch
            {
                MediaState.NoDisc => "nessun disco",
                MediaState.Blank => r.Rewritable == true ? "CD-RW vuoto" : "CD-R vuoto",
                MediaState.Appendable => "sessione aperta (non utilizzabile in SAO)",
                MediaState.Complete => r.Erasable == true ? "CD-RW già scritto (da cancellare)" : "disco già scritto",
                _ => "stato sconosciuto",
            },
        };
        if (r.MaxLeadOutLba is { } leadOut)
            lines.Add($"Capacità: {RedBookCapacity(leadOut)}");
        lines.AddRange(r.Notes);
        return lines;
    }

    private static string RedBookCapacity(int leadOutLba)
    {
        int frames = leadOutLba + 150; // absolute time of the lead-out start, as in the ATIP
        return $"{frames / 4500:00}:{frames / 75 % 60:00}:{frames % 75:00} (lead-out ATIP, {leadOutLba} settori audio)";
    }
}

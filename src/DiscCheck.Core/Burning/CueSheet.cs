using System.Globalization;
using System.Text;

namespace DiscCheck.Core.Burning;

/// <summary>Raised for a CUE sheet that cannot be turned into a project; the message names the line.</summary>
public sealed class CueSheetException(string message) : Exception(message);

/// <summary>An INDEX of a CUE track: number and position in CD frames from the start of <see cref="File"/>.</summary>
public sealed record CueIndex(int Number, string File, long Frames);

public sealed record CueTrack(
    int Number,
    IReadOnlyList<CueIndex> Indexes,
    int PregapFrames,
    int PostgapFrames,
    string? Isrc,
    TrackFlags Flags,
    CdTextFields? Text);

public sealed record CueSheetDocument(string? Catalog, CdTextFields? DiscText, IReadOnlyList<string> Files, IReadOnlyList<CueTrack> Tracks);

/// <summary>
/// CUE sheet import (v2 Requirement 3). <see cref="Parse"/> is pure; <see cref="ToProject"/> needs the length of each
/// referenced file in stereo samples. Only TRACK nn AUDIO is accepted.
/// </summary>
public static class CueSheet
{
    /// <summary>Decodes a CUE file: UTF-8 (with or without BOM) when valid, otherwise Latin-1.</summary>
    public static string Decode(byte[] bytes)
    {
        try
        {
            return new UTF8Encoding(false, true).GetString(bytes).TrimStart('﻿');
        }
        catch (DecoderFallbackException)
        {
            return Encoding.Latin1.GetString(bytes);
        }
    }

    public static CueSheetDocument Parse(string text)
    {
        string? catalog = null;
        var discText = new CdTextFields();
        var files = new List<string>();
        var tracks = new List<CueTrack>();
        string? currentFile = null;
        TrackBuilder? track = null;
        var lineNumber = 0;

        foreach (var rawLine in text.Split('\n'))
        {
            lineNumber++;
            var tokens = Tokenize(rawLine.Trim());
            if (tokens.Count == 0) continue;
            var keyword = tokens[0].ToUpperInvariant();
            string Arg(int i) => i < tokens.Count ? tokens[i] : throw Error(lineNumber, $"argomento mancante per {keyword}");

            switch (keyword)
            {
                case "REM":
                    break;
                case "CATALOG":
                    catalog = Arg(1);
                    break;
                case "FILE":
                    currentFile = Arg(1);
                    files.Add(currentFile);
                    break;
                case "TRACK":
                    if (currentFile is null) throw Error(lineNumber, "TRACK prima di FILE");
                    if (!Arg(2).Equals("AUDIO", StringComparison.OrdinalIgnoreCase))
                        throw Error(lineNumber, $"traccia di tipo {tokens[2]} non supportata: solo AUDIO");
                    if (track is not null) tracks.Add(track.Build());
                    track = new TrackBuilder(ParseInt(Arg(1), lineNumber));
                    break;
                case "INDEX":
                    if (track is null || currentFile is null) throw Error(lineNumber, "INDEX fuori da una traccia");
                    track.Indexes.Add(new CueIndex(ParseInt(Arg(1), lineNumber), currentFile, ParseMsf(Arg(2), lineNumber)));
                    break;
                case "PREGAP":
                    RequireTrack(track, lineNumber, keyword).Pregap = (int)ParseMsf(Arg(1), lineNumber);
                    break;
                case "POSTGAP":
                    RequireTrack(track, lineNumber, keyword).Postgap = (int)ParseMsf(Arg(1), lineNumber);
                    break;
                case "ISRC":
                    RequireTrack(track, lineNumber, keyword).Isrc = Arg(1);
                    break;
                case "FLAGS":
                    var t = RequireTrack(track, lineNumber, keyword);
                    foreach (var flag in tokens.Skip(1))
                    {
                        switch (flag.ToUpperInvariant())
                        {
                            case "PRE": t.Flags |= TrackFlags.PreEmphasis; break;
                            case "DCP": t.Flags |= TrackFlags.CopyPermitted; break;
                        }
                    }
                    break;
                case "TITLE" or "PERFORMER" or "SONGWRITER":
                    var value = Arg(1);
                    if (track is null) discText = WithField(discText, keyword, value);
                    else track.Text = WithField(track.Text, keyword, value);
                    break;
            }
        }
        if (track is not null) tracks.Add(track.Build());
        if (tracks.Count == 0) throw new CueSheetException("Il CUE sheet non contiene tracce audio.");

        return new CueSheetDocument(catalog, IsEmpty(discText) ? null : discText, files, tracks);
    }

    /// <summary>
    /// Builds the project. Track n audio starts at its first INDEX (00 if present, otherwise 01) and ends where track n+1
    /// audio starts, possibly in a later file. Track 1 always gets the 150-frame pregap of silence plus its PREGAP.
    /// </summary>
    /// <param name="resolvePath">Maps a FILE name of the CUE to the full path of the Sorgente.</param>
    /// <param name="samplesOf">Length in stereo samples of a resolved path.</param>
    public static BurnProject ToProject(CueSheetDocument cue, Func<string, string> resolvePath, Func<string, long> samplesOf)
    {
        var files = cue.Files.Distinct().ToList();
        var fileIndex = files.Select((f, i) => (f, i)).ToDictionary(x => x.f, x => x.i);
        var resolved = files.Select(resolvePath).ToList();
        var lengths = resolved.Select(samplesOf).ToList();

        // Audio start of each track as (file index, sample).
        var starts = new List<(int File, long Sample, long Index1Offset)>();
        foreach (var t in cue.Tracks)
        {
            var index1 = t.Indexes.FirstOrDefault(i => i.Number == 1)
                         ?? throw new CueSheetException($"La traccia {t.Number} non ha INDEX 01.");
            var first = t.Indexes.OrderBy(i => fileIndex[i.File]).ThenBy(i => i.Frames).First();
            var startFile = fileIndex[first.File];
            var startSample = first.Frames * RedBook.SamplesPerFrame;
            var index1File = fileIndex[index1.File];
            var offset = SamplesBetween(startFile, startSample, index1File, index1.Frames * RedBook.SamplesPerFrame, lengths);
            starts.Add((startFile, startSample, offset));
        }

        var tracks = new List<TrackSpec>();
        for (var n = 0; n < cue.Tracks.Count; n++)
        {
            var t = cue.Tracks[n];
            var (file, sample, offset) = starts[n];
            var (endFile, endSample) = n + 1 < starts.Count ? (starts[n + 1].File, starts[n + 1].Sample) : (files.Count - 1, lengths[^1]);
            var segments = new List<SourceSegment>();
            for (var f = file; f <= endFile; f++)
            {
                var from = f == file ? sample : 0;
                var to = f == endFile ? endSample : lengths[f];
                if (to > from)
                    segments.Add(new SourceSegment(new SourceRef(resolved[f], null), from, to == lengths[f] ? null : to));
            }

            var index1 = t.Indexes.First(i => i.Number == 1);
            var extra = t.Indexes.Where(i => i.Number > 1).OrderBy(i => i.Number)
                         .Select(i => SamplesBetween(fileIndex[index1.File], index1.Frames * RedBook.SamplesPerFrame,
                                                     fileIndex[i.File], i.Frames * RedBook.SamplesPerFrame, lengths))
                         .ToList();

            tracks.Add(new TrackSpec
            {
                Segments = segments,
                SilencePregapFrames = (n == 0 ? RedBook.Track1PregapFrames : 0) + t.PregapFrames,
                Index1OffsetSamples = offset,
                ExtraIndexSamples = extra,
                SilencePostgapFrames = t.PostgapFrames,
                Isrc = t.Isrc is null ? null : IsrcCode.TryNormalize(t.Isrc, out var isrc) ? isrc : t.Isrc,
                Flags = t.Flags,
                Text = t.Text,
            });
        }

        return new BurnProject
        {
            Mcn = cue.Catalog is null ? null : MediaCatalogNumber.TryNormalize(cue.Catalog, out var mcn) ? mcn : cue.Catalog,
            DiscText = cue.DiscText,
            Name = cue.DiscText?.Title,
            Tracks = tracks,
        };
    }

    private static long SamplesBetween(int fromFile, long fromSample, int toFile, long toSample, IReadOnlyList<long> lengths)
    {
        long total = 0;
        for (var f = fromFile; f < toFile; f++) total += lengths[f];
        return total - fromSample + toSample;
    }

    private static TrackBuilder RequireTrack(TrackBuilder? track, int line, string keyword) =>
        track ?? throw Error(line, $"{keyword} fuori da una traccia");

    private static CueSheetException Error(int line, string message) => new($"CUE riga {line}: {message}.");

    private static int ParseInt(string s, int line) =>
        int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var v) ? v : throw Error(line, $"numero non valido '{s}'");

    /// <summary>mm:ss:ff to frames.</summary>
    public static long ParseMsf(string s, int line = 0)
    {
        var parts = s.Split(':');
        if (parts.Length == 3
            && int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var m)
            && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var sec) && sec < 60
            && int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var f) && f < RedBook.FramesPerSecond)
            return ((long)m * 60 + sec) * RedBook.FramesPerSecond + f;
        throw Error(line, $"posizione mm:ss:ff non valida '{s}'");
    }

    private static List<string> Tokenize(string line)
    {
        var tokens = new List<string>();
        var i = 0;
        while (i < line.Length)
        {
            if (char.IsWhiteSpace(line[i])) { i++; continue; }
            if (line[i] == '"')
            {
                var end = line.IndexOf('"', i + 1);
                if (end < 0) end = line.Length;
                tokens.Add(line[(i + 1)..end]);
                i = end + 1;
            }
            else
            {
                var start = i;
                while (i < line.Length && !char.IsWhiteSpace(line[i])) i++;
                tokens.Add(line[start..i]);
            }
        }
        return tokens;
    }

    private static CdTextFields WithField(CdTextFields? text, string keyword, string value)
    {
        text ??= new CdTextFields();
        return keyword switch
        {
            "TITLE" => text with { Title = value },
            "PERFORMER" => text with { Performer = value },
            _ => text with { Songwriter = value },
        };
    }

    private static bool IsEmpty(CdTextFields t) => !t.NonEmpty().Any();

    private sealed class TrackBuilder(int number)
    {
        public List<CueIndex> Indexes { get; } = [];
        public int Pregap { get; set; }
        public int Postgap { get; set; }
        public string? Isrc { get; set; }
        public TrackFlags Flags { get; set; }
        public CdTextFields? Text { get; set; }

        public CueTrack Build() => new(number, Indexes, Pregap, Postgap, Isrc, Flags, Text);
    }
}

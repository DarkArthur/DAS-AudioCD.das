using DiscCheck.Core.Burning;

namespace DiscCheck.Core.Tests.Burning;

/// <summary>Random but reproducible Burn_Projects for the property tests (seeded <see cref="Random"/>).</summary>
internal static class BurnTestData
{
    public const int MinTrackAudioFrames = RedBook.MinTrackFrames + 1;

    public static string RandomIsrc(Random rnd)
    {
        const string letters = "ABCDEFGHIJKLMNOPQRSTUVWXYZ";
        const string alnum = letters + "0123456789";
        var c = new char[12];
        for (int i = 0; i < 12; i++)
            c[i] = i < 2 ? letters[rnd.Next(26)] : i < 5 ? alnum[rnd.Next(36)] : (char)('0' + rnd.Next(10));
        return new string(c);
    }

    public static string RandomMcn(Random rnd)
    {
        var digits = new char[12];
        for (int i = 0; i < 12; i++) digits[i] = (char)('0' + rnd.Next(10));
        return new string(digits) + MediaCatalogNumber.CheckDigit(digits);
    }

    public static string RandomLatin1(Random rnd, int maxLength = 20)
    {
        int n = rnd.Next(1, maxLength);
        var c = new char[n];
        for (int i = 0; i < n; i++)
        {
            int r = rnd.Next(0x20, 0x100);
            c[i] = r is >= 0x7F and < 0xA0 ? 'x' : (char)r;
        }
        return new string(c);
    }

    /// <summary>
    /// A project that respects the Red Book: 1-30 tracks of at least 301 frames after INDEX 01, track 1 pregap of 150+
    /// frames, increasing indexes, valid codes, Latin-1 text, well under 74 minutes. Sources are WAV paths with lengths.
    /// </summary>
    public static (BurnProject Project, Dictionary<string, SourceInfo> Sources) ValidProject(int seed, bool allowExtras = true)
    {
        var rnd = new Random(seed);
        int count = rnd.Next(1, 31);
        var sources = new Dictionary<string, SourceInfo>(StringComparer.OrdinalIgnoreCase);
        var tracks = new List<TrackSpec>();
        for (int i = 0; i < count; i++)
        {
            long index1Offset = allowExtras && rnd.Next(4) == 0 ? rnd.Next(0, 6000) : 0;
            long audio = (long)MinTrackAudioFrames * RedBook.SamplesPerFrame + index1Offset + rnd.Next(0, 200_000);

            // One or two files per track; a segment may start inside its file.
            var segments = new List<SourceSegment>();
            int parts = rnd.Next(1, 3);
            long remaining = audio;
            for (int p = 0; p < parts; p++)
            {
                long len = p == parts - 1 ? remaining : remaining / 2;
                remaining -= len;
                long start = rnd.Next(0, 3) == 0 ? rnd.Next(1, 5000) : 0;
                long tail = rnd.Next(0, 2) == 0 ? rnd.Next(1, 5000) : 0;
                var path = $@"C:\src\{seed}\t{i:00}-{p}.wav";
                sources[path] = new SourceInfo(path, start + len + tail, PcmFormat.CdAudio);
                segments.Add(new SourceSegment(new SourceRef(path, null), start, tail == 0 ? null : start + len));
            }

            var extras = new List<long>();
            if (allowExtras)
            {
                long at = 0;
                for (int k = rnd.Next(0, 4); k > 0; k--)
                {
                    at += rnd.Next(1, 20_000);
                    if (index1Offset + at < audio) extras.Add(at);
                }
            }

            tracks.Add(new TrackSpec
            {
                Segments = segments,
                SilencePregapFrames = (i == 0 ? RedBook.Track1PregapFrames : 0) + rnd.Next(0, 300),
                Index1OffsetSamples = index1Offset,
                ExtraIndexSamples = extras,
                SilencePostgapFrames = rnd.Next(0, 4) == 0 ? rnd.Next(0, 150) : 0,
                Isrc = rnd.Next(2) == 0 ? RandomIsrc(rnd) : null,
                Flags = rnd.Next(4) == 0 ? TrackFlags.CopyPermitted : TrackFlags.None,
                Text = rnd.Next(2) == 0 ? new CdTextFields(RandomLatin1(rnd), RandomLatin1(rnd)) : null,
            });
        }

        var project = new BurnProject
        {
            Name = RandomLatin1(rnd),
            Mcn = rnd.Next(2) == 0 ? RandomMcn(rnd) : null,
            DiscText = new CdTextFields(Title: RandomLatin1(rnd)),
            Tracks = tracks,
        };
        return (project, sources);
    }
}

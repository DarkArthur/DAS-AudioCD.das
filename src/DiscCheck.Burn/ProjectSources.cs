using System.Security.Cryptography;
using DiscCheck.Core;
using DiscCheck.Core.Burning;

namespace DiscCheck.Burn;

/// <summary>
/// Reads Sorgente files for a <see cref="BurnProject"/>: format, length and SHA-256 (v2 Requirements 2 and 4.7).
/// FLAC goes through <see cref="IFlacDecoder"/>, WAV through <see cref="WavReader"/>, as in the v1 verification.
/// </summary>
public sealed class SourceProbe(IFlacDecoder flac)
{
    public static readonly IReadOnlyList<string> AudioExtensions = [".flac", ".wav"];

    /// <summary>Opens a Sorgente file as decoded PCM.</summary>
    /// <exception cref="SourceFileException">Missing, unreadable, not decodable or unsupported file.</exception>
    public PcmStream Open(string path)
    {
        if (!File.Exists(path))
            throw new SourceFileException(path, SourceFileFailure.Unreadable, "file inesistente");

        return Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".flac" => flac.Decode(path),
            ".wav" => WavReader.Open(path),
            _ => throw new SourceFileException(path, SourceFileFailure.UnsupportedFormat, "estensione non supportata"),
        };
    }

    /// <summary>Opens a Sorgente file of any format of v2 Requirement 21.1 as normalized PCM, for the conversion.</summary>
    /// <exception cref="SourceFileException">Missing, unreadable, not decodable or unsupported file.</exception>
    public SourcePcmStream OpenSource(string path)
    {
        if (!File.Exists(path))
            throw new SourceFileException(path, SourceFileFailure.Unreadable, "file inesistente");

        return Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".flac" => flac.DecodeSource(path),
            ".wav" => WavReader.OpenSource(path),
            _ => throw new SourceFileException(path, SourceFileFailure.UnsupportedFormat, "estensione non supportata"),
        };
    }

    /// <summary>
    /// Length and format of <paramref name="path"/>; a file that cannot be used yields <see cref="SourceInfo.Error"/>. A file
    /// that is not 16 bit / 44.1 kHz stereo but can be decoded keeps its real format, so that the validator reports RB-FMT
    /// and the conversion can be offered (v2 Requirement 21.1); its length is then the length after the conversion.
    /// </summary>
    public SourceInfo Inspect(string path)
    {
        try
        {
            using PcmStream stream = Open(path);
            return new SourceInfo(path, stream.TotalFrames, stream.Format);
        }
        catch (SourceFileException e) when (e.Reason == SourceFileFailure.UnsupportedFormat && SourceAudioExtension(path))
        {
            try
            {
                using var source = OpenSource(path);
                var format = source.Format;
                long samples = format.SampleRate > 0 ? PcmConverter.OutputFrames(source.TotalFrames, format.SampleRate) : 0;
                return new SourceInfo(path, samples, format);
            }
            catch (SourceFileException)
            {
                return new SourceInfo(path, 0, null, e.Message);
            }
        }
        catch (SourceFileException e)
        {
            return new SourceInfo(path, 0, null, e.Message);
        }
    }

    private static bool SourceAudioExtension(string path) =>
        AudioExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    /// <summary>Inspects every distinct file of <paramref name="project"/>.</summary>
    public IReadOnlyDictionary<string, SourceInfo> InspectAll(BurnProject project)
    {
        var result = new Dictionary<string, SourceInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var source in project.SourceFiles())
            result[source.Path] = Inspect(source.Path);
        return result;
    }

    /// <summary>SHA-256 of the file bytes, lowercase hex.</summary>
    public static string Sha256(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    /// <summary>The project with the SHA-256 of every Sorgente file recorded.</summary>
    public static BurnProject WithHashes(BurnProject project)
    {
        var hashes = project.SourceFiles()
            .Where(s => File.Exists(s.Path))
            .ToDictionary(s => s.Path, s => Sha256(s.Path), StringComparer.OrdinalIgnoreCase);
        return project with
        {
            Tracks = project.Tracks.Select(t => t with
            {
                Segments = t.Segments.Select(s => s with
                {
                    Source = s.Source with { Sha256 = hashes.TryGetValue(s.Source.Path, out var h) ? h : s.Source.Sha256 },
                }).ToList(),
            }).ToList(),
        };
    }

    /// <summary>Files whose content no longer matches the SHA-256 recorded in the project, or that are missing (v2 Requirement 4.7).</summary>
    public static IReadOnlyList<string> ChangedFiles(BurnProject project) =>
        project.SourceFiles()
            .Where(s => s.Sha256 is not null && (!File.Exists(s.Path) || !string.Equals(Sha256(s.Path), s.Sha256, StringComparison.OrdinalIgnoreCase)))
            .Select(s => s.Path)
            .ToList();
}

/// <summary>Creates a <see cref="BurnProject"/> from a folder of FLAC/WAV files or from a CUE sheet (v2 Requirement 2).</summary>
public sealed class ProjectImporter(SourceProbe probe)
{
    /// <summary>
    /// One track per file, in ascending alphabetical order of the file names (as the v1 verification); 2 seconds of
    /// silence before track 1, no pause between the others.
    /// </summary>
    public BurnProject FromFolder(string folder)
    {
        var files = Directory.EnumerateFiles(folder)
            .Where(f => SourceProbe.AudioExtensions.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase))
            .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(f => f, StringComparer.Ordinal)
            .ToList();

        var empty = new BurnProject { Name = Path.GetFileName(Path.TrimEndingDirectorySeparator(folder)) };
        var project = BurnProjectEditing.Insert(empty, 0, files.Select(f => BurnProjectEditing.TrackFor(new SourceRef(f, null))).ToList()).Project;
        return SourceProbe.WithHashes(project);
    }

    /// <summary>
    /// Tracks for files added to a project (v2 Requirement 20.1-20.2): supported files in ascending alphabetical order of
    /// their names, each with its SHA-256; files that are missing, unreadable or of an unsupported format are returned
    /// apart with the reason and are not added.
    /// </summary>
    public (IReadOnlyList<TrackSpec> Tracks, IReadOnlyList<SourceInfo> Sources, IReadOnlyList<(string Path, string Reason)> Rejected) TracksFor(IEnumerable<string> paths)
    {
        var tracks = new List<TrackSpec>();
        var sources = new List<SourceInfo>();
        var rejected = new List<(string, string)>();
        foreach (var path in paths.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase)
                                  .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase).ThenBy(p => p, StringComparer.Ordinal))
        {
            if (!SourceProbe.AudioExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase))
            {
                rejected.Add((path, "estensione non supportata (solo FLAC e WAV)"));
                continue;
            }
            var info = probe.Inspect(path);
            if (info.Error is not null)
            {
                rejected.Add((path, info.Error));
                continue;
            }
            string hash;
            try
            {
                hash = SourceProbe.Sha256(path);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                rejected.Add((path, e.Message));
                continue;
            }
            tracks.Add(BurnProjectEditing.TrackFor(new SourceRef(path, hash)));
            sources.Add(info);
        }
        return (tracks, sources, rejected);
    }

    /// <exception cref="CueSheetException">The CUE sheet is malformed or references a file that cannot be read.</exception>
    public BurnProject FromCue(string cuePath)
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(cuePath)) ?? string.Empty;
        var document = CueSheet.Parse(CueSheet.Decode(File.ReadAllBytes(cuePath)));
        var project = CueSheet.ToProject(document, name => Path.GetFullPath(Path.Combine(folder, name)), path =>
        {
            var info = probe.Inspect(path);
            return info.Error is null ? info.Samples : throw new CueSheetException(info.Error);
        });
        if (string.IsNullOrEmpty(project.Name)) project = project with { Name = Path.GetFileNameWithoutExtension(cuePath) };
        return SourceProbe.WithHashes(project);
    }
}

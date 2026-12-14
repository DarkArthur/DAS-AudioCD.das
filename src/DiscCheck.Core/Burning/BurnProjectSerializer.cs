using System.Text.Json;
using System.Text.Json.Serialization;

namespace DiscCheck.Core.Burning;

/// <summary>Raised when a project file cannot be read: malformed JSON or a schema version newer than this build.</summary>
public sealed class BurnProjectFormatException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Versioned JSON of a <see cref="BurnProject"/> (<c>*.dcburn.json</c>, v2 Requirement 4.7). With a base directory, Sorgente
/// paths under it are stored relative to it, so a project folder can be moved as a whole.
/// </summary>
public static class BurnProjectSerializer
{
    public const string FileExtension = ".dcburn.json";

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    public static string Serialize(BurnProject project, string? baseDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        var dto = new ProjectDto(project.SchemaVersion, project.Name, project.Mcn, project.DiscText,
            project.Tracks.Select(t => new TrackDto(
                t.Segments.Select(s => new SegmentDto(ToStored(s.Source.Path, baseDirectory), s.Source.Sha256, s.StartSample, s.EndSample,
                    s.Source.ConvertedFrom is { } c ? c with { Path = ToStored(c.Path, baseDirectory) } : null)).ToList(),
                t.SilencePregapFrames, t.Index1OffsetSamples, t.ExtraIndexSamples.ToList(), t.SilencePostgapFrames,
                t.Isrc, t.Flags, t.Text)).ToList());
        return JsonSerializer.Serialize(dto, Options);
    }

    /// <summary>
    /// SHA-256 (lowercase hex) of the project serialized with absolute paths: the identity of a Burn_Project in
    /// <c>burn_jobs</c> (v2 Requirement 12.2). The Sorgente files are part of it through their SHA-256.
    /// </summary>
    public static string Hash(BurnProject project) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Serialize(project))));

    /// <exception cref="BurnProjectFormatException">Malformed document or unsupported schema version.</exception>
    public static BurnProject Deserialize(string json, string? baseDirectory = null)
    {
        ProjectDto? dto;
        try
        {
            dto = JsonSerializer.Deserialize<ProjectDto>(json, Options);
        }
        catch (JsonException e)
        {
            throw new BurnProjectFormatException($"File di progetto non valido: {e.Message}", e);
        }
        if (dto is null) throw new BurnProjectFormatException("File di progetto vuoto.");
        if (dto.SchemaVersion is < 1 or > BurnProject.CurrentSchemaVersion)
            throw new BurnProjectFormatException(
                $"Versione del file di progetto {dto.SchemaVersion} non supportata (massima {BurnProject.CurrentSchemaVersion}).");

        return new BurnProject
        {
            Name = dto.Name,
            Mcn = dto.Mcn,
            DiscText = dto.DiscText,
            Tracks = (dto.Tracks ?? []).Select(t => new TrackSpec
            {
                Segments = (t.Segments ?? []).Select(s =>
                    new SourceSegment(new SourceRef(ToFull(s.Path, baseDirectory), s.Sha256,
                        s.ConvertedFrom is { } c ? c with { Path = ToFull(c.Path, baseDirectory) } : null), s.StartSample, s.EndSample)).ToList(),
                SilencePregapFrames = t.SilencePregapFrames,
                Index1OffsetSamples = t.Index1OffsetSamples,
                ExtraIndexSamples = t.ExtraIndexSamples ?? [],
                SilencePostgapFrames = t.SilencePostgapFrames,
                Isrc = t.Isrc,
                Flags = t.Flags,
                Text = t.Text,
            }).ToList(),
        };
    }

    private static string ToStored(string path, string? baseDirectory)
    {
        if (baseDirectory is null || !Path.IsPathFullyQualified(path)) return path;
        var relative = Path.GetRelativePath(baseDirectory, path);
        return Path.IsPathFullyQualified(relative) || relative.StartsWith("..", StringComparison.Ordinal) ? path : relative;
    }

    private static string ToFull(string path, string? baseDirectory) =>
        baseDirectory is null || Path.IsPathFullyQualified(path) ? path : Path.GetFullPath(Path.Combine(baseDirectory, path));

    private sealed record SegmentDto(string Path, string? Sha256, long StartSample, long? EndSample, SourceConversion? ConvertedFrom = null);

    private sealed record TrackDto(List<SegmentDto>? Segments, int SilencePregapFrames, long Index1OffsetSamples,
                                   List<long>? ExtraIndexSamples, int SilencePostgapFrames, string? Isrc, TrackFlags Flags, CdTextFields? Text);

    private sealed record ProjectDto(int SchemaVersion, string? Name, string? Mcn, CdTextFields? DiscText, List<TrackDto>? Tracks);
}

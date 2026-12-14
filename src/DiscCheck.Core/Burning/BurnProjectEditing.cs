namespace DiscCheck.Core.Burning;

/// <summary>
/// Outcome of an edit of the track list: the new project and whether the pause before the new track 1 was raised to
/// <see cref="RedBook.Track1PregapFrames"/> (v2 Requirement 20.4), so that the App can tell the user.
/// </summary>
public sealed record TrackListEdit(BurnProject Project, bool Track1PauseRaised);

/// <summary>
/// Edits of the track list of a <see cref="BurnProject"/> (v2 Requirement 20): insertion, removal and move. Pure: the
/// project is immutable and every operation returns a modified copy. Each track keeps all its values (pause, indexes,
/// ISRC, flags, CD-Text) wherever it moves; the only adjustment is the pause before track 1, raised to 2 seconds when
/// shorter.
/// </summary>
public static class BurnProjectEditing
{
    /// <summary>A track that plays the whole of <paramref name="source"/>, without a pause, titled after the file name.</summary>
    public static TrackSpec TrackFor(SourceRef source) => new()
    {
        Segments = [new SourceSegment(source)],
        Text = new CdTextFields(Title: Path.GetFileNameWithoutExtension(source.Path)),
    };

    /// <summary>Inserts <paramref name="tracks"/>, in their order, so that the first of them gets index <paramref name="position"/>.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="position"/> is not between 0 and the number of tracks.</exception>
    public static TrackListEdit Insert(BurnProject project, int position, IReadOnlyList<TrackSpec> tracks)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(position);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(position, project.Tracks.Count);
        var list = project.Tracks.ToList();
        list.InsertRange(position, tracks);
        return Normalize(project, list);
    }

    /// <summary>Removes the tracks at <paramref name="indexes"/> (duplicates are ignored); the others keep their order.</summary>
    /// <exception cref="ArgumentOutOfRangeException">An index is outside the track list.</exception>
    public static TrackListEdit Remove(BurnProject project, IEnumerable<int> indexes)
    {
        var remove = indexes.ToHashSet();
        foreach (int i in remove)
        {
            if (i < 0 || i >= project.Tracks.Count)
                throw new ArgumentOutOfRangeException(nameof(indexes), i, "Traccia inesistente.");
        }
        return Normalize(project, project.Tracks.Where((_, i) => !remove.Contains(i)).ToList());
    }

    /// <summary>Moves the track at <paramref name="from"/> so that it ends up at index <paramref name="to"/>.</summary>
    /// <exception cref="ArgumentOutOfRangeException">An index is outside the track list.</exception>
    public static TrackListEdit Move(BurnProject project, int from, int to)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(from);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(from, project.Tracks.Count);
        ArgumentOutOfRangeException.ThrowIfNegative(to);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(to, project.Tracks.Count);
        var list = project.Tracks.ToList();
        var track = list[from];
        list.RemoveAt(from);
        list.Insert(to, track);
        return Normalize(project, list);
    }

    /// <summary>
    /// Replaces the Sorgente file <paramref name="path"/> with <paramref name="replacement"/> in every segment that uses it
    /// (v2 Requirement 21.3): sample positions are kept, because the positions of a convertible file are already counted at
    /// 44.100 Hz. Paths are compared without case, like the file system.
    /// </summary>
    public static BurnProject ReplaceSource(BurnProject project, string path, SourceRef replacement) =>
        project with
        {
            Tracks = project.Tracks.Select(t => t.Segments.Any(s => SamePath(s.Source.Path, path))
                ? t with { Segments = t.Segments.Select(s => SamePath(s.Source.Path, path) ? s with { Source = replacement } : s).ToList() }
                : t).ToList(),
        };

    private static bool SamePath(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static TrackListEdit Normalize(BurnProject project, List<TrackSpec> tracks)
    {
        bool raised = false;
        if (tracks.Count > 0 && tracks[0].SilencePregapFrames < RedBook.Track1PregapFrames)
        {
            tracks[0] = tracks[0] with { SilencePregapFrames = RedBook.Track1PregapFrames };
            raised = true;
        }
        return new TrackListEdit(project with { Tracks = tracks }, raised);
    }
}

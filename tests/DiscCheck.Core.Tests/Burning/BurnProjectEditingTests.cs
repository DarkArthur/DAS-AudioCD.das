using DiscCheck.Core.Burning;
using FluentAssertions;
using FsCheck.Xunit;

namespace DiscCheck.Core.Tests.Burning;

public class BurnProjectEditingTests
{
    /// <summary>Equal to <paramref name="original"/>, or equal except for a pause raised to 150 frames (Requirement 20.4).</summary>
    private static bool SameOrPauseRaised(TrackSpec actual, TrackSpec original) =>
        actual.Equals(original)
        || (original.SilencePregapFrames < RedBook.Track1PregapFrames
            && actual.SilencePregapFrames == RedBook.Track1PregapFrames
            && (actual with { SilencePregapFrames = original.SilencePregapFrames }).Equals(original));

    // Feature: disccheck-burn, Property 16: Modifica dell'elenco delle tracce
    // **Validates: Requirements 20.4, 20.6**
    [Property(MaxTest = 100)]
    public bool MoveAndMoveBack_RestoresTheProject_RemoveKeepsTheOthers(int seed)
    {
        var (project, _) = BurnTestData.ValidProject(seed);
        var rnd = new Random(seed);
        int n = project.Tracks.Count;
        int i = rnd.Next(n), j = rnd.Next(n), k = rnd.Next(n);

        var moved = BurnProjectEditing.Move(project, i, j).Project;
        var back = BurnProjectEditing.Move(moved, j, i).Project;
        var removed = BurnProjectEditing.Remove(project, [k]).Project;
        var expectedAfterRemove = project.Tracks.Where((_, x) => x != k).ToList();

        return back.Tracks.Count == n
            && back.Tracks.Zip(project.Tracks).All(p => SameOrPauseRaised(p.First, p.Second))
            && back with { Tracks = project.Tracks } == project
            && removed.Tracks.Count == n - 1
            && removed.Tracks.Zip(expectedAfterRemove).All(p => SameOrPauseRaised(p.First, p.Second))
            && new[] { moved, back, removed }.All(p => p.Tracks.Count == 0 || p.Tracks[0].SilencePregapFrames >= RedBook.Track1PregapFrames);
    }

    private static TrackSpec Track(string name, int pause = 0) =>
        BurnProjectEditing.TrackFor(new SourceRef($@"C:\a\{name}.wav", null)) with { SilencePregapFrames = pause };

    [Fact]
    public void Insert_IntoAnEmptyProject_GivesTrack1ItsTwoSeconds()
    {
        var edit = BurnProjectEditing.Insert(new BurnProject(), 0, [Track("a"), Track("b")]);

        edit.Track1PauseRaised.Should().BeTrue();
        edit.Project.Tracks.Select(t => t.Text!.Title).Should().Equal("a", "b");
        edit.Project.Tracks.Select(t => t.SilencePregapFrames).Should().Equal(150, 0);
    }

    [Fact]
    public void Move_ToTheTop_RaisesOnlyTheNewTrack1_AndKeepsTheOldPause()
    {
        var project = BurnProjectEditing.Insert(new BurnProject(), 0, [Track("a", 150), Track("b", 30), Track("c")]).Project;

        var edit = BurnProjectEditing.Move(project, 2, 0);

        edit.Track1PauseRaised.Should().BeTrue();
        edit.Project.Tracks.Select(t => t.Text!.Title).Should().Equal("c", "a", "b");
        edit.Project.Tracks.Select(t => t.SilencePregapFrames).Should().Equal(150, 150, 30);
    }

    [Fact]
    public void Move_BelowTheTop_ChangesNoValue()
    {
        var project = BurnProjectEditing.Insert(new BurnProject(), 0, [Track("a", 150), Track("b", 30), Track("c")]).Project;

        var edit = BurnProjectEditing.Move(project, 1, 2);

        edit.Track1PauseRaised.Should().BeFalse();
        edit.Project.Tracks.Should().Equal(project.Tracks[0], project.Tracks[2], project.Tracks[1]);
    }

    [Fact]
    public void Remove_SeveralTracks_IgnoresDuplicates()
    {
        var project = BurnProjectEditing.Insert(new BurnProject(), 0, [Track("a", 150), Track("b"), Track("c")]).Project;

        var edit = BurnProjectEditing.Remove(project, [0, 2, 0]);

        edit.Project.Tracks.Select(t => t.Text!.Title).Should().Equal("b");
        edit.Track1PauseRaised.Should().BeTrue();
    }

    [Fact]
    public void OutOfRangeIndexes_AreRefused()
    {
        var project = BurnProjectEditing.Insert(new BurnProject(), 0, [Track("a", 150)]).Project;

        FluentActions.Invoking(() => BurnProjectEditing.Insert(project, 2, [Track("b")])).Should().Throw<ArgumentOutOfRangeException>();
        FluentActions.Invoking(() => BurnProjectEditing.Remove(project, [1])).Should().Throw<ArgumentOutOfRangeException>();
        FluentActions.Invoking(() => BurnProjectEditing.Move(project, 0, 1)).Should().Throw<ArgumentOutOfRangeException>();
    }
}

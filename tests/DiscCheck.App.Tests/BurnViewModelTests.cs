using System.Text;
using DiscCheck.App.Startup;
using DiscCheck.App.ViewModels;
using DiscCheck.Burn;
using DiscCheck.Core;
using DiscCheck.Core.Burning;
using DiscCheck.Scsi.Tests;
using DiscCheck.Scsi.Drives;
using FluentAssertions;
using NSubstitute;

namespace DiscCheck.App.Tests;

public sealed class BurnViewModelTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "disccheck-burnvm-" + Guid.NewGuid().ToString("N"));

    public BurnViewModelTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    private void Wav(string name, int frames)
    {
        int dataBytes = frames * 4;
        using var w = new BinaryWriter(File.Create(Path.Combine(_dir, name)));
        w.Write(Encoding.ASCII.GetBytes("RIFF"));
        w.Write(36 + dataBytes);
        w.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
        w.Write(16);
        w.Write((short)1);
        w.Write((short)2);
        w.Write(44100);
        w.Write(44100 * 4);
        w.Write((short)4);
        w.Write((short)16);
        w.Write(Encoding.ASCII.GetBytes("data"));
        w.Write(dataBytes);
        w.Write(new byte[dataBytes]);
    }

    private static (BurnViewModel Vm, DriveViewModel Drives, IScsiTransportFactory Factory) Create(
        DriveOperationGate? gate = null, IPowerRequest? power = null)
    {
        var enumerator = Substitute.For<IDriveEnumerator>();
        var info = new DriveInfoEx('K', "HL-DT-ST", "DVDRAM GH24NSD1", "LG00", true, [], 0, null, null, null, null);
        enumerator.Enumerate().Returns(new DriveEnumerationResult([new DriveListItem('K', info, null)], null));
        var drives = new DriveViewModel(enumerator, Substitute.For<IDriveResetService>());
        var factory = Substitute.For<IScsiTransportFactory>();
        var vm = new BurnViewModel(drives, factory, new SourceProbe(Substitute.For<IFlacDecoder>()),
                                   new StartupInfo(true, true, null), gate: gate, power: power);
        return (vm, drives, factory);
    }

    [Fact]
    public async Task ImportFolder_ShowsTracksAndValidation_EditsAreValidated()
    {
        Wav("01.wav", 588 * 400);
        Wav("02.wav", 588 * 400);
        var (vm, _, _) = Create();

        await vm.ImportFolderAsync(_dir);

        vm.HasProject.Should().BeTrue();
        vm.Tracks.Should().HaveCount(2);
        vm.Tracks[0].PauseSeconds.Should().Be(2);
        vm.Issues.Should().BeEmpty();
        vm.ValidationSummary.Should().Be("Il progetto rispetta il Red Book.");

        vm.Tracks[1].Isrc = "non valido";
        vm.Issues.Should().ContainSingle(i => i.Rule == RedBookValidator.RuleIsrc && i.IsError);

        vm.Tracks[1].Isrc = "us-rc1-76-07839";
        vm.Project!.Tracks[1].Isrc.Should().Be("USRC17607839");
        vm.Mcn = "4006381333932";
        vm.Issues.Should().ContainSingle(i => i.Rule == RedBookValidator.RuleMcn);

        vm.Tracks[0].PauseSeconds = 1;
        vm.Issues.Should().Contain(i => i.Rule == RedBookValidator.RulePregap1);
    }

    [Fact]
    public async Task SavedProject_ReopensWithTheSameContent()
    {
        Wav("01.wav", 588 * 400);
        var (vm, _, _) = Create();
        await vm.ImportFolderAsync(_dir);
        vm.Tracks[0].Title = "Brano";
        var path = Path.Combine(_dir, "p" + BurnProjectSerializer.FileExtension);

        await vm.SaveProjectAsync(path);
        var saved = vm.Project;
        var (other, _, _) = Create();
        await other.OpenProjectAsync(path);

        other.ErrorMessage.Should().BeNull();
        other.Project.Should().BeEquivalentTo(saved);
        other.Tracks[0].Title.Should().Be("Brano");
    }

    [Fact]
    public async Task OpenProject_RefusesChangedSources()
    {
        Wav("01.wav", 588 * 400);
        var (vm, _, _) = Create();
        await vm.ImportFolderAsync(_dir);
        var path = Path.Combine(_dir, "p" + BurnProjectSerializer.FileExtension);
        await vm.SaveProjectAsync(path);
        File.AppendAllText(Path.Combine(_dir, "01.wav"), "x");

        await vm.OpenProjectAsync(path);

        vm.ErrorMessage.Should().Contain("01.wav");
    }

    [Fact]
    public async Task ReadCapabilities_IsRefusedWhileTheDriveIsBusy()
    {
        var gate = new DriveOperationGate();
        var (vm, drives, factory) = Create(gate);
        await drives.RefreshAsync();
        using var scan = gate.TryAcquire('K', "Scansione");

        await vm.ReadCapabilitiesAsync();

        vm.ErrorMessage.Should().Contain("Scansione");
        factory.DidNotReceiveWithAnyArgs().Open(default);
    }

    private async Task<(BurnViewModel Vm, FakeBurner Burner, IPowerRequest Power, IDisposable PowerLease)> ReadyToBurn(
        DriveOperationGate? gate = null)
    {
        Wav("01.wav", 588 * 400);
        Wav("02.wav", 588 * 400);
        var power = Substitute.For<IPowerRequest>();
        var powerLease = Substitute.For<IDisposable>();
        power.Acquire().Returns(powerLease);
        var (vm, drives, factory) = Create(gate, power);
        vm.ImageFolder = Path.Combine(_dir, "image");
        var burner = new FakeBurner();
        factory.Open('K').Returns(burner);
        await drives.RefreshAsync();
        await vm.ImportFolderAsync(_dir);
        await vm.ReadCapabilitiesAsync();
        return (vm, burner, power, powerLease);
    }

    [Fact]
    public async Task Burn_IsBlockedUntilCapabilitiesAreRead()
    {
        Wav("01.wav", 588 * 400);
        var (vm, drives, _) = Create();
        await drives.RefreshAsync();
        await vm.ImportFolderAsync(_dir);

        vm.PrepareBurnCommand.CanExecute(null).Should().BeFalse();
        vm.BurnBlockedReason().Should().Contain("capacità di scrittura");
    }

    [Fact]
    public async Task Capabilities_OfferTheDriveSpeeds_SlowestFirst_AndTestWriteIsForced()
    {
        var (vm, _, _, _) = await ReadyToBurn();

        vm.WriteSpeeds.Select(s => s.X).Should().Equal(16, 24, 32);
        vm.SelectedWriteSpeed!.X.Should().Be(16);
        vm.TestWrite.Should().BeTrue();
        vm.TestWriteEditable.Should().BeFalse();
        vm.PrepareBurnCommand.CanExecute(null).Should().BeTrue();
    }

    [Fact]
    public async Task Prepare_ShowsTheSummary_AndSendsNoCommand()
    {
        var (vm, burner, _, _) = await ReadyToBurn();
        int before = burner.Cdbs.Count;

        vm.PrepareBurn();

        vm.IsConfirming.Should().BeTrue();
        vm.ConfirmationLines.Should().Contain(l => l.StartsWith("Drive: K:"));
        vm.ConfirmationLines.Should().Contain(l => l.StartsWith("Velocità: 16x"));
        vm.ConfirmationLines.Should().Contain(l => l.Contains("Test_Write"));
        burner.Cdbs.Should().HaveCount(before);

        vm.CancelPrepare();
        vm.IsConfirming.Should().BeFalse();
        burner.Cdbs.Should().HaveCount(before);
    }

    [Fact]
    public async Task ConfirmedTestWrite_RunsTheSession_AndCleansUp()
    {
        var gate = new DriveOperationGate();
        var (vm, burner, power, powerLease) = await ReadyToBurn(gate);
        vm.PrepareBurn();

        await vm.ConfirmBurnAsync();

        vm.BurnResult.Should().NotBeNull();
        vm.BurnSucceeded.Should().BeTrue(vm.BurnResult);
        vm.IsBurning.Should().BeFalse();
        burner.ModeSelectPage![2].Should().Be(0x40 | 0x10 | 0x02, "BUFE, Test_Write, SAO");
        burner.Writes[0].Lba.Should().Be(-150);
        burner.Writes.Sum(w => w.Sectors).Should().Be(150 + 400 + 400,
            "the 2 s pause before track 1 and two tracks without a pause between them");
        burner.TrayPrevented.Should().BeFalse();
        burner.UnlockCalled.Should().BeTrue();
        power.Received(1).Acquire();
        powerLease.Received(1).Dispose();
        gate.BusyWith('K').Should().BeNull();
        Directory.EnumerateFiles(vm.ImageFolder).Should().BeEmpty("the temporary image is deleted");
    }

    [Fact]
    public async Task Confirm_IsRefusedWhileTheDriveIsBusy()
    {
        var gate = new DriveOperationGate();
        var (vm, burner, power, _) = await ReadyToBurn(gate);
        vm.PrepareBurn();
        using var scan = gate.TryAcquire('K', "Verifica");

        await vm.ConfirmBurnAsync();

        vm.ErrorMessage.Should().Contain("Verifica");
        burner.Writes.Should().BeEmpty();
        power.DidNotReceive().Acquire();
    }

    // ---- track list (v2 Requirement 20) ----------------------------------------------------------------------

    private string PathOf(string name) => Path.Combine(_dir, name);

    [Fact]
    public async Task AddFiles_ToAnEmptyProject_SortsThem_HashesThem_AndRejectsUnusableFiles()
    {
        Wav("b.wav", 588 * 400);
        Wav("a.wav", 588 * 400);
        File.WriteAllText(PathOf("note.txt"), "x");
        File.WriteAllText(PathOf("broken.wav"), "not a wav");
        var (vm, _, _) = Create();
        vm.NewEmptyProject();
        vm.HasUnsavedChanges.Should().BeFalse();

        await vm.AddFilesAsync([PathOf("b.wav"), PathOf("note.txt"), PathOf("a.wav"), PathOf("broken.wav")]);

        vm.Tracks.Select(t => t.Title).Should().Equal("a", "b");
        vm.Tracks[0].PauseSeconds.Should().Be(2);
        vm.Tracks[1].PauseSeconds.Should().Be(0);
        vm.Project!.Tracks.Should().OnlyContain(t => t.Segments[0].Source.Sha256 != null);
        vm.ErrorMessage.Should().Contain("note.txt").And.Contain("broken.wav");
        vm.StatusText.Should().StartWith("2 tracce aggiunte.");
        vm.HasUnsavedChanges.Should().BeTrue();
        vm.Issues.Should().BeEmpty();
    }

    [Fact]
    public async Task AddFiles_WithoutAProject_CreatesOne_AndInsertsAfterTheSelection()
    {
        Wav("01.wav", 588 * 400);
        Wav("02.wav", 588 * 400);
        Wav("x.wav", 588 * 400);
        var (vm, _, _) = Create();

        await vm.AddFilesAsync([PathOf("01.wav"), PathOf("02.wav")]);
        vm.HasProject.Should().BeTrue();
        vm.Tracks.Should().OnlyContain(t => t.IsSelected, "the added tracks are selected");
        vm.Tracks[1].IsSelected = false;
        await vm.AddFilesAsync([PathOf("x.wav")]);

        vm.Tracks.Select(t => t.Title).Should().Equal("01", "x", "02");
        vm.Tracks.Single(t => t.IsSelected).Title.Should().Be("x", "the added tracks are selected");
    }

    [Fact]
    public async Task MoveAndRemove_FollowTheSelection_AndKeepTrack1Valid()
    {
        Wav("01.wav", 588 * 400);
        Wav("02.wav", 588 * 400);
        Wav("03.wav", 588 * 400);
        var (vm, _, _) = Create();
        await vm.ImportFolderAsync(_dir);

        vm.MoveSelectedTrackUpCommand.CanExecute(null).Should().BeFalse("nothing is selected");
        vm.Tracks[2].IsSelected = true;
        vm.MoveSelectedTrackDownCommand.CanExecute(null).Should().BeFalse("the last track cannot go down");
        vm.MoveSelectedTrackUp();
        vm.MoveSelectedTrackUp();

        vm.Tracks.Select(t => t.Title).Should().Equal("03", "01", "02");
        vm.Tracks[0].IsSelected.Should().BeTrue();
        vm.Tracks.Select(t => t.PauseSeconds).Should().Equal(2, 2, 0);
        vm.StatusText.Should().Contain("2 secondi");
        vm.Issues.Should().BeEmpty();

        vm.Tracks[1].IsSelected = true;
        vm.MoveSelectedTrackUpCommand.CanExecute(null).Should().BeFalse("two tracks are selected");
        vm.RemoveSelectedTracks();

        vm.Tracks.Select(t => t.Title).Should().Equal("02");
        vm.Tracks[0].PauseSeconds.Should().Be(2);
        vm.StatusText.Should().StartWith("2 tracce rimosse.");
        vm.RemoveSelectedTracksCommand.CanExecute(null).Should().BeFalse();
    }

    [Fact]
    public async Task MoveTrack_ByDrag_IgnoresInvalidPositions()
    {
        Wav("01.wav", 588 * 400);
        Wav("02.wav", 588 * 400);
        var (vm, _, _) = Create();
        await vm.ImportFolderAsync(_dir);
        var before = vm.Project;

        vm.MoveTrack(0, 5);
        vm.MoveTrack(-1, 0);
        vm.MoveTrack(1, 1);
        vm.Project.Should().BeSameAs(before);

        vm.MoveTrack(1, 0);
        vm.Tracks.Select(t => t.Title).Should().Equal("02", "01");
    }

    [Fact]
    public async Task UnsavedChanges_AreTracked_UntilTheProjectIsSaved()
    {
        Wav("01.wav", 588 * 400);
        var (vm, _, _) = Create();
        await vm.ImportFolderAsync(_dir);
        vm.HasUnsavedChanges.Should().BeTrue("an imported project has not been saved yet");

        var path = PathOf("p" + BurnProjectSerializer.FileExtension);
        await vm.SaveProjectAsync(path);
        vm.HasUnsavedChanges.Should().BeFalse();

        vm.Tracks[0].Title = "Altro";
        vm.HasUnsavedChanges.Should().BeTrue();

        var (other, _, _) = Create();
        await other.OpenProjectAsync(path);
        other.HasUnsavedChanges.Should().BeFalse("an opened project matches its file");
    }

    [Fact]
    public async Task EditingTheProject_DuringConfirmation_CancelsIt()
    {
        var (vm, _, _, _) = await ReadyToBurn();
        vm.PrepareBurn();

        vm.Tracks[0].Title = "Altro";

        vm.IsConfirming.Should().BeFalse();
    }
}

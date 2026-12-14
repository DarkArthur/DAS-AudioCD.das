using System.Text;
using DiscCheck.App.Burning;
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
        DriveOperationGate? gate = null, IPowerRequest? power = null, PostBurnChecks? checks = null)
    {
        var enumerator = Substitute.For<IDriveEnumerator>();
        var info = new DriveInfoEx('K', "HL-DT-ST", "DVDRAM GH24NSD1", "LG00", true, [], 0, null, null, null, null);
        enumerator.Enumerate().Returns(new DriveEnumerationResult([new DriveListItem('K', info, null)], null));
        var drives = new DriveViewModel(enumerator, Substitute.For<IDriveResetService>());
        var factory = Substitute.For<IScsiTransportFactory>();
        var vm = new BurnViewModel(drives, factory, new SourceProbe(Substitute.For<IFlacDecoder>()),
                                   new StartupInfo(true, true, null), gate: gate, power: power, checks: checks);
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
        DriveOperationGate? gate = null, PostBurnChecks? checks = null)
    {
        Wav("01.wav", 588 * 400);
        Wav("02.wav", 588 * 400);
        var power = Substitute.For<IPowerRequest>();
        var powerLease = Substitute.For<IDisposable>();
        power.Acquire().Returns(powerLease);
        var (vm, drives, factory) = Create(gate, power, checks);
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
    public async Task Capabilities_OfferTheDriveSpeeds_SlowestFirst_AndTestWriteByDefault()
    {
        var (vm, _, _, _) = await ReadyToBurn();

        vm.WriteSpeeds.Select(s => s.X).Should().Equal(16, 24, 32);
        vm.SelectedWriteSpeed!.X.Should().Be(16);
        vm.TestWrite.Should().BeTrue("first Burn_Job with this drive and manufacturer");
        vm.TestWriteEditable.Should().BeTrue();
        vm.BurnModeNote.Should().Be(BurnViewModel.TestWriteNoteText);
        vm.PrepareBurnCommand.CanExecute(null).Should().BeTrue();
    }

    [Fact]
    public async Task Capabilities_AfterACompletedJobWithTheSameDriveAndMedia_TestWriteIsOffByDefault()
    {
        var archive = Substitute.For<IArchive>();
        archive.Execute(Arg.Any<Func<ArchiveRepositories, bool>>()).Returns(true);
        var transports = Substitute.For<IScsiTransportFactory>();
        var checks = new PostBurnChecks(transports, Substitute.For<IDiscReader>(),
            new Verify.Verifier(transports, new Verify.SourceReader(Substitute.For<IFlacDecoder>())),
            new ScannerSelector([]), Substitute.For<IScanSpeedService>(), new ScanPipeline(), archive);

        var (vm, _, _, _) = await ReadyToBurn(checks: checks);

        vm.TestWrite.Should().BeFalse();
        vm.TestWriteEditable.Should().BeTrue();
        vm.BurnModeNote.Should().Be(BurnViewModel.RealWriteNoteText);
    }

    [Fact]
    public async Task ConfirmedRealWrite_WritesWithoutTestWrite_AndOffersTheChecks()
    {
        var (vm, burner, _, _) = await ReadyToBurn();
        vm.TestWrite = false;
        vm.PrepareBurn();
        vm.ConfirmationLines.Should().Contain(l => l.Contains("SCRITTURA REALE"));

        await vm.ConfirmBurnAsync();

        vm.BurnSucceeded.Should().BeTrue(vm.BurnResult);
        burner.ModeSelectPage![2].Should().Be(0x40 | 0x02, "BUFE and SAO, without Test_Write");
        vm.Checks.IsOffered.Should().BeTrue();
        vm.Checks.IsPending.Should().BeTrue();
        Directory.EnumerateFiles(vm.ImageFolder).Should().ContainSingle("the image is kept for the verification");
        vm.BurnBlockedReason().Should().Contain("capacità di scrittura", "the written medium must be read again");
        vm.HasCapabilities.Should().BeFalse();

        vm.Checks.Skip();

        vm.Checks.OutcomeLabel.Should().Be("Da controllare");
        vm.Checks.IsPending.Should().BeFalse();
        Directory.EnumerateFiles(vm.ImageFolder).Should().BeEmpty("the image is deleted when the checks end");
    }

    [Fact]
    public async Task WrittenCdRw_BlocksTheBurn_AndCanBeErased()
    {
        var (vm, burner, _, _) = await ReadyToBurn();
        burner.DiscInformation = FakeBurner.DiscInformationWith(status: 2, erasable: true);
        burner.DiscInformationAfterBlank = FakeBurner.DiscInformationWith(status: 0, erasable: true);
        await vm.ReadCapabilitiesAsync();

        vm.CanEraseDisc.Should().BeTrue();
        vm.BurnBlockedReason().Should().Contain("CD-RW");

        await vm.EraseDiscAsync(Scsi.BlankType.Minimal);

        burner.BlankCdb.Should().NotBeNull();
        vm.ErrorMessage.Should().BeNull();
        vm.StatusText.Should().Contain("CD-RW cancellato");
        vm.CanEraseDisc.Should().BeFalse();
        vm.BurnBlockedReason().Should().BeNull();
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

    // ---- conversion of the Sorgente (v2 Requirement 21) ---------------------------------------------------------

    /// <summary>A 48 kHz / 24-bit stereo WAV with a low tone.</summary>
    private void Wav24At48k(string name, int frames)
    {
        using var w = new BinaryWriter(File.Create(Path.Combine(_dir, name)));
        w.Write(Encoding.ASCII.GetBytes("RIFF"));
        w.Write(36 + frames * 6);
        w.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
        w.Write(16);
        w.Write((short)1);
        w.Write((short)2);
        w.Write(48000);
        w.Write(48000 * 6);
        w.Write((short)6);
        w.Write((short)24);
        w.Write(Encoding.ASCII.GetBytes("data"));
        w.Write(frames * 6);
        for (int i = 0; i < frames; i++)
        {
            int v = (int)(1_000_000 * Math.Sin(2 * Math.PI * 440 * i / 48000));
            for (int c = 0; c < 2; c++)
            {
                w.Write((byte)v);
                w.Write((byte)(v >> 8));
                w.Write((byte)(v >> 16));
            }
        }
    }

    private async Task<BurnViewModel> ConvertedProject()
    {
        Wav24At48k("hi.wav", 48000 * 5);
        var (vm, _, _) = Create();
        await vm.ImportFolderAsync(_dir);
        vm.PrepareConversion();
        await vm.ConfirmConversionAsync();
        return vm;
    }

    [Fact]
    public async Task Convert_ShowsTheSummary_ThenReplacesTheSource_AndRecordsWhereItComesFrom()
    {
        Wav24At48k("hi.wav", 48000 * 5);
        string original = SourceProbe.Sha256(PathOf("hi.wav"));
        var (vm, _, _) = Create();
        await vm.ImportFolderAsync(_dir);

        vm.Issues.Should().ContainSingle(i => i.Rule == RedBookValidator.RuleFormat).Which.Message.Should().Contain("Converti");
        vm.CanConvert.Should().BeTrue();
        vm.PrepareConversion();

        vm.IsConfirmingConversion.Should().BeTrue();
        vm.IsReconversion.Should().BeFalse();
        vm.ConversionLines.Should().Contain(l => l.StartsWith("hi.wav: 48.000 Hz, 24 bit, 2 canali → ") && l.Contains("dither"));
        vm.ConversionLines.Should().Contain(l => l.Contains(SourceConverter.DefaultFolderName));
        File.Exists(Path.Combine(_dir, SourceConverter.DefaultFolderName, "hi.wav")).Should().BeFalse("nothing is converted before the confirmation");

        await vm.ConfirmConversionAsync();

        vm.ErrorMessage.Should().BeNull();
        vm.IsConverting.Should().BeFalse();
        vm.Issues.Where(i => i.IsError).Should().BeEmpty();
        vm.CanConvert.Should().BeFalse();
        vm.HasUnsavedChanges.Should().BeTrue();
        vm.StatusText.Should().Contain("1 file convertito");
        var source = vm.Project!.Tracks[0].Segments[0].Source;
        source.Path.Should().Be(Path.Combine(_dir, SourceConverter.DefaultFolderName, "hi.wav"));
        source.Sha256.Should().Be(SourceProbe.Sha256(source.Path));
        source.ConvertedFrom!.Path.Should().Be(PathOf("hi.wav"));
        source.ConvertedFrom.Sha256.Should().Be(original);
        source.ConvertedFrom.Format.Should().Be("48.000 Hz, 24 bit, 2 canali");
        SourceProbe.Sha256(PathOf("hi.wav")).Should().Be(original, "the original file is never modified");
        vm.Tracks[0].Length.Should().Be("0:05");
    }

    [Fact]
    public async Task Convert_ToAChosenFolder_AndCancelledSummary_ConvertsNothing()
    {
        Wav24At48k("hi.wav", 48000 * 5);
        var (vm, _, _) = Create();
        await vm.ImportFolderAsync(_dir);
        vm.PrepareConversion();
        vm.CancelConversion();
        vm.IsConfirmingConversion.Should().BeFalse();
        vm.ErrorMessage.Should().BeNull();

        vm.PrepareConversion();
        vm.ConversionFolder = PathOf("out");
        vm.ConversionLines.Should().Contain($"Destinazione: {PathOf("out")}");
        await vm.ConfirmConversionAsync();

        vm.Project!.Tracks[0].Segments[0].Source.Path.Should().Be(Path.Combine(PathOf("out"), "hi.wav"));
    }

    [Fact]
    public async Task ReopenedProject_WithAMissingConvertedFile_OffersTheSameConversion_AndGetsTheSameFile()
    {
        var vm = await ConvertedProject();
        var path = PathOf("p" + BurnProjectSerializer.FileExtension);
        await vm.SaveProjectAsync(path);
        var saved = vm.Project;
        File.Delete(Path.Combine(_dir, SourceConverter.DefaultFolderName, "hi.wav"));
        var (other, _, _) = Create();

        await other.OpenProjectAsync(path);

        other.HasProject.Should().BeFalse();
        other.IsConfirmingConversion.Should().BeTrue();
        other.IsReconversion.Should().BeTrue();
        other.ConversionLines.Should().Contain(l => l.Contains("seme"));

        await other.ConfirmConversionAsync();

        other.ErrorMessage.Should().BeNull();
        other.Project.Should().BeEquivalentTo(saved);
        other.HasUnsavedChanges.Should().BeFalse();
        other.StatusText.Should().Contain("identici");
    }

    [Fact]
    public async Task ReopenedProject_RefusedReconversion_DoesNotOpen()
    {
        var vm = await ConvertedProject();
        var path = PathOf("p" + BurnProjectSerializer.FileExtension);
        await vm.SaveProjectAsync(path);
        File.AppendAllText(Path.Combine(_dir, SourceConverter.DefaultFolderName, "hi.wav"), "x");
        var (other, _, _) = Create();

        await other.OpenProjectAsync(path);
        other.CancelConversion();

        other.HasProject.Should().BeFalse();
        other.ErrorMessage.Should().Contain("non è stato aperto");
    }

    [Fact]
    public async Task ReopenedProject_WithTheOriginalChangedToo_IsRefused()
    {
        var vm = await ConvertedProject();
        var path = PathOf("p" + BurnProjectSerializer.FileExtension);
        await vm.SaveProjectAsync(path);
        File.Delete(Path.Combine(_dir, SourceConverter.DefaultFolderName, "hi.wav"));
        File.AppendAllText(PathOf("hi.wav"), "x");
        var (other, _, _) = Create();

        await other.OpenProjectAsync(path);

        other.IsConfirmingConversion.Should().BeFalse();
        other.ErrorMessage.Should().Contain("hi.wav");
    }

    [Fact]
    public async Task ReopenedProject_WithOnlyTheOriginalChanged_OpensWithANote()
    {
        var vm = await ConvertedProject();
        var path = PathOf("p" + BurnProjectSerializer.FileExtension);
        await vm.SaveProjectAsync(path);
        File.AppendAllText(PathOf("hi.wav"), "x");
        var (other, _, _) = Create();

        await other.OpenProjectAsync(path);

        other.ErrorMessage.Should().BeNull();
        other.HasProject.Should().BeTrue();
        other.StatusText.Should().Contain("non potrà essere ripetuta");
    }
}

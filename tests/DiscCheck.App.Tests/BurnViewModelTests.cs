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

    [Fact]
    public async Task EditingTheProject_DuringConfirmation_CancelsIt()
    {
        var (vm, _, _, _) = await ReadyToBurn();
        vm.PrepareBurn();

        vm.Tracks[0].Title = "Altro";

        vm.IsConfirming.Should().BeFalse();
    }
}

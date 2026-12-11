using DiscCheck.App.ViewModels;
using DiscCheck.Core;
using FluentAssertions;
using NSubstitute;

namespace DiscCheck.App.Tests;

public class DriveViewModelTests
{
    private static DriveListItem Identified(char letter) =>
        new(letter, new DriveInfoEx(letter, "ATAPI", "DVD A DH16AFSH", "DS2M", true, [], 0, null, null, null, null), null);

    private static DriveListItem Unidentified(char letter) => new(letter, null, "non identificabile");

    private static (DriveViewModel Vm, IDriveEnumerator Enumerator) Create(params DriveListItem[] items)
    {
        var enumerator = Substitute.For<IDriveEnumerator>();
        enumerator.Enumerate().Returns(new DriveEnumerationResult(items, null));
        return (new DriveViewModel(enumerator, Substitute.For<IDriveResetService>()), enumerator);
    }

    [Fact]
    public async Task Refresh_SelectsFirstIdentifiedDrive()
    {
        var (vm, _) = Create(Unidentified('D'), Identified('K'), Identified('L'));

        await vm.RefreshAsync();

        vm.SelectedDrive!.DriveLetter.Should().Be('K');
    }

    [Fact]
    public async Task Refresh_KeepsPreviousSelectionWhenStillListed()
    {
        var (vm, _) = Create(Identified('K'), Identified('L'));
        await vm.RefreshAsync();
        vm.SelectedDrive = vm.Drives.Single(d => d.DriveLetter == 'L');

        await vm.RefreshAsync();

        vm.SelectedDrive!.DriveLetter.Should().Be('L');
    }

    [Fact]
    public async Task Refresh_FallsBackToFirstIdentifiedWhenPreviousIsGone()
    {
        var (vm, enumerator) = Create(Identified('K'), Identified('L'));
        await vm.RefreshAsync();
        vm.SelectedDrive = vm.Drives.Single(d => d.DriveLetter == 'L');
        enumerator.Enumerate().Returns(new DriveEnumerationResult([Identified('K')], null));

        await vm.RefreshAsync();

        vm.SelectedDrive!.DriveLetter.Should().Be('K');
    }

    [Fact]
    public async Task Refresh_SelectsNothingWhenNoDriveIsIdentified()
    {
        var (vm, _) = Create(Unidentified('D'));

        await vm.RefreshAsync();

        vm.SelectedDrive.Should().BeNull();
    }
}

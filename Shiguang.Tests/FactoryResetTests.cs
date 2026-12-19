using FuX.Core.Aot.Localization;
using Shiguang.App.Services;
using Shiguang.App.ViewModels;
using Xunit;

namespace Shiguang.Tests;

/// <summary>
/// Factory reset: the wipe must take the whole data directory (db,
/// attachments, reader library, settings, logs) and leave nothing
/// behind but — while in flight — its own pending marker, which the
/// next launch resumes from. The settings surface must not erase on
/// a single tap: begin → acknowledge → confirm, then exit.
/// </summary>
public sealed class FactoryResetTests : IDisposable
{
    private readonly string _directory = Path.Combine(
        Path.GetTempPath(), "shiguang-factory-reset-" + Guid.NewGuid().ToString("N"));

    public FactoryResetTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch
        {
            // Temp cleanup only.
        }
    }

    private void SeedDataDirectory()
    {
        File.WriteAllText(Path.Combine(_directory, "shiguang.db"), "db");
        File.WriteAllText(Path.Combine(_directory, "language.json"), "{}");
        Directory.CreateDirectory(Path.Combine(_directory, "attachments", "entry1"));
        File.WriteAllText(Path.Combine(_directory, "attachments", "entry1", "photo.jpg"), "img");
        Directory.CreateDirectory(Path.Combine(_directory, "reader-library", "book1"));
        File.WriteAllText(Path.Combine(_directory, "reader-library", "book1", "book.epub"), "epub");
        Directory.CreateDirectory(Path.Combine(_directory, "logs"));
        File.WriteAllText(Path.Combine(_directory, "logs", "startup.log"), "log");
        Directory.CreateDirectory(Path.Combine(_directory, "no-backup"));
        File.WriteAllText(Path.Combine(_directory, "no-backup", "device.json"), "{}");
    }

    [Fact]
    public void WipeDirectoryContents_ErasesEverythingExceptMarker()
    {
        SeedDataDirectory();
        File.WriteAllText(
            Path.Combine(_directory, FactoryResetService.PendingMarkerFileName), "pending");

        var remaining = FactoryResetService.WipeDirectoryContents(
            _directory, FactoryResetService.PendingMarkerFileName);

        Assert.Empty(remaining);
        Assert.Equal(
            [FactoryResetService.PendingMarkerFileName],
            Directory.EnumerateFileSystemEntries(_directory).Select(Path.GetFileName));
    }

    [Fact]
    public void WipePendingIfAny_ResumesInterruptedWipeAtBoot()
    {
        SeedDataDirectory();
        File.WriteAllText(
            Path.Combine(_directory, FactoryResetService.PendingMarkerFileName), "pending");

        Assert.True(FactoryResetService.WipePendingIfAny(_directory));
        Assert.Empty(Directory.EnumerateFileSystemEntries(_directory));

        // No marker: a normal launch wipes nothing.
        SeedDataDirectory();
        Assert.False(FactoryResetService.WipePendingIfAny(_directory));
        Assert.True(File.Exists(Path.Combine(_directory, "shiguang.db")));
    }

    [Fact]
    public async Task SettingsConfirm_RequiresAcknowledgement_ThenResetsAndExits()
    {
        var reset = new FakeFactoryResetService();
        var exited = false;
        var viewModel = new SettingsViewModel(
            new FakeSettingsService(),
            LocalizationService.Instance,
            factoryReset: reset,
            exitApplication: () => exited = true);
        try
        {
            Assert.True(viewModel.IsFactoryResetAvailable);
            Assert.False(viewModel.ConfirmFactoryResetCommand.CanExecute(null));

            viewModel.BeginFactoryResetCommand.Execute(null);
            Assert.True(viewModel.IsFactoryResetConfirming);
            Assert.False(viewModel.ConfirmFactoryResetCommand.CanExecute(null));

            viewModel.FactoryResetAcknowledged = true;
            Assert.True(viewModel.ConfirmFactoryResetCommand.CanExecute(null));

            await viewModel.ConfirmFactoryResetCommand.ExecuteAsync(null);
            Assert.Equal(1, reset.Calls);
            Assert.True(exited);
        }
        finally
        {
            viewModel.Dispose();
        }
    }

    [Fact]
    public void SettingsCancel_LeavesEverythingAlone()
    {
        var reset = new FakeFactoryResetService();
        var viewModel = new SettingsViewModel(
            new FakeSettingsService(),
            LocalizationService.Instance,
            factoryReset: reset,
            exitApplication: () => Assert.Fail("must not exit on cancel"));
        try
        {
            viewModel.BeginFactoryResetCommand.Execute(null);
            viewModel.FactoryResetAcknowledged = true;
            viewModel.CancelFactoryResetCommand.Execute(null);

            Assert.False(viewModel.IsFactoryResetConfirming);
            Assert.False(viewModel.FactoryResetAcknowledged);
            Assert.Equal(0, reset.Calls);
        }
        finally
        {
            viewModel.Dispose();
        }
    }

    private sealed class FakeFactoryResetService : IFactoryResetService
    {
        public int Calls { get; private set; }

        public Task<FactoryResetResult> ResetAsync(CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(new FactoryResetResult(true, []));
        }
    }
}

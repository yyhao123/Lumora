using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Shiguang.Infrastructure.Data;
using Microsoft.Data.Sqlite;
using Shiguang.App.Localization;
using FuX.Core.Aot.Localization;

namespace Shiguang.App.Views;

public sealed class DataPackageActionsView : UserControl
{
    private static FilePickerFileType PackageType => new(Text("FileType"))
    {
        Patterns = ["*.shiguang"],
        MimeTypes = ["application/octet-stream"],
    };

    private readonly Button _open = new();
    private readonly Button _save = new();
    private readonly TextBlock _status = new() { TextWrapping = Avalonia.Media.TextWrapping.Wrap };

    public bool OpenOnly
    {
        get => !_save.IsVisible;
        set => _save.IsVisible = !value;
    }

    public DataPackageActionsView()
    {
        Content = new StackPanel
        {
            Spacing = 8,
            Children = { new WrapPanel { Children = { _open, _save } }, _status },
        };
        _open.Margin = new Thickness(0, 0, 8, 0);
        _open.Click += async (_, _) => await RunAsync(OpenAsync);
        _save.Click += async (_, _) => await RunAsync(SaveAsync);
        AttachedToVisualTree += (_, _) =>
        {
            LocalizationService.Instance.CultureChanged += OnCultureChanged;
            UpdateLabels();
            if (!OpenOnly && Application.Current is App app)
            {
                _status.Text = app.PackageStorage.DatabasePath;
            }
        };
        DetachedFromVisualTree += (_, _) => LocalizationService.Instance.CultureChanged -= OnCultureChanged;
        UpdateLabels();
    }

    internal static string Text(string key) => LocalizationBootstrap.Ensure().GetString($"DataPackage.{key}");

    private void OnCultureChanged(object? sender, EventArgs e) =>
        Avalonia.Threading.Dispatcher.UIThread.Post(UpdateLabels);

    private void UpdateLabels()
    {
        _open.Content = Text("Open");
        _save.Content = Text("SaveCopy");
    }

    internal static string DescribeError(Exception error) => error switch
    {
        DataPackagePasswordRequiredException { WrongPassword: true } => Text("WrongPassword"),
        DataPackagePasswordRequiredException { HasPassword: true } => Text("OldAttachmentsPassword"),
        DataPackagePasswordRequiredException => Text("OldAttachmentsSetup"),
        SqliteException { SqliteErrorCode: 13 } => Text("DiskFull"),
        SqliteException { SqliteErrorCode: 5 or 6 } => Text("FileBusy"),
        SqliteException { SqliteErrorCode: 26 } => Text("InvalidFile"),
        IOException io when (io.HResult & 0xffff) is 28 or 39 or 112 => Text("DiskFull"),
        OperationCanceledException => Text("BackgroundRunning"),
        _ => error.Message,
    };

    private async Task RunAsync(Func<App, IStorageProvider, Task> action)
    {
        if (Application.Current is not App app || TopLevel.GetTopLevel(this)?.StorageProvider is not { } picker)
        {
            return;
        }

        _open.IsEnabled = _save.IsEnabled = false;
        try
        {
            await action(app, picker);
        }
        catch (Exception error)
        {
            _status.Text = DescribeError(error);
        }
        finally
        {
            _open.IsEnabled = _save.IsEnabled = true;
        }
    }

    private async Task OpenAsync(App app, IStorageProvider picker)
    {
        var files = await picker.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = Text("Open"),
            AllowMultiple = false,
            FileTypeFilter = [PackageType],
        });
        using var file = files.FirstOrDefault();
        if (file is null)
        {
            return;
        }

        if (!Path.GetExtension(file.Name).Equals(".shiguang", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(Text("SelectFile"));
        }

        // A document URI may be cloud-backed or lose its grant on the
        // next launch. SQLite needs a durable, random-access local file.
        if (!OperatingSystem.IsAndroid() && !OperatingSystem.IsIOS()
            && file.TryGetLocalPath() is { } localPath)
        {
            await app.OpenPackageAsync(localPath);
            return;
        }

        var directory = Path.Combine(app.PackageStorage.DataDirectory, "packages");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"{Guid.NewGuid():N}.shiguang");
        try
        {
            await using (var input = await file.OpenReadAsync())
            await using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await input.CopyToAsync(output);
                await output.FlushAsync();
                output.Flush(flushToDisk: true);
            }

            await app.OpenPackageAsync(path);
        }
        catch
        {
            File.Delete(path);
            throw;
        }
    }

    private async Task SaveAsync(App app, IStorageProvider picker)
    {
        var storage = app.PackageStorage;
        var packages = new DataPackageService(storage);
        var staged = Path.Combine(storage.DataDirectory, $"snapshot-{Guid.NewGuid():N}.shiguang");
        try
        {
            // Build and verify the snapshot before a mobile document
            // provider reserves its output document.
            await Task.Run(() => packages.SaveCopy(staged));
            using var destination = await picker.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = Text("SaveCopy"),
                SuggestedFileName = string.Format(Text("SuggestedCopyName"), DateTime.Now.ToString("yyyy-MM-dd")),
                DefaultExtension = "shiguang",
                FileTypeChoices = [PackageType],
                ShowOverwritePrompt = true,
            });
            if (destination is null)
            {
                return;
            }

            if (!OperatingSystem.IsAndroid() && !OperatingSystem.IsIOS()
                && destination.TryGetLocalPath() is { } path)
            {
                // Publish from the completed snapshot to a sibling staging
                // file so disk-full cannot truncate an existing backup.
                await Task.Run(() => packages.PublishCopy(staged, path));
            }
            else
            {
                await using var input = File.OpenRead(staged);
                await using var output = await destination.OpenWriteAsync();
                if (output.CanSeek)
                {
                    output.SetLength(0);
                }

                await input.CopyToAsync(output);
                await output.FlushAsync();
            }

            _status.Text = string.Format(Text("CopySaved"), destination.Name);
        }
        finally
        {
            File.Delete(staged);
        }
    }
}

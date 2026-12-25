using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Shiguang.App.Services;
using Shiguang.App.ViewModels;
using Shiguang.App.Views;
using Shiguang.Core;
using Shiguang.Core.Accounting;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Platform;
using Shiguang.Core.Services;
using Shiguang.Core.Vault;
using Shiguang.Infrastructure.Data;
using Shiguang.Infrastructure.Options;
using Shiguang.Core.Sync;
using Shiguang.Core.VaultSync;

namespace Shiguang.Tests;

/// <summary>
/// First-sync performance pass (2026-12-21): existing-library
/// light probe, request-gate concurrency, and manual orphan
/// device inventory/deletion boundaries.
/// </summary>
public sealed class SyncPerfTests
{
    [Fact]
    public void RequestGate_DefaultConcurrencyIsFour()
    {
        Assert.Equal(4, WebDavRequestGate.DefaultMaxConcurrency);
    }

    private sealed class FakeCustody : IWebDavCredentialCustodyService
    {
        private WebDavCredentials? _credentials;
        public bool IsSupported => true;
        public Action<string>? DiagnosticSink { get; set; }

        public Task<WebDavCredentialStoreResult> StoreAsync(
            WebDavCredentials credentials, CancellationToken cancellationToken = default)
        {
            _credentials = credentials;
            return Task.FromResult(WebDavCredentialStoreResult.Stored);
        }

        public Task<WebDavCredentialRetrieveResult> TryRetrieveAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult(_credentials is null
                ? WebDavCredentialRetrieveResult.Fail(
                    WebDavCredentialRetrieveOutcome.NotStored)
                : new WebDavCredentialRetrieveResult(
                    WebDavCredentialRetrieveOutcome.Retrieved, _credentials));

        public Task<bool> ClearAsync(CancellationToken cancellationToken = default)
        {
            _credentials = null;
            return Task.FromResult(true);
        }
    }

    private sealed class FakeExport : IExportFileService
    {
        public Task<string?> SaveTextFileAsync(
            string fileName, string content, CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>("/tmp/" + fileName);
    }

    private static void Pump(int milliseconds)
    {
        var until = DateTime.UtcNow + TimeSpan.FromMilliseconds(milliseconds);
        while (DateTime.UtcNow < until)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(5);
        }
    }
}

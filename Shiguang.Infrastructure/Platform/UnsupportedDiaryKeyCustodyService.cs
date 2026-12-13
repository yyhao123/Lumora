using Shiguang.Core.Platform;

namespace Shiguang.Infrastructure.Platform;

/// <summary>
/// Default <see cref="IDiaryKeyCustodyService"/> for platforms with
/// no custody implementation (macOS/Linux/iOS; Android uses the
/// Keystore implementation and Windows the DPAPI one): permanently
/// unsupported,
/// so no switch is offered and cold start asks for the password
/// exactly as before. Suspension/clear are no-op successes because
/// nothing is ever remembered here.
/// </summary>
public sealed class UnsupportedDiaryKeyCustodyService : IDiaryKeyCustodyService
{
    public bool IsSupported => false;

    public Action<string>? DiagnosticSink { get; set; }

    public Task<DiaryKeyCustodyState> GetStateAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(DiaryKeyCustodyState.Unsupported);

    public Task<DiaryKeyCustodyStoreResult> StoreAsync(
        Guid bookId,
        int keyVersion,
        ReadOnlyMemory<byte> diaryKey,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(DiaryKeyCustodyStoreResult.Unsupported);

    public Task<DiaryKeyCustodyRetrieveResult> TryRetrieveAsync(
        Guid bookId,
        int keyVersion,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(DiaryKeyCustodyRetrieveResult.Fail(DiaryKeyCustodyRetrieveOutcome.Unsupported));

    public Task<bool> SetSuspendedAsync(bool suspended, CancellationToken cancellationToken = default) =>
        Task.FromResult(true);

    public Task<bool> ClearAsync(
        CancellationToken cancellationToken = default,
        DiaryKeyCustodyClearReason reason = DiaryKeyCustodyClearReason.SwitchDisabled) =>
        Task.FromResult(true);
}

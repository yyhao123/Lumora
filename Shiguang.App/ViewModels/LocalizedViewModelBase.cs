using FuX.Core.Aot.Localization;

namespace Shiguang.App.ViewModels;

/// <summary>
/// View-model base that refreshes bindings when the UI language changes.
/// Subscribes to <see cref="LanguageHandler.OnLanguageEvent"/> and raises
/// a blank property-change so every bound property is read again. Dispose
/// drops the subscription. The language event is marshalled through the
/// synchronization context captured at construction (the Avalonia UI
/// context in the app; inline in unit tests, where no context is captured),
/// the same pattern as <see cref="VaultViewModel"/>.
/// </summary>
public abstract class LocalizedViewModelBase : ViewModelBase, IDisposable
{
    private readonly SynchronizationContext? _uiContext = SynchronizationContext.Current;
    private bool _disposed;

    protected LocalizedViewModelBase(IFuXLocalizer localizer)
    {
        ArgumentNullException.ThrowIfNull(localizer);
        Localizer = localizer;
        LanguageHandler.OnLanguageEvent += OnLanguageEvent;
    }

    protected IFuXLocalizer Localizer { get; }

    /// <summary>
    /// Called on the UI context after the current language changes.
    /// The default raises a property-change with an empty name so every
    /// binding is read again. Override to rebuild cached strings, then call base.
    /// </summary>
    protected virtual void OnLanguageChanged()
    {
        OnPropertyChanged(string.Empty);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        LanguageHandler.OnLanguageEvent -= OnLanguageEvent;
        GC.SuppressFinalize(this);
    }

    private void OnLanguageEvent(object? sender, LanguageChangedEventArgs e)
    {
        if (_uiContext is not null && SynchronizationContext.Current != _uiContext)
        {
            _uiContext.Post(_ => OnLanguageChanged(), null);
        }
        else
        {
            OnLanguageChanged();
        }
    }
}

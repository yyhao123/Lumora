using Avalonia.Controls;
using Avalonia.Interactivity;
using Shiguang.App.ViewModels;

namespace Shiguang.App.Views;

/// <summary>
/// The reading view (Phase 2 package F): a chrome-light, read-only
/// rendering of one diary entry. The WebView only ever receives one
/// NavigateToString of the prebuilt document — no script invocation,
/// so none of the editor gate's page-readiness machinery applies;
/// navigation is retried on NavigationCompleted if the adapter was
/// not ready for the first attempt.
/// </summary>
public partial class ReadingView : UserControl
{
    private bool _adapterReady;
    private bool _navigated;

    public ReadingView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        ReadingWebView.AdapterCreated += OnAdapterCreated;
        ReadingWebView.NavigationCompleted += OnNavigationCompleted;
    }

    /// <summary>Raised by the header back button; the host (window / shell page) closes the view.</summary>
    public event EventHandler? CloseRequested;

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        _navigated = false;
        TryNavigate();
    }

    private void OnAdapterCreated(object? sender, WebViewAdapterEventArgs e)
    {
        _adapterReady = true;
        _navigated = false;
        TryNavigate();
    }

    private void OnNavigationCompleted(object? sender, WebViewNavigationCompletedEventArgs e)
    {
        if (!_navigated)
        {
            TryNavigate();
        }
    }

    private void TryNavigate()
    {
        if (!_adapterReady || _navigated || DataContext is not ReadingViewModel viewModel)
        {
            return;
        }

        try
        {
            ReadingWebView.NavigateToString(viewModel.DocumentHtml);
            _navigated = true;
        }
        catch (InvalidOperationException)
        {
            // Adapter not actually ready yet; NavigationCompleted retries.
        }
    }

    private void BackButton_Click(object? sender, RoutedEventArgs e)
    {
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }
}

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using FuX.Core.Aot.Localization;
using Shiguang.Core.Attachments;
using Shiguang.Core.Text;

namespace Shiguang.App.Views;

/// <summary>
/// The native Markdown surface: a whole-source Avalonia
/// <see cref="TextBox"/> (the platform owns focus and input here,
/// exactly as it does for every other text box in the app) with a
/// read-only Markdig preview half. The fallback Markdown surface
/// while <see cref="MarkdownSurfaceSelection.PreferVditor"/> is
/// off; both shells keep it wired and bound either way.
///
/// Owns everything the surface keeps for itself — the undo/redo
/// history, the list-continuation / auto-pairing editing rules
/// and the preview state — behind the
/// <see cref="IDocumentSurface"/> contract (SOLID review item
/// B1). The undo history hangs off the view-model's
/// MarkdownSource, not the text box: the TextBox's own undo stack
/// only records real key input (every programmatic edit here
/// assigns Text and records nothing there, and the desktop Edit
/// menu's undo/redo arrive as commands, not keys), and a BOUND
/// TextBox delivers its TextChanged notifications deferred —
/// measured in the headless probes: both insert notifications
/// arrived in one later dispatcher pass, after the undo command
/// had already run against an empty stack. The view-model raises
/// PropertyChanged synchronously in its setter, and every surface
/// edit flows through that one property, so the view forwards
/// those notifications to <see cref="NoteSourceChanged"/>.
/// Ctrl+Z / Ctrl+Y tunnel into the same stack, so keys and menu
/// commands can never disagree about what "undo" means.
/// </summary>
public sealed class NativeMarkdownSurfaceAdapter : IDocumentSurface
{
    private readonly TextBox _textBox;
    private readonly NativeWebView _previewWebView;
    private readonly Button _previewToggle;
    private readonly IDocumentSurfaceHost _host;
    private readonly Func<bool> _isWired;
    private readonly Func<bool> _isActive;

    // Whether the user flipped the pane to its read-only preview
    // half. The preview WebView's effective visibility also
    // depends on the surface being active and no modal prompt
    // being open — the view's surface-state matrix owns that
    // combination and reads this flag.
    private bool _previewOn;

    private readonly List<(string Text, int Caret)> _undoStack = [];
    private readonly List<(string Text, int Caret)> _redoStack = [];
    private string? _historyShadow;
    private bool _applyingHistory;
    private const int HistoryLimit = 100;

    public NativeMarkdownSurfaceAdapter(
        TextBox textBox,
        NativeWebView previewWebView,
        Button previewToggle,
        IDocumentSurfaceHost host,
        Func<bool> isWired,
        Func<bool> isActive)
    {
        _textBox = textBox;
        _previewWebView = previewWebView;
        _previewToggle = previewToggle;
        _host = host;
        _isWired = isWired;
        _isActive = isActive;

        // Editing rules (list continuation, auto-pairing): tunnel
        // handlers so they can intercept Enter and pair characters
        // before the TextBox applies them.
        _textBox.AddHandler(InputElement.KeyDownEvent, OnTextBoxKeyDown, RoutingStrategies.Tunnel);
        _textBox.AddHandler(InputElement.TextInputEvent, OnTextBoxTextInput, RoutingStrategies.Tunnel);

        // Tables phase 1: the caret moving in or out of a pipe
        // table flips the table-operation group's visibility.
        _textBox.PropertyChanged += OnTextBoxPropertyChanged;
    }

    /// <summary>
    /// The preview half flipped: the host view re-runs its
    /// surface-state matrix (pane / text box / preview visibility).
    /// </summary>
    public event EventHandler? PreviewStateChanged;

    /// <summary>Tables phase 1: raised when the caret enters or leaves a pipe table.</summary>
    public event EventHandler<bool>? TableStateChanged;

    private bool _lastInTable;

    public DocumentSurfaceKind Kind => DocumentSurfaceKind.NativeMarkdown;

    /// <summary>The source is bound into the view-model, so auto-save never waits on this surface.</summary>
    public bool IsReadyForAutoSave => true;

    /// <summary>Whether the caret currently sits inside a pipe table (pure source check, no page involved).</summary>
    public Task<bool> IsCaretInTableAsync()
        => Task.FromResult(MarkdownTableEditing.IsCaretInTable(
            _textBox.Text ?? string.Empty, _textBox.CaretIndex));

    /// <summary>Whether the surface is currently showing its read-only preview half.</summary>
    public bool IsPreviewOn => _previewOn;

    /// <summary>The bound text box already holds the document; nothing to push.</summary>
    public Task ApplyDocumentAsync() => Task.CompletedTask;

    /// <summary>Font size reaches the text box through its binding; there is no page to theme.</summary>
    public Task ApplyAppearanceAsync() => Task.CompletedTask;

    public Task OnDocumentReloadedAsync()
    {
        // A fresh document always lands on the editing half (the
        // preview is a deliberate detour), and its undo history
        // starts empty — undo must never reach back into the
        // previous document (or across a mode switch's
        // conversion, which also reloads).
        ResetHistory();
        if (_previewOn)
        {
            SetPreview(false);
        }

        return Task.CompletedTask;
    }

    /// <summary>The binding keeps the view-model's source current; nothing to pull.</summary>
    public Task PullContentForSaveAsync() => Task.CompletedTask;

    public Task ExecuteCommandAsync(string command)
    {
        // Insert commands, translated to Markdown source; undo /
        // redo go to the surface's own history stack (the desktop
        // Edit menu raises them on a native-surface host too —
        // Ctrl+Z alone is not the only route to them there).
        switch (command)
        {
            case EditorCommands.Focus:
                Dispatcher.UIThread.Post(() => _textBox.Focus());
                break;
            case EditorCommands.Divider:
                Insert("\n\n---\n\n");
                break;
            case EditorCommands.Code:
                Insert("\n```\n\n```\n", caretBack: 5);
                break;
            case EditorCommands.TableInsert:
                ApplyTableEdit(MarkdownTableEditing.TryInsertTable);
                break;
            case EditorCommands.TableRowAbove:
                ApplyTableEdit(MarkdownTableEditing.TryInsertRowAbove);
                break;
            case EditorCommands.TableRowBelow:
                ApplyTableEdit(MarkdownTableEditing.TryInsertRowBelow);
                break;
            case EditorCommands.TableColumnLeft:
                ApplyTableEdit(MarkdownTableEditing.TryInsertColumnLeft);
                break;
            case EditorCommands.TableColumnRight:
                ApplyTableEdit(MarkdownTableEditing.TryInsertColumnRight);
                break;
            case EditorCommands.TableRowDelete:
                ApplyTableEdit(MarkdownTableEditing.TryDeleteRow);
                break;
            case EditorCommands.TableColumnDelete:
                ApplyTableEdit(MarkdownTableEditing.TryDeleteColumn);
                break;
            case EditorCommands.TableDelete:
                ApplyTableEdit(MarkdownTableEditing.TryDeleteTable);
                break;
            case EditorCommands.Undo:
                Undo();
                break;
            case EditorCommands.Redo:
                Redo();
                break;
        }

        return Task.CompletedTask;
    }

    public Task InsertTextAsync(string text)
    {
        Insert(text);
        return Task.CompletedTask;
    }

    public Task InsertImageAsync(EditorImageInsertResult result)
    {
        // Markdown form of the same attachment insert: the stored
        // (relative) source, which the render pipeline resolves
        // exactly like the rich channel's data-shiguang-src.
        Insert($"![image]({result.StoredSource})");
        return Task.CompletedTask;
    }

    public Task InsertAttachmentAsync(EditorAttachmentInsertResult result)
    {
        Insert(DocumentSurfaceText.AttachmentMarkdown(result));
        return Task.CompletedTask;
    }

    /// <summary>No queued work exists on a bound surface.</summary>
    public void DropQueuedScripts()
    {
    }

    // ---- Preview half ------------------------------------------

    /// <summary>
    /// Flips the surface between its editing and preview halves.
    /// The preview document is rebuilt on every entry (the
    /// view-model's Markdig fragment for the current source, in
    /// the shared preview document with the active palette and
    /// editor font) and shown read-only; the source is never
    /// touched.
    /// </summary>
    public void SetPreview(bool on)
    {
        _previewOn = on;
        _previewToggle.Content = LocalizationService.Instance.GetString(
            on ? "Diary.Editor.Markdown.Edit" : "Diary.Editor.Markdown.Preview");
        if (on && _host.ViewModel is { } viewModel)
        {
            // The fragment renders lazily (image inlining + Markdig
            // over the whole document); build it only now that the
            // preview half is actually being shown.
            viewModel.EnsureMarkdownPreview();
            var document = HtmlDocumentBuilder.BuildPreviewDocument(
                viewModel.MarkdownPreviewFragment,
                _host.CurrentPalette,
                viewModel.SelectedFontFamily,
                viewModel.SelectedFontSize);
            _previewWebView.NavigateToString(document);
        }

        PreviewStateChanged?.Invoke(this, EventArgs.Empty);
        if (!on)
        {
            Dispatcher.UIThread.Post(() => _textBox.Focus());
        }
    }

    // ---- Toolbar actions ----------------------------------------

    /// <summary>
    /// Runs one of the surface's toolbar actions by name
    /// ("bold" / "italic" / "heading" / "bullet" / "quote" /
    /// "code" / "link" / "preview"). This is the entry point the
    /// mobile shell's merged keyboard-slim action bar uses while
    /// the view's own toolbar row is hidden: every action runs
    /// exactly the operation the built-in toolbar buttons run, so
    /// the editing semantics (selection handling, caret
    /// placement, focus return) are identical. No-op unless the
    /// native Markdown surface is the active document surface.
    /// </summary>
    public void ApplyToolbarAction(string action)
    {
        if (!_isActive())
        {
            return;
        }

        switch (action)
        {
            case "bold":
                ApplyBold();
                break;
            case "italic":
                ApplyItalic();
                break;
            case "heading":
                ApplyHeading();
                break;
            case "bullet":
                ApplyBullet();
                break;
            case "quote":
                ApplyQuote();
                break;
            case "code":
                ApplyCode();
                break;
            case "link":
                ApplyLink();
                break;
            case "preview":
                SetPreview(!_previewOn);
                break;
        }
    }

    public void ApplyBold()
        => ApplyResult(MarkdownTextEditing.WrapInline(
            _textBox.Text ?? string.Empty,
            _textBox.SelectionStart, _textBox.SelectionEnd,
            "**", LocalizationService.Instance.GetString("Diary.Editor.Tool.Bold")));

    public void ApplyItalic()
        => ApplyResult(MarkdownTextEditing.WrapInline(
            _textBox.Text ?? string.Empty,
            _textBox.SelectionStart, _textBox.SelectionEnd,
            "*", LocalizationService.Instance.GetString("Diary.Editor.Tool.Italic")));

    public void ApplyCode()
        => ApplyResult(MarkdownTextEditing.WrapInline(
            _textBox.Text ?? string.Empty,
            _textBox.SelectionStart, _textBox.SelectionEnd,
            "`", LocalizationService.Instance.GetString("Diary.Editor.Tool.Code")));

    public void ApplyLink()
        => ApplyResult(MarkdownTextEditing.MakeLink(
            _textBox.Text ?? string.Empty,
            _textBox.SelectionStart, _textBox.SelectionEnd,
            LocalizationService.Instance.GetString("Diary.Editor.Tool.Link"),
            "https://"));

    public void ApplyHeading()
        => ApplyCaretResult(MarkdownTextEditing.ApplyLinePrefix(
            _textBox.Text ?? string.Empty,
            _textBox.SelectionStart, _textBox.SelectionEnd,
            MarkdownTextEditing.LinePrefixKind.Heading));

    public void ApplyQuote()
        => ApplyCaretResult(MarkdownTextEditing.ApplyLinePrefix(
            _textBox.Text ?? string.Empty,
            _textBox.SelectionStart, _textBox.SelectionEnd,
            MarkdownTextEditing.LinePrefixKind.Quote));

    public void ApplyBullet()
        => ApplyCaretResult(MarkdownTextEditing.ApplyLinePrefix(
            _textBox.Text ?? string.Empty,
            _textBox.SelectionStart, _textBox.SelectionEnd,
            MarkdownTextEditing.LinePrefixKind.Bullet));

    // ---- Editing primitives --------------------------------------

    /// <summary>
    /// Inserts text at the text box's caret, replacing any
    /// selection. <paramref name="caretBack"/> moves the caret
    /// back from the end of the insertion (used to land inside a
    /// fenced code block's empty middle line).
    /// </summary>
    private void Insert(string text, int caretBack = 0)
    {
        var current = _textBox.Text ?? string.Empty;
        var start = Math.Clamp(_textBox.SelectionStart, 0, current.Length);
        var end = Math.Clamp(_textBox.SelectionEnd, start, current.Length);
        _textBox.Text = current[..start] + text + current[end..];
        var caret = start + text.Length - Math.Clamp(caretBack, 0, text.Length);
        _textBox.SelectionStart = caret;
        _textBox.SelectionEnd = caret;
        _textBox.Focus();
    }

    private void ApplyResult((string Text, int SelStart, int SelEnd) result)
    {
        _textBox.Text = result.Text;
        _textBox.SelectionStart = Math.Clamp(result.SelStart, 0, result.Text.Length);
        _textBox.SelectionEnd = Math.Clamp(result.SelEnd, 0, result.Text.Length);
        _textBox.Focus();
    }

    /// <summary>
    /// Runs one Markdown table source transform at the caret (tables
    /// phase 1): a no-op outside a table (the edit reports false),
    /// otherwise the source, caret and table state update together.
    /// The text assignment flows through the view-model binding, so
    /// the surface's undo history records the operation. The
    /// caret-driven state refresh is suppressed while the edit
    /// lands (Text then caret move would otherwise report the
    /// intermediate state) and runs once at the end.
    /// </summary>
    private delegate bool TableEdit(string text, int caret, out string newText, out int newCaret);

    private bool _suppressTableStateRefresh;

    private void ApplyTableEdit(TableEdit edit)
    {
        var current = _textBox.Text ?? string.Empty;
        var caret = Math.Clamp(_textBox.CaretIndex, 0, current.Length);
        if (!edit(current, caret, out var newText, out var newCaret))
        {
            return;
        }

        _suppressTableStateRefresh = true;
        try
        {
            _textBox.Text = newText;
            var clamped = Math.Clamp(newCaret, 0, newText.Length);
            _textBox.SelectionStart = clamped;
            _textBox.SelectionEnd = clamped;
            _textBox.Focus();
        }
        finally
        {
            _suppressTableStateRefresh = false;
        }

        RefreshTableState();
    }

    private void RefreshTableState()
    {
        var inTable = MarkdownTableEditing.IsCaretInTable(
            _textBox.Text ?? string.Empty, _textBox.CaretIndex);
        if (inTable == _lastInTable)
        {
            return;
        }

        _lastInTable = inTable;
        TableStateChanged?.Invoke(this, inTable);
    }

    private void OnTextBoxPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (!_suppressTableStateRefresh && e.Property == TextBox.CaretIndexProperty)
        {
            RefreshTableState();
        }
    }

    private void ApplyCaretResult((string Text, int Caret) result)
    {
        _textBox.Text = result.Text;
        var caret = Math.Clamp(result.Caret, 0, result.Text.Length);
        _textBox.SelectionStart = caret;
        _textBox.SelectionEnd = caret;
        _textBox.Focus();
    }

    private void OnTextBoxKeyDown(object? sender, KeyEventArgs e)
    {
        // Undo/redo keys go to the surface's own history (see the
        // class header): the TextBox's built-in stack knows
        // nothing of the programmatic edits, so letting it answer
        // Ctrl+Z would undo a different edit than the menu
        // command does.
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control) && e.Key == Key.Z)
        {
            e.Handled = true;
            if (e.KeyModifiers.HasFlag(KeyModifiers.Shift))
            {
                Redo();
            }
            else
            {
                Undo();
            }

            return;
        }

        if (e.KeyModifiers.HasFlag(KeyModifiers.Control) && e.Key == Key.Y)
        {
            e.Handled = true;
            Redo();
            return;
        }

        if (e.Key != Key.Enter || e.KeyModifiers != KeyModifiers.None)
        {
            return;
        }

        var text = _textBox.Text ?? string.Empty;
        if (MarkdownTextEditing.TryHandleEnter(text, _textBox.CaretIndex, out var newText, out var newCaret))
        {
            e.Handled = true;
            _textBox.Text = newText;
            _textBox.SelectionStart = newCaret;
            _textBox.SelectionEnd = newCaret;
        }
    }

    private void OnTextBoxTextInput(object? sender, TextInputEventArgs e)
    {
        if (e.Text is not { Length: 1 } typed)
        {
            return;
        }

        if (MarkdownTextEditing.TryAutoPair(
                _textBox.Text ?? string.Empty, _textBox.SelectionStart, _textBox.SelectionEnd, typed[0],
                out var newText, out var selStart, out var selEnd))
        {
            e.Handled = true;
            _textBox.Text = newText;
            _textBox.SelectionStart = selStart;
            _textBox.SelectionEnd = selEnd;
        }
    }

    // ---- Undo/redo history ---------------------------------------

    /// <summary>
    /// Clears the history for a new document. Runs from the
    /// view-model switch and from the reload notification, which
    /// the view-model raises AFTER the new source is already in
    /// place — so the load's own source change (recorded a moment
    /// earlier, before anyone knew a load was coming) is wiped
    /// here along with the previous document's history, and the
    /// shadow restarts at the loaded source.
    /// </summary>
    public void ResetHistory()
    {
        _undoStack.Clear();
        _redoStack.Clear();
        _historyShadow = _host.ViewModel?.MarkdownSource;
    }

    /// <summary>
    /// Records one source change (forwarded by the view from the
    /// view-model's MarkdownSource PropertyChanged): every change
    /// that is not a history application pushes the previous
    /// source.
    /// </summary>
    public void NoteSourceChanged()
    {
        if (!_isWired() || _host.ViewModel is null)
        {
            return;
        }

        var source = _host.ViewModel.MarkdownSource;
        if (_applyingHistory)
        {
            _historyShadow = source;
            return;
        }

        if (_historyShadow is not null && source != _historyShadow)
        {
            if (_undoStack.Count >= HistoryLimit)
            {
                _undoStack.RemoveAt(0);
            }

            _undoStack.Add((_historyShadow, _textBox.CaretIndex));
            _redoStack.Clear();
        }

        _historyShadow = source;
    }

    private void Undo()
    {
        if (_undoStack.Count == 0)
        {
            return;
        }

        var state = _undoStack[^1];
        _undoStack.RemoveAt(_undoStack.Count - 1);
        _redoStack.Add((_textBox.Text ?? string.Empty, _textBox.CaretIndex));
        ApplyHistoryState(state);
    }

    private void Redo()
    {
        if (_redoStack.Count == 0)
        {
            return;
        }

        var state = _redoStack[^1];
        _redoStack.RemoveAt(_redoStack.Count - 1);
        _undoStack.Add((_textBox.Text ?? string.Empty, _textBox.CaretIndex));
        ApplyHistoryState(state);
    }

    private void ApplyHistoryState((string Text, int Caret) state)
    {
        _applyingHistory = true;
        try
        {
            // The view-model first: its synchronous
            // PropertyChanged is what the recorder listens to, so
            // the application must land inside the flag's scope.
            // The text box is set as well so the surface and the
            // caret update now, not whenever the binding's
            // deferred pass gets to it (the binding then writes
            // the same value back — a no-op).
            if (_host.ViewModel is { } viewModel)
            {
                viewModel.MarkdownSource = state.Text;
            }

            _textBox.Text = state.Text;
            var caret = Math.Clamp(state.Caret, 0, state.Text.Length);
            _textBox.SelectionStart = caret;
            _textBox.SelectionEnd = caret;
        }
        finally
        {
            _applyingHistory = false;
            _historyShadow = state.Text;
        }

        _textBox.Focus();
    }
}

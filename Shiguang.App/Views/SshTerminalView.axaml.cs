using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.VisualTree;
using Shiguang.App.Services;
using Shiguang.App.ViewModels;
using Shiguang.Core.Ssh;
using Terminal.Pty;

namespace Shiguang.App.Views;

/// <summary>
/// The SSH terminal surface (B3). The terminal engine and the Android
/// input path are ported as a set from the device-proven spike:
///
/// - The TerminalControl is fed by a <see cref="TerminalPtyAdapter"/>
///   over the session's shell — the control never sees SSH.NET, and
///   the session layer never sees the control (plan risk R1: the swap
///   surface if the control is ever replaced is the adapter + this
///   view's control creation, nothing else).
/// - The control implements no text-input-method client, so on Android
///   the soft keyboard never opens for it. While a session is up, an
///   invisible proxy TextBox (a real IMM client) holds focus instead,
///   the keyboard is forced up through the platform service, and
///   everything typed is diffed out of the proxy's text and forwarded
///   to the PTY (see <see cref="OnImeProxyTextChanged"/>). Per the
///   user's ruling, tapping the terminal does NOT raise the keyboard —
///   the toolbar's Keyboard button (and the connect-time auto-show)
///   is the way in.
/// - Sticky Ctrl/Alt from the toolbar apply to the next typed
///   character exactly once, on both input paths (hardware keys via
///   tunnel interception, soft keys via the proxy diff).
/// </summary>
public partial class SshTerminalView : UserControl
{
    private SshTerminalViewModel? _viewModel;
    private TerminalPtyAdapter? _pendingAdapter;
    private bool _ctrlArmed;
    private bool _altArmed;
    private ToggleButton? _ctrlButton;
    private ToggleButton? _altButton;
    private readonly Terminal.Avalonia.TerminalControl Term;

    // ----- IME proxy (Android soft-keyboard input) -----
    // The proxy's content is one sentinel space plus whatever the IME
    // has committed; the sentinel guarantees that even a backspace on
    // an "empty" line deletes a character and thus raises TextChanged,
    // instead of vanishing into an empty buffer.
    private const string ImeSentinel = " ";
    private readonly TextBox ImeProxy;
    private string _imeProxyText = ImeSentinel;
    private bool _imeProxySyncing;

    public SshTerminalView()
    {
        InitializeComponent();

        // Terminal.Avalonia's documented substitution seam: the control
        // asks this factory for a connection when Start() is called. We
        // hand it the adapter over the session the view-model opened.
        // PtyFactory is init-only, hence the object initializer here.
        Term = new Terminal.Avalonia.TerminalControl
        {
            FontSize = 13,
            ShowSizeOnResize = true,
            FontFamily = new Avalonia.Media.FontFamily(
                "Cascadia Mono, Cascadia Code, Consolas, Menlo, DejaVu Sans Mono, monospace"),
            PtyFactory = _ => _pendingAdapter
                ?? throw new InvalidOperationException("No SSH session prepared."),
        };
        TermHost.Children.Add(Term);

        // The IME proxy overlays the terminal host invisibly: zero
        // opacity and no hit-testing, so mouse/touch still belong to
        // the terminal; it exists purely to hold focus and host the
        // IME's input connection on Android.
        ImeProxy = new TextBox
        {
            Text = ImeSentinel,
            CaretIndex = ImeSentinel.Length,
            Opacity = 0,
            IsHitTestVisible = false,
            AcceptsReturn = false,
            Width = 4,
            Height = 4,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Bottom,
        };
        TermHost.Children.Add(ImeProxy);
        ImeProxy.TextChanged += OnImeProxyTextChanged;
        ImeProxy.KeyDown += OnImeProxyKeyDown;

        BuildToolbar();

        // Sticky-modifier interception: tunnel phase, before the
        // terminal control itself sees the input.
        AddHandler(KeyDownEvent, OnTunnelKeyDown, RoutingStrategies.Tunnel);
        AddHandler(TextInputEvent, OnTunnelTextInput, RoutingStrategies.Tunnel);

        DataContextChanged += OnDataContextChanged;
        DetachedFromVisualTree += (_, _) => _viewModel?.HideKeyboard();
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_viewModel is not null)
        {
            _viewModel.SessionStarted -= OnSessionStarted;
            _viewModel.SessionEnded -= OnSessionEnded;
        }

        _viewModel = DataContext as SshTerminalViewModel;
        if (_viewModel is not null)
        {
            _viewModel.SessionStarted += OnSessionStarted;
            _viewModel.SessionEnded += OnSessionEnded;
        }
    }

    // ---------- session start / stop (driven by the view-model) ----------

    private void OnSessionStarted(ISshShellConnection connection)
    {
        _pendingAdapter = new TerminalPtyAdapter(connection);
        ResetImeProxy();
        Term.Start(new PtyOptions { Command = "shiguang-ssh", Columns = 80, Rows = 24 });
        FocusTerminalInput();
    }

    private void OnSessionEnded()
    {
        try
        {
            if (Term.IsRunning)
            {
                Term.Kill();
            }
        }
        catch
        {
            // Session already gone.
        }

        _pendingAdapter = null;
        DisarmModifiers();
        // Never leave the IME hanging over the page underneath.
        _viewModel?.HideKeyboard();
        ResetImeProxy();
    }

    // ---------- modifier toolbar ----------

    private void BuildToolbar()
    {
        AddKeyboardButton();
        AddKeyButton("Esc", "\u001b");
        AddKeyButton("Tab", "\t");
        _ctrlButton = AddToggleButton("Ctrl");
        _altButton = AddToggleButton("Alt");
        AddKeyButton("↑", "\u001b[A");
        AddKeyButton("↓", "\u001b[B");
        AddKeyButton("←", "\u001b[D");
        AddKeyButton("→", "\u001b[C");
        AddKeyButton("|", "|");
        AddKeyButton("/", "/");
        AddKeyButton("-", "-");
        AddKeyButton("~", "~");
        AddKeyButton("Home", "\u001b[H");
        AddKeyButton("End", "\u001b[F");
        AddKeyButton("PgUp", "\u001b[5~");
        AddKeyButton("PgDn", "\u001b[6~");
    }

    private void AddKeyboardButton()
    {
        var button = new Button { Content = "Keyboard", Padding = new Thickness(10, 4) };
        button.Click += (_, _) => FocusTerminalInput();
        ToolbarPanel.Children.Add(button);
    }

    private void AddKeyButton(string label, string sequence)
    {
        var button = new Button { Content = label, Padding = new Thickness(10, 4) };
        button.Click += (_, _) =>
        {
            Term.SendText(sequence);
            FocusTerminalInput();
        };
        ToolbarPanel.Children.Add(button);
    }

    private ToggleButton AddToggleButton(string label)
    {
        var button = new ToggleButton { Content = label, Padding = new Thickness(10, 4) };
        button.IsCheckedChanged += (_, _) =>
        {
            if (label == "Ctrl")
            {
                _ctrlArmed = button.IsChecked == true;
            }
            else
            {
                _altArmed = button.IsChecked == true;
            }

            FocusTerminalInput();
        };
        ToolbarPanel.Children.Add(button);
        return button;
    }

    private void DisarmModifiers()
    {
        _ctrlArmed = false;
        _altArmed = false;
        if (_ctrlButton != null)
        {
            _ctrlButton.IsChecked = false;
        }

        if (_altButton != null)
        {
            _altButton.IsChecked = false;
        }
    }

    // ---------- sticky modifier interception + desktop clipboard keys ----------

    private bool EventTargetsTerminal(RoutedEventArgs e)
    {
        if (_viewModel?.IsConnected != true)
        {
            return false;
        }

        // The IME proxy counts as a terminal input source: with a
        // modifier armed, its TextInput is intercepted here (and marked
        // handled, so the proxy never sees the text and cannot forward
        // it twice); unmodified input falls through to the proxy and is
        // forwarded by the TextChanged diff instead.
        return e.Source is Visual v
            && (ReferenceEquals(v, Term)
                || ReferenceEquals(v, ImeProxy)
                || v.FindAncestorOfType<Terminal.Avalonia.TerminalControl>() != null);
    }

    /// <summary>Sends user text to the PTY, applying an armed sticky
    /// Ctrl/Alt modifier exactly once. Shared by the tunnel interception
    /// (desktop / terminal-originated input) and the IME proxy diff
    /// (Android soft keyboard).</summary>
    private void SendUserText(string text)
    {
        if (_ctrlArmed && text.Length == 1 && char.IsLetter(text[0]))
        {
            var control = (char)(char.ToUpperInvariant(text[0]) - 'A' + 1);
            Term.SendText(control.ToString());
            DisarmModifiers();
        }
        else if (_altArmed)
        {
            Term.SendText("\u001b" + text);
            DisarmModifiers();
        }
        else
        {
            Term.SendText(text);
        }
    }

    private void OnTunnelTextInput(object? sender, TextInputEventArgs e)
    {
        if ((!_ctrlArmed && !_altArmed) || string.IsNullOrEmpty(e.Text) || !EventTargetsTerminal(e))
        {
            return;
        }

        SendUserText(e.Text);
        e.Handled = true;
    }

    private void OnTunnelKeyDown(object? sender, KeyEventArgs e)
    {
        // Desktop clipboard keys (plan §2.1 #7): Ctrl+Shift+C copies the
        // selection, Ctrl+Shift+V pastes — the plain Ctrl+C/V keep
        // their terminal meanings (SIGINT / literal-next). Only where
        // no soft-keyboard path exists; on Android these chords do not
        // occur.
        if (_viewModel?.CanShowKeyboard == false
            && _viewModel.IsConnected
            && e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift)
            && EventTargetsTerminal(e))
        {
            if (e.Key == Key.C)
            {
                Term.Copy();
                e.Handled = true;
                return;
            }

            if (e.Key == Key.V)
            {
                _ = Term.PasteFromClipboardAsync();
                e.Handled = true;
                return;
            }
        }

        if ((!_ctrlArmed && !_altArmed) || !EventTargetsTerminal(e))
        {
            return;
        }

        // Desktop path: soft keyboards mostly arrive as TextInput, but a
        // hardware key press while a modifier is armed lands here.
        if (_ctrlArmed && e.Key is >= Key.A and <= Key.Z && e.KeyModifiers == KeyModifiers.None)
        {
            var control = (char)(e.Key - Key.A + 1);
            Term.SendText(control.ToString());
            e.Handled = true;
            DisarmModifiers();
        }
        else if (_altArmed && e.Key is >= Key.A and <= Key.Z && e.KeyModifiers == KeyModifiers.None)
        {
            Term.SendText("\u001b" + (char)('a' + (e.Key - Key.A)));
            e.Handled = true;
            DisarmModifiers();
        }
    }

    // ---------- IME proxy input path (Android soft keyboard) ----------

    /// <summary>Gives input focus to whatever can actually receive text
    /// on this platform: on Android, the IME proxy plus a forced
    /// soft-keyboard show; elsewhere, the terminal itself (hardware
    /// keyboard path, unchanged).</summary>
    private void FocusTerminalInput()
    {
        if (_viewModel is null)
        {
            return;
        }

        if (_viewModel.CanShowKeyboard)
        {
            // The terminal itself must never hold focus on this
            // platform: it provides no text-input client, so the moment
            // a tap moves focus to it, the proxy loses the IME's input
            // connection and the keyboard collapses. All input arrives
            // via the proxy, so the terminal needs no focus at all —
            // its selection and scrolling are pointer-driven and
            // unaffected. Desktop never takes this branch.
            Term.Focusable = false;
            ImeProxy.Focus();
            _viewModel.ShowKeyboard();
        }
        else
        {
            Term.Focus();
        }
    }

    private void ResetImeProxy()
    {
        _imeProxySyncing = true;
        ImeProxy.Text = ImeSentinel;
        ImeProxy.CaretIndex = ImeSentinel.Length;
        _imeProxyText = ImeSentinel;
        _imeProxySyncing = false;
    }

    /// <summary>The proxy's text minus its sentinel prefix — i.e. what
    /// the IME has actually committed.</summary>
    private static string ShellText(string proxyText) =>
        proxyText.StartsWith(ImeSentinel, StringComparison.Ordinal)
            ? proxyText.Substring(ImeSentinel.Length)
            : proxyText;

    private static string NormalizeNewlines(string text) =>
        text.Replace("\r\n", "\r").Replace('\n', '\r');

    /// <summary>
    /// Forwards IME edits to the PTY by diffing the proxy's text
    /// against the last synced state: the common prefix is what the
    /// shell already has, every character removed past it becomes a
    /// DEL, and the appended suffix is sent as typed text. This one
    /// mechanism covers plain typing, IME composition commits (the
    /// composing letters are later replaced by the committed text,
    /// which diffs to backspaces + the final characters — the same
    /// edit sequence the user performed), and backspace, including
    /// backspace at an empty line: that deletes the sentinel itself,
    /// which is detected explicitly and re-armed after sending one
    /// DEL.
    /// </summary>
    private void OnImeProxyTextChanged(object? sender, TextChangedEventArgs e)
    {
        if (_imeProxySyncing || _viewModel?.IsConnected != true)
        {
            return;
        }

        var newText = ImeProxy.Text ?? "";
        var oldText = _imeProxyText;

        // Backspace at an empty line: the IME ate the sentinel.
        if (oldText == ImeSentinel && newText.Length == 0)
        {
            _imeProxyText = newText;
            Term.SendText("\u007f");
            ResetImeProxy();
            return;
        }

        var oldShell = ShellText(oldText);
        var newShell = ShellText(newText);
        var prefix = 0;
        var maxPrefix = Math.Min(oldShell.Length, newShell.Length);
        while (prefix < maxPrefix && oldShell[prefix] == newShell[prefix])
        {
            prefix++;
        }

        var removed = oldShell.Length - prefix;
        var appended = newShell.Substring(prefix);
        _imeProxyText = newText;

        for (var i = 0; i < removed; i++)
        {
            Term.SendText("\u007f");
        }

        if (appended.Length > 0)
        {
            SendUserText(NormalizeNewlines(appended));
        }

        // Whole buffer deleted (e.g. select-all + backspace): the
        // removals above already accounted for every real character;
        // restore the sentinel so the next backspace registers too.
        if (newText.Length == 0)
        {
            ResetImeProxy();
        }
    }

    /// <summary>
    /// Keys the IME delivers as key events rather than text edits.
    /// Backspace is deliberately *not* handled here: it always deletes
    /// a proxy character (the sentinel guarantees one exists), which
    /// the TextChanged diff forwards — handling it here too would send
    /// every backspace twice.
    /// </summary>
    private void OnImeProxyKeyDown(object? sender, KeyEventArgs e)
    {
        if (_viewModel?.IsConnected != true)
        {
            return;
        }

        switch (e.Key)
        {
            case Key.Return:
                Term.SendText("\r");
                e.Handled = true;
                break;
            case Key.Tab:
                Term.SendText("\t");
                e.Handled = true;
                break;
            case Key.Escape:
                Term.SendText("\u001b");
                e.Handled = true;
                break;
            case Key.Delete:
                // Forward-delete only at the very end of the buffer,
                // where the TextBox itself has nothing to delete; a
                // mid-buffer Delete edits the text and is forwarded by
                // the TextChanged diff instead.
                if (ImeProxy.CaretIndex >= (ImeProxy.Text?.Length ?? 0))
                {
                    Term.SendText("\u001b[3~");
                    e.Handled = true;
                }

                break;
        }
    }
}

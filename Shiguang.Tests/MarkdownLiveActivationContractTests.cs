using Shiguang.App.Views;

namespace Shiguang.Tests;

/// <summary>
/// Markdown live-render — activation/focus contract tests for the
/// shipped editor shell. The soft keyboard itself is device behaviour
/// and cannot be observed from the sandbox; what CAN be pinned here
/// is the exact property the on-device IME depends on (and whose
/// absence shipped as the "MD mode never raises the keyboard"
/// defect):
///
/// Android WebView raises the soft keyboard only when the node that
/// received the pointer gesture itself becomes the focused editable
/// node — the rich channel works because #editor is contenteditable
/// from page load. The first MD implementation instead created a
/// fresh element, replaceWith()ed the tapped block mid-gesture and
/// focus()ed the replacement: DOM focus moved (the block looked
/// active; desktop has no soft keyboard so nothing noticed), but the
/// IME stayed hidden. These tests pin the shipped shell to the
/// in-place activation contract so the pattern cannot regress.
/// </summary>
public sealed class MarkdownLiveActivationContractTests
{
    private static string Shell() => EditorShell.LoadShellHtml();

    /// <summary>
    /// Extracts one top-level function body from the shipped shell
    /// script (the shell's functions are consistently formatted, so
    /// the next "\n  function " at the same indent ends the body).
    /// </summary>
    private static string FunctionBody(string shell, string signature)
    {
        var start = shell.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Function '{signature}' not found in the shipped shell.");
        var end = shell.IndexOf("\n  function ", start + signature.Length, StringComparison.Ordinal);
        Assert.True(end > start, $"Function '{signature}' is not terminated as expected.");
        return shell[start..end];
    }

    [Fact]
    public void MdActivate_NeverReplacesTheTappedElement()
    {
        var body = FunctionBody(Shell(), "function mdActivate(");
        Assert.DoesNotContain("replaceWith", body, StringComparison.Ordinal);
        Assert.DoesNotContain("createElement", body, StringComparison.Ordinal);
    }

    [Fact]
    public void MdActivate_MutatesTheExistingElementEditableAndFocusesIt()
    {
        var body = FunctionBody(Shell(), "function mdActivate(");
        // The block's own element is flipped editable in place and
        // that same element is focused — the rich channel's
        // tap-to-focus mechanism, not a programmatic focus of a
        // substitute node.
        Assert.Contains("mdMakeEditable(el)", body, StringComparison.Ordinal);
        Assert.Contains("el.focus()", body, StringComparison.Ordinal);
        Assert.Contains("el.classList.add('sg-md-active')", body, StringComparison.Ordinal);
    }

    [Fact]
    public void MdMakeEditable_PrefersPlaintextOnly_AndFallsBackWhenUnsupported()
    {
        var body = FunctionBody(Shell(), "function mdMakeEditable(");
        var plaintext = body.IndexOf("'plaintext-only'", StringComparison.Ordinal);
        var fallback = body.IndexOf("setAttribute('contenteditable', 'true')", StringComparison.Ordinal);
        Assert.True(plaintext >= 0, "mdMakeEditable must try plaintext-only.");
        Assert.Contains("isContentEditable", body, StringComparison.Ordinal);
        Assert.True(fallback > plaintext,
            "The plain-contenteditable fallback (design §2.3) must come after the plaintext-only attempt.");
    }

    [Fact]
    public void MdBlocks_StillStartNonEditable_SoTheProjectionModelHolds()
    {
        // Guard against "fixing" the keyboard by making every block
        // editable up front: rendered blocks are a projection and
        // must stay non-editable until activated.
        var body = FunctionBody(Shell(), "function mdMakeBlockElement(");
        Assert.Contains("setAttribute('contenteditable', 'false')", body, StringComparison.Ordinal);
    }

    /// <summary>
    /// Extracts one mdRoot event-listener body from the shipped shell
    /// script (the next listener registration at the same indent ends
    /// the body).
    /// </summary>
    private static string ListenerBody(string shell, string registration)
    {
        var start = shell.IndexOf(registration, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Listener '{registration}' not found in the shipped shell.");
        var end = shell.IndexOf("\n  mdRoot.addEventListener(", start + registration.Length, StringComparison.Ordinal);
        Assert.True(end > start, $"Listener '{registration}' is not terminated as expected.");
        return shell[start..end];
    }

    [Fact]
    public void MdBlockStyle_KeepsEmptyBlocksHittable_WithMinHeight()
    {
        // The empty-document defect (final-acceptance patch): an
        // empty document splits into ONE empty paragraph block, and
        // a block style without a minimum height collapses it to
        // zero height — no pointer target exists anywhere in the
        // document area, so activation can never fire. That — not
        // the IME — is what the three failed keyboard rounds were
        // actually hitting on the "new blank entry" test path.
        var shell = Shell();
        var ruleStart = shell.IndexOf("#md-editor .sg-md-block {", StringComparison.Ordinal);
        Assert.True(ruleStart >= 0, "The .sg-md-block rule was not found in the shipped shell.");
        var ruleEnd = shell.IndexOf('}', ruleStart);
        Assert.True(ruleEnd > ruleStart, "The .sg-md-block rule is not terminated as expected.");
        var rule = shell[ruleStart..ruleEnd];
        Assert.Contains("min-height", rule, StringComparison.Ordinal);
    }

    [Fact]
    public void MdPointerDown_RootAreaClick_FallsIntoTheLastBlock()
    {
        // Companion to the min-height fix: most of an empty page is
        // root area, not block. A pointerdown that hits no block
        // must fall into the last block (at its end) instead of
        // silently returning, or activation stays unreachable on
        // exactly the path that shipped broken.
        var body = ListenerBody(Shell(), "mdRoot.addEventListener('pointerdown'");
        Assert.Contains("md.blocks[md.blocks.length - 1]", body, StringComparison.Ordinal);
        Assert.Contains("mdActivate(last", body, StringComparison.Ordinal);
    }
}

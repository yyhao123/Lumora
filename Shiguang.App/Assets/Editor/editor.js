// Shiguang WebView diary editor — the JavaScript half of the editor
// bridge. This file is an embedded resource (Assets/Editor/editor.js),
// inlined into editor.html by EditorShell at load time; desktop and
// mobile load the exact same shell.
//
// Bridge protocol: the two tables below are the JS mirror of
// EditorBridgeProtocol.cs (EditorBridgeMessages / EditorCommands in
// Shiguang.App/Views). They are the whole C# <-> JS contract — keep
// both sides in sync in the same change; never hard-code a message
// type or command name anywhere else.
//
// Command dispatch is table-driven on both sides: exec() looks the
// command up in ExecHandlers, and the C# view invokes the host
// functions below through EditorScript (JSON-encoded arguments, no
// hand-built quoting). Adding a command means: one const in each
// table + one ExecHandlers entry here. Nothing else changes.

(() => {
  const editor = document.getElementById('editor');

  const BridgeMessage = {
    Ready: 'ready',
    ContentChanged: 'content-changed',
    PasteImage: 'paste-image',
    DropImage: 'drop-image',
    SelectionState: 'selection-state',
    AttachmentOpen: 'attachment-open'
  };
  const EditorCommand = {
    Undo: 'undo',
    Redo: 'redo',
    Heading: 'heading',
    Bold: 'bold',
    Italic: 'italic',
    Strike: 'strike',
    Bullet: 'bullet',
    Numbered: 'numbered',
    Quote: 'quote',
    Code: 'code',
    Divider: 'divider'
  };

  function postMessage(message) {
    const payload = JSON.stringify(message);
    if (typeof invokeCSharpAction === 'function') {
      invokeCSharpAction(payload);
      return;
    }
    if (window.chrome && window.chrome.webview && window.chrome.webview.postMessage) {
      window.chrome.webview.postMessage(payload);
      return;
    }
    if (window.external && window.external.sendMessage) {
      window.external.sendMessage(payload);
      return;
    }
    if (window.webkit && window.webkit.messageHandlers && window.webkit.messageHandlers.webview) {
      window.webkit.messageHandlers.webview.postMessage(payload);
    }
  }

  function ensureDocumentShape() {
    if (!editor.innerHTML || editor.innerHTML === '<br>') {
      editor.innerHTML = '<p><br></p>';
    }
  }

  function notifyChange() {
    ensureDocumentShape();
    postMessage({ type: BridgeMessage.ContentChanged, html: editor.innerHTML });
  }

  function findAncestorTag(node, tags) {
    let current = node && node.nodeType === Node.TEXT_NODE ? node.parentElement : node;
    while (current && current !== editor) {
      if (current.tagName && tags.includes(current.tagName.toLowerCase())) {
        return current.tagName.toLowerCase();
      }
      current = current.parentElement;
    }
    return null;
  }

  function notifySelectionState() {
    const selection = document.getSelection();
    const anchor = selection && selection.anchorNode ? selection.anchorNode : editor;
    const blockTag = findAncestorTag(anchor, ['h1', 'h2', 'h3', 'blockquote', 'pre', 'li']);
    const listAncestor = findAncestorTag(anchor, ['ul', 'ol']);

    postMessage({
      type: BridgeMessage.SelectionState,
      selectionState: {
        heading: blockTag === 'h1' || blockTag === 'h2' || blockTag === 'h3',
        bold: document.queryCommandState('bold'),
        italic: document.queryCommandState('italic'),
        strike: document.queryCommandState('strikeThrough'),
        bullet: listAncestor === 'ul',
        numbered: listAncestor === 'ol',
        quote: blockTag === 'blockquote',
        code: blockTag === 'pre'
      }
    });
  }

  function decodeBase64(value) {
    return decodeURIComponent(escape(window.atob(value)));
  }

  // The exec() command table: one handler per EditorCommand value.
  // Unknown commands are ignored by exec() (the C# side fails silently
  // the same way for unknown message types) — a drift between the
  // tables shows up as a dead button, never as a crash.
  const ExecHandlers = {
    [EditorCommand.Undo]: () => document.execCommand('undo'),
    [EditorCommand.Redo]: () => document.execCommand('redo'),
    [EditorCommand.Heading]: () => document.execCommand('formatBlock', false, 'h2'),
    [EditorCommand.Bold]: () => document.execCommand('bold'),
    [EditorCommand.Italic]: () => document.execCommand('italic'),
    [EditorCommand.Strike]: () => document.execCommand('strikeThrough'),
    [EditorCommand.Bullet]: () => document.execCommand('insertUnorderedList'),
    [EditorCommand.Numbered]: () => document.execCommand('insertOrderedList'),
    [EditorCommand.Quote]: () => document.execCommand('formatBlock', false, 'blockquote'),
    [EditorCommand.Code]: () => document.execCommand('insertHTML', false, '<pre><code>code</code></pre><p><br></p>'),
    [EditorCommand.Divider]: () => document.execCommand('insertHTML', false, '<hr /><p><br></p>')
  };

  // The host-callable surface. C# invokes exactly these functions,
  // always through EditorScript (EditorScript.cs) — the two registries
  // are the whole C# -> JS contract.
  window.shiguang = {
    setContentFromBase64(value) {
      editor.innerHTML = decodeBase64(value) || '<p><br></p>';
      ensureDocumentShape();
    },
    getContent() {
      ensureDocumentShape();
      return editor.innerHTML;
    },
    setAppearance(fontFamily, fontSize) {
      const family = fontFamily === 'Default'
        ? '"Segoe UI", "Microsoft YaHei UI", sans-serif'
        : fontFamily;
      editor.style.fontFamily = family;
      editor.style.fontSize = `${fontSize}px`;
    },
    setTheme(theme) {
      // Global theme sync (Phase 2 package F): the host pushes the
      // active palette as a JSON object; each known key maps to one
      // CSS variable in editor.html. Unknown keys are ignored.
      if (!theme || typeof theme !== 'object') {
        return;
      }
      const variables = {
        background: '--sg-bg',
        foreground: '--sg-fg',
        muted: '--sg-muted',
        accent: '--sg-accent',
        codeBackground: '--sg-code-bg',
        codeBorder: '--sg-code-border',
        divider: '--sg-divider'
      };
      const style = document.documentElement.style;
      Object.keys(variables).forEach(key => {
        if (typeof theme[key] === 'string' && theme[key]) {
          style.setProperty(variables[key], theme[key]);
        }
      });
    },
    exec(command) {
      editor.focus();
      const handler = ExecHandlers[command];
      if (handler) {
        handler();
      }
      notifyChange();
      notifySelectionState();
    },
    insertText(text) {
      editor.focus();
      if (!document.execCommand('insertText', false, text)) {
        const escaped = text.replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;');
        document.execCommand('insertHTML', false, escaped);
      }
      notifyChange();
      notifySelectionState();
    },
    insertImage(url, alt, storedSource) {
      editor.focus();
      const storedAttribute = storedSource ? ` data-shiguang-src="${storedSource}"` : '';
      document.execCommand('insertHTML', false, `<p><img src="${url}"${storedAttribute} alt="${alt || 'image'}" /></p><p><br></p>`);
      notifyChange();
      notifySelectionState();
    },
    insertAttachment(id, name, sizeText, href) {
      editor.focus();
      const escapeHtml = value => String(value)
        .replace(/&/g, '&amp;')
        .replace(/</g, '&lt;')
        .replace(/>/g, '&gt;')
        .replace(/"/g, '&quot;');
      const label = sizeText ? `${escapeHtml(name)}（${escapeHtml(sizeText)}）` : escapeHtml(name);
      document.execCommand('insertHTML', false,
        `<p><a class="shiguang-attachment" data-shiguang-attachment="${escapeHtml(id)}" href="${escapeHtml(href)}">${label}</a></p><p><br></p>`);
      notifyChange();
      notifySelectionState();
    }
  };

  // Attachment cards are anchors, but following the href inside the
  // WebView goes nowhere (the stored path is relative to the data
  // directory, not to this page): hand the tap to C# instead, which
  // opens the file through the platform seam.
  editor.addEventListener('click', event => {
    const target = event.target;
    const card = target && target.closest ? target.closest('a.shiguang-attachment') : null;
    if (!card) {
      return;
    }

    event.preventDefault();
    postMessage({
      type: BridgeMessage.AttachmentOpen,
      attachmentId: card.getAttribute('data-shiguang-attachment') || ''
    });
  });
  editor.addEventListener('input', notifyChange);
  editor.addEventListener('keyup', notifySelectionState);
  editor.addEventListener('mouseup', notifySelectionState);
  editor.addEventListener('focus', notifySelectionState);
  document.addEventListener('selectionchange', () => {
    if (document.activeElement === editor) {
      notifySelectionState();
    }
  });
  editor.addEventListener('paste', event => {
    const items = event.clipboardData ? Array.from(event.clipboardData.items || []) : [];
    const imageItem = items.find(item => item.type && item.type.startsWith('image/'));
    if (!imageItem) {
      return;
    }

    event.preventDefault();
    const file = imageItem.getAsFile();
    if (!file) {
      postMessage({ type: BridgeMessage.PasteImage });
      return;
    }

    const reader = new FileReader();
    reader.onload = () => postMessage({ type: BridgeMessage.PasteImage, dataUrl: reader.result, mimeType: file.type });
    reader.readAsDataURL(file);
  });
  editor.addEventListener('dragenter', event => {
    event.preventDefault();
    editor.classList.add('dragover');
  });
  editor.addEventListener('dragover', event => {
    event.preventDefault();
    editor.classList.add('dragover');
  });
  editor.addEventListener('dragleave', event => {
    if (event.target === editor) {
      editor.classList.remove('dragover');
    }
  });
  editor.addEventListener('drop', event => {
    event.preventDefault();
    editor.classList.remove('dragover');
    const files = event.dataTransfer ? Array.from(event.dataTransfer.files || []) : [];
    const imageFile = files.find(file => file.type && file.type.startsWith('image/'));
    if (!imageFile) {
      return;
    }

    const reader = new FileReader();
    reader.onload = () => postMessage({ type: BridgeMessage.DropImage, dataUrl: reader.result, mimeType: imageFile.type });
    reader.readAsDataURL(imageFile);
  });

  ensureDocumentShape();
  postMessage({ type: BridgeMessage.Ready });
  notifySelectionState();
})();

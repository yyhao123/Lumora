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
    Focus: 'focus',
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
    Divider: 'divider',
    TableInsert: 'insert-table',
    TableRowAbove: 'insert-table-row-above',
    TableRowBelow: 'insert-table-row-below',
    TableColumnLeft: 'insert-table-column-left',
    TableColumnRight: 'insert-table-column-right',
    TableRowDelete: 'delete-table-row',
    TableColumnDelete: 'delete-table-column',
    TableDelete: 'delete-table'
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
        code: blockTag === 'pre',
        inTable: findAncestorTag(anchor, ['table']) !== null
      }
    });
  }

  function decodeBase64(value) {
    return decodeURIComponent(escape(window.atob(value)));
  }

  // ---- Tables (phase 1) ------------------------------------------
  // Row/column/delete operations are direct DOM edits (there is no
  // execCommand for them), so they are NOT on execCommand's undo
  // stack: Ctrl+Z after one undoes the last text edit instead.
  // The change notification still fires (exec() calls
  // notifyChange), so auto-save always takes the current DOM and
  // no data is lost — the difference is behaviour, stated, not
  // hidden. InsertTable uses insertHTML, which IS undoable.
  function caretCell() {
    const selection = document.getSelection();
    if (!selection || !selection.anchorNode) {
      return null;
    }
    let node = selection.anchorNode.nodeType === Node.TEXT_NODE
      ? selection.anchorNode.parentElement
      : selection.anchorNode;
    while (node && node !== editor) {
      if (node.tagName === 'TD' || node.tagName === 'TH') {
        return node;
      }
      node = node.parentElement;
    }
    return null;
  }

  function placeCaretAtStart(node) {
    const range = document.createRange();
    range.selectNodeContents(node);
    range.collapse(true);
    const selection = document.getSelection();
    selection.removeAllRanges();
    selection.addRange(range);
  }

  function emptyRowLike(row) {
    const clone = row.cloneNode(false);
    Array.from(row.cells).forEach(() => {
      const cell = document.createElement('td');
      cell.innerHTML = '<br>';
      clone.appendChild(cell);
    });
    return clone;
  }

  function insertTableRow(above) {
    const cell = caretCell();
    if (!cell) {
      return;
    }
    const row = cell.parentElement;
    const fresh = emptyRowLike(row);
    if (above) {
      row.parentElement.insertBefore(fresh, row);
    } else {
      row.parentElement.insertBefore(fresh, row.nextSibling);
    }
    placeCaretAtStart(fresh.cells[0]);
  }

  function insertTableColumn(left) {
    const cell = caretCell();
    if (!cell) {
      return;
    }
    const index = cell.cellIndex;
    const table = cell.closest('table');
    Array.from(table.rows).forEach(row => {
      const fresh = document.createElement(row.cells[0].tagName === 'TH' && row.rowIndex === 0 ? 'th' : 'td');
      fresh.innerHTML = '<br>';
      const anchor = row.cells[index];
      if (left) {
        row.insertBefore(fresh, anchor);
      } else {
        row.insertBefore(fresh, anchor ? anchor.nextSibling : null);
      }
    });
    const target = table.rows[cell.parentElement.rowIndex].cells[left ? index : index + 1];
    if (target) {
      placeCaretAtStart(target);
    }
  }

  function deleteTableRow() {
    const cell = caretCell();
    if (!cell) {
      return;
    }
    const row = cell.parentElement;
    const table = cell.closest('table');
    const rowIndex = row.rowIndex;
    row.remove();
    if (table.rows.length === 0) {
      removeTable(table);
      return;
    }
    const survivor = table.rows[Math.min(rowIndex, table.rows.length - 1)];
    if (survivor && survivor.cells[0]) {
      placeCaretAtStart(survivor.cells[0]);
    }
  }

  function deleteTableColumn() {
    const cell = caretCell();
    if (!cell) {
      return;
    }
    const index = cell.cellIndex;
    const table = cell.closest('table');
    Array.from(table.rows).forEach(row => {
      if (row.cells[index]) {
        row.cells[index].remove();
      }
    });
    if (table.rows.length === 0 || table.rows[0].cells.length === 0) {
      removeTable(table);
      return;
    }
    const row = table.rows[cell.parentElement.rowIndex] || table.rows[table.rows.length - 1];
    const survivor = row.cells[Math.min(index, row.cells.length - 1)];
    if (survivor) {
      placeCaretAtStart(survivor);
    }
  }

  function removeTable(table) {
    // Leave an empty paragraph where the table was so the caret
    // has somewhere to land (and the document keeps its shape).
    const paragraph = document.createElement('p');
    paragraph.innerHTML = '<br>';
    table.parentElement.insertBefore(paragraph, table);
    table.remove();
    placeCaretAtStart(paragraph);
  }

  function insertTable() {
    const cells = '<td><br></td><td><br></td><td><br></td>';
    const row = `<tr>${cells}</tr>`;
    document.execCommand('insertHTML', false,
      `<table><tbody><tr><td id="__sg_table_anchor__"><br></td><td><br></td><td><br></td></tr>${row}${row}</tbody></table><p><br></p>`);
    const anchor = editor.querySelector('#__sg_table_anchor__');
    if (anchor) {
      anchor.removeAttribute('id');
      placeCaretAtStart(anchor);
    }
  }

  // Tab inside a table cell moves between cells instead of leaving
  // the editor; Tab in the last cell appends a row (the common
  // editor behaviour). Shift+Tab moves backwards.
  function handleTableTab(event) {
    const cell = caretCell();
    if (!cell) {
      return false;
    }
    event.preventDefault();
    const table = cell.closest('table');
    const cells = Array.from(table.querySelectorAll('td, th'));
    const index = cells.indexOf(cell);
    if (event.shiftKey) {
      if (index > 0) {
        placeCaretAtStart(cells[index - 1]);
      }
      return true;
    }
    if (index < cells.length - 1) {
      placeCaretAtStart(cells[index + 1]);
      return true;
    }
    const lastRow = table.rows[table.rows.length - 1];
    const fresh = emptyRowLike(lastRow);
    lastRow.parentElement.appendChild(fresh);
    placeCaretAtStart(fresh.cells[0]);
    return true;
  }

  // The exec() command table: one handler per EditorCommand value.
  // Unknown commands are ignored by exec() (the C# side fails silently
  // the same way for unknown message types) — a drift between the
  // tables shows up as a dead button, never as a crash.
  const ExecHandlers = {
    [EditorCommand.Focus]: () => editor.focus(),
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
    [EditorCommand.Divider]: () => document.execCommand('insertHTML', false, '<hr /><p><br></p>'),
    [EditorCommand.TableInsert]: () => insertTable(),
    [EditorCommand.TableRowAbove]: () => insertTableRow(true),
    [EditorCommand.TableRowBelow]: () => insertTableRow(false),
    [EditorCommand.TableColumnLeft]: () => insertTableColumn(true),
    [EditorCommand.TableColumnRight]: () => insertTableColumn(false),
    [EditorCommand.TableRowDelete]: () => deleteTableRow(),
    [EditorCommand.TableColumnDelete]: () => deleteTableColumn(),
    [EditorCommand.TableDelete]: () => {
      const cell = caretCell();
      if (cell) {
        removeTable(cell.closest('table'));
      }
    }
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
    isCaretInTable() {
      return caretCell() !== null;
    },
    setAppearance(fontFamily, fontSize) {
      const family = fontFamily === 'Default'
        ? '"LXGW WenKai", "Microsoft YaHei UI", "PingFang SC", "Noto Sans CJK SC", sans-serif'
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
  editor.addEventListener('keydown', event => {
    if (event.key === 'Tab' && handleTableTab(event)) {
      notifyChange();
      notifySelectionState();
    }
  });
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

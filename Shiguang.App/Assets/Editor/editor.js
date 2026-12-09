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
// __MD_CORE_BEGIN__
// Shiguang MD channel core — pure functions only (no DOM, no host
// access), shared by the editor shell and the Jint-driven logic tests
// (Shiguang.Tests extracts exactly this marked section from the
// shipped shell and executes it). Everything here operates on the
// Markdown source string, which is the single source of truth: every
// edit is a splice over the ACTIVE block's range, and untouched block
// ranges are never rewritten (design red lines 1-2).
var ShiguangMdCore = (() => {
  // FNV-1a 64-bit over UTF-16 code units (low byte then high byte of
  // each unit). The C# mirror (Fnv1a64 in Shiguang.Core) iterates the
  // same code units, so both sides agree bit for bit. Returned as a
  // zero-padded 16-char lowercase hex string.
  const FNV_OFFSET = 0xcbf29ce484222325n;
  const FNV_PRIME = 0x100000001b3n;
  const FNV_MASK = 0xffffffffffffffffn;
  function fnv1a64(text) {
    let hash = FNV_OFFSET;
    for (let i = 0; i < text.length; i++) {
      const unit = text.charCodeAt(i);
      hash = hash ^ BigInt(unit & 0xff);
      hash = (hash * FNV_PRIME) & FNV_MASK;
      hash = hash ^ BigInt((unit >> 8) & 0xff);
      hash = (hash * FNV_PRIME) & FNV_MASK;
    }
    return hash.toString(16).padStart(16, '0');
  }

  // Split the source into lines with absolute offsets. A line includes
  // its trailing '\n' (except possibly the last one).
  function scanLines(source) {
    const lines = [];
    let start = 0;
    for (let i = 0; i < source.length; i++) {
      if (source[i] === '\n') {
        lines.push({ start, end: i + 1, text: source.slice(start, i) });
        start = i + 1;
      }
    }
    if (start < source.length || source.length === 0) {
      lines.push({ start, end: source.length, text: source.slice(start) });
    }
    return lines;
  }

  const RE_BLANK = /^\s*$/;
  const RE_FENCE = /^ {0,3}(`{3,}|~{3,})/;
  const RE_HEADING = /^ {0,3}#{1,6}(\s|$)/;
  const RE_HR = /^ {0,3}([-*_])(\s*\1){2,}\s*$/;
  const RE_QUOTE = /^ {0,3}>/;
  const RE_LIST = /^ {0,3}([-*+]|\d{1,9}[.)])\s/;
  const RE_TABLE_SEP = /^ {0,3}\|?[\s:|-]*-[\s:|-]*\|?\s*$/;

  function isTableStart(lines, i) {
    return i + 1 < lines.length
      && lines[i].text.includes('|')
      && RE_TABLE_SEP.test(lines[i + 1].text)
      && lines[i + 1].text.includes('|');
  }

  // Which block kind a non-blank line opens when it interrupts the
  // block currently being accumulated ('paragraph' = keep going).
  function openerType(lines, i) {
    const text = lines[i].text;
    if (RE_FENCE.test(text)) return 'fence';
    if (RE_HEADING.test(text)) return 'heading';
    if (RE_HR.test(text)) return 'hr';
    if (RE_QUOTE.test(text)) return 'quote';
    if (isTableStart(lines, i)) return 'table';
    if (RE_LIST.test(text)) return 'list';
    return 'paragraph';
  }

  // Line-scanning state machine (design §2.1). Blank lines belong to
  // the tail of the preceding block; leading blanks belong to the
  // first block. Returns [{type, start, end, contentEnd}] with
  // end/contentEnd absolute offsets; contentEnd excludes the trailing
  // blank-line tail, so splice ranges [start, contentEnd) never touch
  // the separators between blocks.
  function splitBlocks(source) {
    const lines = scanLines(source);
    const blocks = [];
    let i = 0;
    // Leading blank lines attach to the first block's head.
    let pendingStart = 0;
    while (i < lines.length && RE_BLANK.test(lines[i].text)) i++;
    if (i >= lines.length) {
      return [{ type: 'paragraph', start: 0, end: source.length, contentEnd: source.length }];
    }
    pendingStart = 0; // first block starts at 0, absorbing leading blanks
    while (i < lines.length) {
      const startLine = i;
      const type = openerType(lines, i);
      let lastContent = i; // last non-blank line index of this block
      if (type === 'fence') {
        const marker = lines[i].text.match(RE_FENCE)[1];
        const closeRe = new RegExp('^ {0,3}' + (marker[0] === '`' ? '`{3,}\\s*$' : '~{3,}\\s*$'));
        i++;
        while (i < lines.length && !closeRe.test(lines[i].text)) i++;
        if (i < lines.length) i++; // the closing fence line itself
        lastContent = i - 1;
      } else if (type === 'heading' || type === 'hr') {
        i++;
        lastContent = startLine;
      } else if (type === 'table') {
        i += 2; // header + separator
        while (i < lines.length && !RE_BLANK.test(lines[i].text) && lines[i].text.includes('|')) i++;
        lastContent = i - 1;
      } else if (type === 'quote') {
        i++;
        while (i < lines.length && !RE_BLANK.test(lines[i].text)) {
          // Lazy continuation lines belong to the quote; a line that
          // opens a different top-level block ends it.
          if (!RE_QUOTE.test(lines[i].text) && openerType(lines, i) !== 'paragraph') break;
          i++;
        }
        lastContent = i - 1;
      } else if (type === 'list') {
        i++;
        while (i < lines.length && !RE_BLANK.test(lines[i].text)) i++;
        lastContent = i - 1;
        // Loose list: blank lines followed by another top-level list
        // item keep the same block (the blanks become interior).
        let j = i;
        while (j < lines.length && RE_BLANK.test(lines[j].text)) j++;
        while (j < lines.length && RE_LIST.test(lines[j].text)) {
          i = j + 1;
          while (i < lines.length && !RE_BLANK.test(lines[i].text)) i++;
          lastContent = i - 1;
          j = i;
          while (j < lines.length && RE_BLANK.test(lines[j].text)) j++;
        }
      } else {
        // Paragraph / HTML block: consume until a blank line or a
        // line that opens another block kind.
        i++;
        while (i < lines.length && !RE_BLANK.test(lines[i].text) && openerType(lines, i) === 'paragraph') i++;
        lastContent = i - 1;
      }
      // Trailing blank lines belong to this block's tail.
      let endLine = lastContent + 1;
      let j = endLine;
      while (j < lines.length && RE_BLANK.test(lines[j].text)) j++;
      // ...unless they were already consumed as list interior; the
      // tail is everything up to the next block's first line.
      endLine = j;
      const start = startLine === 0 && blocks.length === 0 ? pendingStart : lines[startLine].start;
      const contentEnd = lines[lastContent].end;
      const end = endLine < lines.length ? lines[endLine].start : source.length;
      blocks.push({ type, start, end, contentEnd });
      i = endLine;
    }
    return blocks;
  }

  // Assign session ids to blocks: ids of surviving blocks are kept by
  // maximal interval overlap with the previous indexing, so render
  // caches and DOM nodes can be reused across edits (design §2.1).
  function assignIds(blocks, previous, nextId) {
    const used = new Set();
    const out = blocks.map(block => {
      let best = null;
      let bestOverlap = 0;
      for (const prev of previous) {
        if (used.has(prev.id)) continue;
        const overlap = Math.min(block.end, prev.end) - Math.max(block.start, prev.start);
        if (overlap > bestOverlap) { bestOverlap = overlap; best = prev; }
      }
      if (best) {
        used.add(best.id);
        return { ...block, id: best.id };
      }
      return { ...block, id: nextId.value++ };
    });
    return out;
  }

  // Apply one splice to the document and re-split ONLY the affected
  // region: splitting restarts at the first block touching the splice
  // and stops as soon as a re-split block boundary re-synchronizes
  // with an old boundary (shifted by the splice delta); in the worst
  // case that is the end of the document, which is still correct.
  // doc: {source, blocks(with id), nextId:{value}}
  // Returns {source, blocks, firstAffected, lastAffected} where the
  // affected range indexes into the NEW blocks array.
  function applySplice(doc, s, e, replacement) {
    const oldSource = doc.source;
    const oldBlocks = doc.blocks;
    const newSource = oldSource.slice(0, s) + replacement + oldSource.slice(e);
    const delta = replacement.length - (e - s);

    // First old block whose content range reaches the splice start.
    // (Blank tails are separators: a splice at a block's contentEnd
    // belongs to that block, so >= on contentEnd keeps it.)
    let firstIdx = oldBlocks.findIndex(b => s < b.contentEnd || (s === b.contentEnd && s < b.end));
    if (firstIdx < 0) firstIdx = oldBlocks.length - 1;
    // A splice exactly on a boundary between blocks belongs to the
    // earlier block's content when it sits at its contentEnd.
    if (firstIdx > 0 && s === oldBlocks[firstIdx].start && oldBlocks[firstIdx - 1].contentEnd === s) {
      firstIdx--;
    }
    const regionStart = oldBlocks[firstIdx].start;

    // Grow the region over old blocks until re-splitting it produces
    // a final block ending exactly on the (shifted) region end.
    let lastIdx = Math.max(firstIdx, oldBlocks.findIndex(b => e <= b.contentEnd));
    if (lastIdx < firstIdx) lastIdx = firstIdx;
    let regionBlocks = null;
    let regionEndOld = 0;
    for (;;) {
      regionEndOld = oldBlocks[lastIdx].end;
      const regionText = newSource.slice(regionStart, regionEndOld + delta);
      regionBlocks = splitBlocks(regionText).map(b => ({
        type: b.type,
        start: b.start + regionStart,
        end: b.end + regionStart,
        contentEnd: b.contentEnd + regionStart
      }));
      const lastNew = regionBlocks[regionBlocks.length - 1];
      if (lastNew.end === regionEndOld + delta || lastIdx >= oldBlocks.length - 1) break;
      lastIdx++;
    }

    const keptHead = oldBlocks.slice(0, firstIdx);
    const keptTail = oldBlocks.slice(lastIdx + 1).map(b => ({
      ...b, start: b.start + delta, end: b.end + delta, contentEnd: b.contentEnd + delta
    }));
    const merged = keptHead.concat(regionBlocks, keptTail);
    const withIds = assignIds(merged, oldBlocks, doc.nextId);
    return {
      source: newSource,
      blocks: withIds,
      firstAffected: firstIdx,
      lastAffected: firstIdx + regionBlocks.length - 1
    };
  }

  // Map a rendered plain-text offset to a source offset using the
  // sparse anchor list [{textOffset, sourceOffset}] from the C#
  // renderer (design §2.5): nearest preceding anchor, then linear
  // interpolation across the anchor gap (markup length is absorbed
  // by the gap). With no usable anchors the caller degrades to the
  // block start.
  function locateSourceOffset(anchors, textOffset) {
    if (!anchors || anchors.length === 0) return null;
    let prev = null;
    let next = null;
    for (const a of anchors) {
      if (a.textOffset <= textOffset) prev = a;
      if (a.textOffset >= textOffset && !next) next = a;
    }
    if (!prev) return anchors[0].sourceOffset;
    if (!next || next === prev) return prev.sourceOffset + (textOffset - prev.textOffset);
    if (next.textOffset === prev.textOffset) return prev.sourceOffset;
    const ratio = (textOffset - prev.textOffset) / (next.textOffset - prev.textOffset);
    return Math.round(prev.sourceOffset + ratio * (next.sourceOffset - prev.sourceOffset));
  }

  return { fnv1a64, splitBlocks, applySplice, locateSourceOffset, scanLines };
})();
// __MD_CORE_END__

(() => {
  const editor = document.getElementById('editor');

  const BridgeMessage = {
    Ready: 'ready',
    ContentChanged: 'content-changed',
    PasteImage: 'paste-image',
    DropImage: 'drop-image',
    SelectionState: 'selection-state',
    AttachmentOpen: 'attachment-open',
    MdContentChanged: 'md-content-changed',
    MdRenderRequest: 'md-render-request',
    MdSelectionState: 'md-selection-state'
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
      mdRoot.style.fontFamily = family;
      mdRoot.style.fontSize = `${fontSize}px`;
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
    },
    setDocumentMode(mode) {
      mdSetDocumentMode(mode);
    },
    setMarkdownDocument(base64Source, epoch) {
      mdSetMarkdownDocument(base64Source, epoch);
    },
    getMdSource() {
      return mdCurrentSource();
    },
    applyMdBlockHtml(blockId, epoch, htmlBase64, spanMapJson) {
      mdApplyBlockHtml(blockId, epoch, htmlBase64, spanMapJson);
    },
    execMd(command) {
      const handler = MdExecHandlers[command];
      if (handler) {
        handler();
      }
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


// ---- Markdown channel (live-render batch 1) ---------------------
  // A second, fully isolated channel in the same shell (design §4.1):
  // #md-editor is the MD root, #editor stays the rich root, exactly
  // one is visible. The MD document model is the source string plus
  // the block index from ShiguangMdCore; the DOM is only a projection
  // (rendered blocks are not editable; the single active block shows
  // its source as plain text). Every edit is a splice over the active
  // block's range — there is deliberately no DOM -> Markdown path.
  const mdRoot = document.getElementById('md-editor');
  const MdExecHandlers = {
    // Batch 2 registers the md-* operators here (one entry per
    // command, mirroring ExecHandlers). Unknown commands are ignored.
  };
  const md = {
    mode: 'rich',
    epoch: 0,
    revision: 0,
    source: '',
    blocks: [],
    nextId: { value: 1 },
    activeId: null,
    composing: false,
    queuedHostCalls: [],
    els: new Map(),       // blockId -> block element
    html: new Map(),      // blockId -> {hash, html, anchors}
    pending: new Map(),   // blockId -> hash awaiting a render reply
    observer: null
  };

  function mdSlice(block) {
    return md.source.slice(block.start, block.contentEnd);
  }

  function mdHasTrailingNewline(block) {
    return block.contentEnd > block.start && md.source[block.contentEnd - 1] === '\n';
  }

  function mdEditText(block) {
    const slice = mdSlice(block);
    return mdHasTrailingNewline(block) ? slice.slice(0, -1) : slice;
  }

  // The splice replacement for a block whose edit text is `text`:
  // the block's final newline (part of its content range) is kept.
  function mdReplacement(block, text) {
    return mdHasTrailingNewline(block) ? text + '\n' : text;
  }

  function mdBlockById(id) {
    return md.blocks.find(b => b.id === id) || null;
  }

  function mdPostChanged() {
    postMessage({
      type: BridgeMessage.MdContentChanged,
      epoch: md.epoch,
      revision: md.revision,
      source: md.source
    });
  }

  // The current full source, with the active block's uncommitted text
  // spliced in virtually (used by getMdSource; does not mutate state).
  function mdCurrentSource() {
    if (md.activeId === null) {
      return md.source;
    }
    const block = mdBlockById(md.activeId);
    const el = md.els.get(md.activeId);
    if (!block || !el) {
      return md.source;
    }
    return md.source.slice(0, block.start)
      + mdReplacement(block, el.textContent)
      + md.source.slice(block.contentEnd);
  }

  // Applies a splice through the core and rebuilds the block elements
  // (reusing cached HTML for surviving blocks). keepActiveId: after a
  // structural split/merge the caller re-activates a block itself.
  function mdApplySplice(s, e, replacement) {
    const result = ShiguangMdCore.applySplice(
      { source: md.source, blocks: md.blocks, nextId: md.nextId }, s, e, replacement);
    md.source = result.source;
    md.blocks = result.blocks;
    md.revision++;
    mdPostChanged();
    mdRebuildDom();
    return result;
  }

  function mdRequestRender(block) {
    const slice = mdSlice(block);
    const hash = ShiguangMdCore.fnv1a64(slice);
    const cached = md.html.get(block.id);
    if (cached && cached.hash === hash) {
      return;
    }
    md.pending.set(block.id, hash);
    postMessage({
      type: BridgeMessage.MdRenderRequest,
      epoch: md.epoch,
      blockId: block.id,
      sourceHash: hash,
      slice
    });
  }

  function mdMakeBlockElement(block) {
    const el = document.createElement('div');
    el.className = 'sg-md-block';
    el.dataset.blockId = String(block.id);
    el.setAttribute('contenteditable', 'false');
    const cached = md.html.get(block.id);
    const slice = mdSlice(block);
    if (cached && cached.hash === ShiguangMdCore.fnv1a64(slice)) {
      el.innerHTML = cached.html;
    } else {
      // Plain-source placeholder until the render reply lands; the
      // IntersectionObserver below requests the render as it nears
      // the viewport (first-screen blocks are requested eagerly by
      // mdRebuildDom).
      el.classList.add('sg-md-pending');
      el.textContent = slice;
      if (md.observer) {
        md.observer.observe(el);
      }
    }
    return el;
  }

  function mdRebuildDom() {
    const activeId = md.activeId;
    md.els.clear();
    mdRoot.textContent = '';
    const fragment = document.createDocumentFragment();
    md.blocks.forEach((block, index) => {
      const el = mdMakeBlockElement(block);
      md.els.set(block.id, el);
      fragment.appendChild(el);
      // First-screen priority: the first blocks are requested
      // immediately; the rest render as they scroll into view.
      if (index < 8 && block.id !== activeId) {
        mdRequestRender(block);
      }
    });
    mdRoot.appendChild(fragment);
    if (activeId !== null && !mdBlockById(activeId)) {
      md.activeId = null;
    }
  }

  function mdSetCaret(el, offset) {
    const selection = document.getSelection();
    const range = document.createRange();
    let remaining = offset;
    const walker = document.createTreeWalker(el, NodeFilter.SHOW_TEXT);
    let node = walker.nextNode();
    while (node) {
      if (remaining <= node.textContent.length) {
        range.setStart(node, remaining);
        range.collapse(true);
        selection.removeAllRanges();
        selection.addRange(range);
        return;
      }
      remaining -= node.textContent.length;
      node = walker.nextNode();
    }
    range.selectNodeContents(el);
    range.collapse(false);
    selection.removeAllRanges();
    selection.addRange(range);
  }

  function mdCaretOffset(el) {
    const selection = document.getSelection();
    if (!selection || selection.rangeCount === 0) {
      return 0;
    }
    const range = selection.getRangeAt(0);
    if (!el.contains(range.startContainer)) {
      return 0;
    }
    const pre = range.cloneRange();
    pre.selectNodeContents(el);
    pre.setEnd(range.startContainer, range.startOffset);
    return pre.toString().length;
  }

  // Rendered-text offset of a click inside a block element, via the
  // caret range the browser reports for the point.
  function mdClickTextOffset(el, event) {
    let range = null;
    if (document.caretRangeFromPoint) {
      range = document.caretRangeFromPoint(event.clientX, event.clientY);
    } else if (document.caretPositionFromPoint) {
      const pos = document.caretPositionFromPoint(event.clientX, event.clientY);
      if (pos) {
        range = document.createRange();
        range.setStart(pos.offsetNode, pos.offset);
      }
    }
    if (!range || !el.contains(range.startContainer)) {
      return 0;
    }
    const pre = range.cloneRange();
    pre.selectNodeContents(el);
    pre.setEnd(range.startContainer, range.startOffset);
    return pre.toString().length;
  }

  // Flips a block element into the editable active state. The
  // element is mutated IN PLACE, never swapped for a freshly created
  // node: Android WebView raises the soft keyboard only when the
  // node that received the pointer gesture itself becomes the
  // focused editable node — the rich channel relies on exactly this
  // (#editor is contenteditable from page load, so the tap focuses
  // it natively). The previous implementation replaced the tapped
  // node mid-gesture and focus()ed the replacement: DOM focus moved
  // (the block looked active, and desktop never noticed), but the
  // IME stayed hidden on device.
  // plaintext-only is preferred (exact plain-text model); a UA that
  // does not honour it falls back to plain contenteditable (design
  // §2.3) — structural keys are intercepted before the browser can
  // insert markup and commits read textContent only, so the source
  // stays exact either way.
  function mdMakeEditable(el) {
    el.setAttribute('contenteditable', 'plaintext-only');
    if (!el.isContentEditable) {
      el.setAttribute('contenteditable', 'true');
    }
  }

  function mdActivate(block, sourceOffsetInBlock) {
    if (md.activeId === block.id) {
      return;
    }
    if (md.activeId !== null) {
      // Restore the previous active block to its rendered form
      // (commits its text first) before entering the new one.
      mdDeactivate();
      block = mdBlockById(block.id) || block;
    }
    const el = md.els.get(block.id);
    if (!el) {
      return;
    }
    const slice = mdEditText(block);
    el.classList.remove('sg-md-pending');
    el.classList.add('sg-md-active');
    mdMakeEditable(el);
    el.textContent = slice;
    md.activeId = block.id;
    el.focus();
    const offset = sourceOffsetInBlock === null || sourceOffsetInBlock === undefined
      ? 0
      : Math.max(0, Math.min(sourceOffsetInBlock, slice.length));
    mdSetCaret(el, offset);
  }

  // Commits the active block's text back into the source (a splice
  // over its content range) WITHOUT re-rendering it: the caller
  // decides whether the block stays active (compositionend) or is
  // replaced by its rendered form (leaving).
  function mdCommitActive() {
    if (md.activeId === null) {
      return;
    }
    const block = mdBlockById(md.activeId);
    const el = md.els.get(md.activeId);
    if (!block || !el || el.classList.contains('sg-md-active') === false) {
      return;
    }
    const text = el.textContent;
    if (text === mdEditText(block)) {
      return;
    }
    const result = ShiguangMdCore.applySplice(
      { source: md.source, blocks: md.blocks, nextId: md.nextId },
      block.start, block.contentEnd, mdReplacement(block, text));
    md.source = result.source;
    md.blocks = result.blocks;
    md.revision++;
    mdPostChanged();
  }

  function mdDeactivate() {
    if (md.activeId === null) {
      return;
    }
    const id = md.activeId;
    mdCommitActive();
    md.activeId = null;
    // Rebuild restores the block's rendered form and requests a fresh
    // render for anything whose hash changed.
    mdRebuildDom();
    const block = mdBlockById(id);
    if (block) {
      mdRequestRender(block);
    }
  }

  function mdFlushQueuedHostCalls() {
    const queued = md.queuedHostCalls;
    md.queuedHostCalls = [];
    queued.forEach(fn => fn());
  }

  // IME freeze (design §3.3): while composing, no splice, no change
  // report, no render request, no block enter/leave, and host calls
  // queue up. compositionend performs exactly one commit.
  mdRoot.addEventListener('compositionstart', () => {
    md.composing = true;
  });
  mdRoot.addEventListener('compositionend', () => {
    md.composing = false;
    mdCommitActive();
    mdFlushQueuedHostCalls();
  });
  mdRoot.addEventListener('input', event => {
    if (md.composing || (event && event.isComposing)) {
      return;
    }
    // Plain typing stays inside the active element; nothing is
    // committed, reported or rendered until the block is left, a
    // structural key acts, or composition ends.
  });

  mdRoot.addEventListener('pointerdown', event => {
    if (md.composing) {
      return;
    }
    const el = event.target.closest ? event.target.closest('.sg-md-block') : null;
    if (!el) {
      // The click landed on the root's own area (its padding, or
      // below the last block): fall into the last block at its end
      // — the standard click-below-content caret behaviour. For an
      // empty document that is the single empty block; the block
      // min-height style keeps the block itself hittable as well,
      // but most of an empty page is root area, so without this
      // fallback activation would again be unreachable there.
      if (md.blocks.length > 0) {
        const last = md.blocks[md.blocks.length - 1];
        if (last.id !== md.activeId) {
          mdActivate(last, mdEditText(last).length);
        }
      }
      return;
    }
    if (el.classList.contains('sg-md-active')) {
      return;
    }
    const block = mdBlockById(Number(el.dataset.blockId));
    if (!block) {
      return;
    }
    const textOffset = mdClickTextOffset(el, event);
    const cached = md.html.get(block.id);
    const located = cached ? ShiguangMdCore.locateSourceOffset(cached.anchors, textOffset) : null;
    // No usable span anchors (e.g. footnote blocks, design §8 ruling
    // 1) degrades to entering at the block start.
    mdActivate(block, located);
  });

  mdRoot.addEventListener('keydown', event => {
    if (md.mode !== 'markdown' || md.activeId === null || md.composing || event.isComposing) {
      return;
    }
    const block = mdBlockById(md.activeId);
    const el = md.els.get(md.activeId);
    if (!block || !el) {
      return;
    }
    const offset = mdCaretOffset(el);
    const text = el.textContent;
    if (event.key === 'Enter' && !event.shiftKey) {
      // Structural split (design §2.4): commit both halves as one
      // splice, then re-split and land in the following block.
      event.preventDefault();
      const before = text.slice(0, offset);
      const after = text.slice(offset);
      const result = mdApplySplice(block.start, block.contentEnd, mdReplacement(block, before + '\n\n' + after));
      const junction = block.start + before.length + 2;
      const next = md.blocks.find(b => b.start >= junction) || md.blocks[result.lastAffected];
      if (next) {
        md.activeId = null;
        mdActivate(next, Math.max(0, junction - next.start));
      }
      return;
    }
    if (event.key === 'Backspace' && offset === 0) {
      const index = md.blocks.indexOf(block);
      if (index > 0) {
        // Merge with the previous block: the blank-line separator
        // collapses to a single newline (design §2.4).
        event.preventDefault();
        const prev = md.blocks[index - 1];
        const prevText = mdEditText(prev);
        mdApplySplice(prev.start, block.contentEnd, mdReplacement(block, prevText + '\n' + text));
        const merged = mdBlockById(prev.id) || md.blocks[index - 1];
        if (merged) {
          md.activeId = null;
          mdActivate(merged, prevText.length + 1);
        }
      }
      return;
    }
    // Cross-block caret travel: horizontal arrows at the edges and
    // vertical arrows on the first/last line move into the neighbour
    // block (rendered neighbours are entered at the mapped edge).
    const beforeCaret = text.slice(0, offset);
    const afterCaret = text.slice(offset);
    let target = null;
    let targetOffset = 0;
    const index = md.blocks.indexOf(block);
    if (event.key === 'ArrowLeft' && offset === 0 && index > 0) {
      target = md.blocks[index - 1];
      targetOffset = mdEditText(target).length;
    } else if (event.key === 'ArrowRight' && offset === text.length && index < md.blocks.length - 1) {
      target = md.blocks[index + 1];
      targetOffset = 0;
    } else if (event.key === 'ArrowUp' && !beforeCaret.includes('\n') && index > 0) {
      target = md.blocks[index - 1];
      targetOffset = mdEditText(target).length;
    } else if (event.key === 'ArrowDown' && !afterCaret.includes('\n') && index < md.blocks.length - 1) {
      target = md.blocks[index + 1];
      targetOffset = 0;
    }
    if (target) {
      event.preventDefault();
      const targetId = target.id;
      mdDeactivate();
      const fresh = mdBlockById(targetId);
      if (fresh) {
        mdActivate(fresh, targetOffset);
      }
    }
  });

  // Selection clamping (design §2.3): a selection may never span
  // blocks; if it escapes the active element it is collapsed back to
  // the nearest edge of the active block.
  document.addEventListener('selectionchange', () => {
    if (md.mode !== 'markdown' || md.activeId === null || md.composing) {
      return;
    }
    const el = md.els.get(md.activeId);
    const selection = document.getSelection();
    if (!el || !selection || selection.rangeCount === 0) {
      return;
    }
    const range = selection.getRangeAt(0);
    if (!el.contains(range.startContainer) || !el.contains(range.endContainer)) {
      mdSetCaret(el, el.contains(range.startContainer) ? mdCaretOffset(el) : 0);
    }
  });

  md.observer = typeof IntersectionObserver === 'function'
    ? new IntersectionObserver(entries => {
        entries.forEach(entry => {
          if (entry.isIntersecting) {
            const block = mdBlockById(Number(entry.target.dataset.blockId));
            if (block) {
              mdRequestRender(block);
            }
            md.observer.unobserve(entry.target);
          }
        });
      }, { rootMargin: '400px' })
    : null;

  function mdSetDocumentMode(mode) {
    md.mode = mode === 'markdown' ? 'markdown' : 'rich';
    const isMd = md.mode === 'markdown';
    mdRoot.style.display = isMd ? 'block' : 'none';
    editor.style.display = isMd ? 'none' : 'block';
    if (!isMd) {
      md.activeId = null;
    }
  }

  function mdSetMarkdownDocument(base64Source, epoch) {
    const apply = () => {
      md.epoch = epoch;
      md.revision = 0;
      md.source = decodeBase64(base64Source);
      md.activeId = null;
      md.html.clear();
      md.pending.clear();
      md.nextId = { value: 1 };
      md.blocks = ShiguangMdCore.assignIds(
        ShiguangMdCore.splitBlocks(md.source), [], md.nextId);
      mdSetDocumentMode('markdown');
      mdRebuildDom();
    };
    if (md.composing) {
      md.queuedHostCalls.push(apply);
      return;
    }
    apply();
  }

  function mdApplyBlockHtml(blockId, epoch, htmlBase64, spanMapJson) {
    const apply = () => {
      if (epoch !== md.epoch) {
        return; // stale document generation
      }
      const block = mdBlockById(blockId);
      if (!block || md.activeId === blockId) {
        return;
      }
      const hash = ShiguangMdCore.fnv1a64(mdSlice(block));
      if (md.pending.get(blockId) !== hash) {
        return; // the block changed since the request: stale reply
      }
      md.pending.delete(blockId);
      let anchors = [];
      try {
        anchors = JSON.parse(spanMapJson) || [];
      } catch {
        anchors = [];
      }
      const html = decodeBase64(htmlBase64);
      md.html.set(blockId, { hash, html, anchors });
      const el = md.els.get(blockId);
      if (el) {
        el.classList.remove('sg-md-pending');
        el.innerHTML = html;
      }
    };
    if (md.composing) {
      md.queuedHostCalls.push(apply);
      return;
    }
    apply();
  }

  ensureDocumentShape();
  postMessage({ type: BridgeMessage.Ready });
  notifySelectionState();
})();

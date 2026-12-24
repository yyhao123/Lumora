// Shiguang Vditor page — the JavaScript half of the Vditor
// bridge. vditor.html loads this script after the vendored assets.
//
// Bridge protocol: the BridgeMessage table below is the JS mirror of
// VditorBridgeMessages in Shiguang.App/Views/VditorBridge.cs. The two
// tables are the whole C# <-> JS contract for this page — keep both
// sides in sync in the same change; never hard-code a message type
// anywhere else. C# -> JS goes through window.shiguangVditor, built
// only by VditorScript.
//
// Offline vendoring: Vditor loads lute / i18n / icons lazily by URL,
// but every one of its loaders short-circuits when an element with
// the loader's script id already exists in the document. vditor.html
// pre-places those exact ids (vditorLuteScript, vditorIconScript,
// vditorI18nScriptzh_CN) for the vendored scripts, and the
// pre-placed content-theme link carries the exact href setContentTheme
// would compute for the local asset root below, so initialisation
// performs zero network fetches.

(() => {
  const BridgeMessage = {
    VditorReady: 'vditor-ready',
    VditorContentChanged: 'vditor-content-changed',
    VditorSelectionChanged: 'vditor-selection-changed',
    VditorAttachmentOpen: 'vditor-attachment-open',
    VditorDiagnostic: 'vditor-diagnostic',
    VditorClipboardCopy: 'vditor-clipboard-copy',
    VditorClipboardPaste: 'vditor-clipboard-paste'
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

  function decodeBase64Utf8(value) {
    return decodeURIComponent(escape(window.atob(value)));
  }

  let editor = null;
  let pendingSource = null;

  // Tables (phase 1): the host's table-operation group shows only
  // while the caret is inside a table. Vditor's own floating table
  // toolbar (insert row/column, delete row/column) is UI-only — no
  // public JS API — so host-driven row/column/delete operations go
  // through the source transform (getValue → transform → setValue);
  // these helpers restore the caret after such a setValue.
  function wysiwygElement() {
    return editor && editor.vditor ? editor.vditor.wysiwyg.element : null;
  }

  function caretCell() {
    const selection = window.getSelection();
    if (!selection || !selection.anchorNode) {
      return null;
    }
    const node = selection.anchorNode.nodeType === Node.TEXT_NODE
      ? selection.anchorNode.parentElement
      : selection.anchorNode;
    const surface = wysiwygElement();
    if (!surface || !surface.contains(node)) {
      return null;
    }
    return node.closest ? node.closest('td, th') : null;
  }

  function placeCaretAtStart(node) {
    if (!node) {
      return;
    }
    const range = document.createRange();
    range.selectNodeContents(node);
    range.collapse(true);
    const selection = window.getSelection();
    selection.removeAllRanges();
    selection.addRange(range);
  }

  let lastInTable = false;

  function reportTableSelection() {
    const inTable = caretCell() !== null;
    if (inTable === lastInTable) {
      return;
    }
    lastInTable = inTable;
    postMessage({ type: BridgeMessage.VditorSelectionChanged, inTable });
  }

  // Attachment links ([附件：name](attachments/…)) are functional
  // references, not web links: a tap opens the stored file through
  // the host instead of navigating the page away. The href in the
  // Markdown source is preserved verbatim either way.
  function armAttachmentOpen() {
    const surface = wysiwygElement();
    if (!surface) {
      return;
    }
    surface.addEventListener('click', event => {
      const anchor = event.target && event.target.closest
        ? event.target.closest('a[href^="attachments/"]')
        : null;
      if (!anchor) {
        return;
      }
      event.preventDefault();
      event.stopPropagation();
      postMessage({ type: BridgeMessage.VditorAttachmentOpen, href: anchor.getAttribute('href') });
    }, true);
  }

  function armTableSelectionReporting() {
    const surface = wysiwygElement();
    if (!surface) {
      return;
    }
    surface.addEventListener('keyup', reportTableSelection);
    surface.addEventListener('mouseup', reportTableSelection);
    surface.addEventListener('click', reportTableSelection);
    document.addEventListener('selectionchange', () => {
      const selection = window.getSelection();
      if (selection && selection.anchorNode && surface.contains(selection.anchorNode)) {
        reportTableSelection();
      }
    });
  }

  // Long-press selection toolbar (Android), v4 — own toolbar.
  //
  // Device evidence 2026-12-21 (1.0.86 log): every long press
  // selects one character, then the surface blurs within
  // ~20ms and the selection collapses; the native floating
  // ActionMode started and finished 9ms later. Three rounds
  // of guarding the native menu (swallow the gesture tail,
  // split paste/selection, diagnostics) could not keep it
  // alive inside Avalonia's Android NativeWebView — focus
  // flaps between the page and the host on long press and
  // Chromium's selection UI dies with it. So the page now
  // owns the menu: contextmenu from a touch long press is
  // cancelled, the range is snapshotted before the blur can
  // collapse it, and an in-page toolbar （复制/剪切/粘贴/全选）
  // plus drag handles operate on the snapshot. Clipboard
  // goes through the host bridge (execCommand copy is not
  // reliable in WebView, paste is blocked outright).
  // Mouse contextmenu (desktop) keeps the native menu: only
  // a contextmenu within 3s of a touch is taken over.
  let selectionToolbarState = null;

  function armSelectionToolbar() {
    const surface = wysiwygElement();
    if (!surface) {
      return;
    }

    let lastTouchAt = 0;
    let savedRange = null;
    let visible = false;
    let restoring = false;

    const diag = detail => {
      postMessage({ type: BridgeMessage.VditorDiagnostic, detail });
    };

    const bar = document.createElement('div');
    bar.className = 'sg-selection-bar';
    bar.style.cssText =
      'position:fixed;z-index:9999;display:none;gap:2px;padding:4px;' +
      'background:var(--sg-vd-panel,#2a2a2a);border:1px solid var(--sg-vd-hairline,#444);' +
      'border-radius:10px;box-shadow:0 4px 16px rgba(0,0,0,.45);';
    const actions = [
      ['copy', '复制'], ['cut', '剪切'], ['paste', '粘贴'], ['all', '全选']
    ];
    const buttons = {};
    for (const [action, label] of actions) {
      const button = document.createElement('button');
      button.type = 'button';
      button.textContent = label;
      button.dataset.action = action;
      button.style.cssText =
        'border:0;background:transparent;color:var(--sg-vd-fg,#eee);' +
        'font-size:15px;padding:8px 12px;border-radius:7px;';
      bar.appendChild(button);
      buttons[action] = button;
    }
    document.body.appendChild(bar);

    const handles = [0, 1].map(() => {
      const handle = document.createElement('div');
      handle.className = 'sg-selection-handle';
      handle.style.cssText =
        'position:fixed;z-index:9998;display:none;width:22px;height:22px;' +
        'border-radius:50%;background:var(--sg-vd-accent,#e8a33d);' +
        'border:2px solid #fff;box-shadow:0 2px 6px rgba(0,0,0,.4);' +
        'touch-action:none;';
      document.body.appendChild(handle);
      return handle;
    });

    const currentRange = () => {
      const selection = window.getSelection();
      if (!selection || selection.rangeCount === 0) {
        return null;
      }
      const range = selection.getRangeAt(0);
      return surface.contains(range.commonAncestorContainer) ? range : null;
    };

    const restoreSelection = () => {
      if (!savedRange) {
        return;
      }
      restoring = true;
      try {
        surface.focus({ preventScroll: true });
        const selection = window.getSelection();
        selection.removeAllRanges();
        selection.addRange(savedRange.cloneRange());
      } catch (e) { /* range may be stale after edits */ }
      restoring = false;
    };

    const positionChrome = () => {
      if (!visible || !savedRange) {
        return;
      }
      const rects = savedRange.getClientRects();
      const rect = rects.length ? rects[0] : savedRange.getBoundingClientRect();
      const lastRect = rects.length ? rects[rects.length - 1] : rect;
      const collapsed = savedRange.collapsed;
      buttons.copy.style.display = collapsed ? 'none' : '';
      buttons.cut.style.display = collapsed ? 'none' : '';
      bar.style.display = 'flex';
      const barWidth = bar.offsetWidth || 240;
      const barHeight = bar.offsetHeight || 44;
      let x = rect.left + rect.width / 2 - barWidth / 2;
      x = Math.max(8, Math.min(x, window.innerWidth - barWidth - 8));
      let y = rect.top - barHeight - 10;
      if (y < 8) {
        y = lastRect.bottom + 10;
      }
      bar.style.left = `${x}px`;
      bar.style.top = `${y}px`;
      if (collapsed) {
        handles.forEach(h => { h.style.display = 'none'; });
      } else {
        handles[0].style.display = 'block';
        handles[0].style.left = `${rect.left - 11}px`;
        handles[0].style.top = `${rect.top - 6}px`;
        handles[1].style.display = 'block';
        handles[1].style.left = `${lastRect.right - 11}px`;
        handles[1].style.top = `${lastRect.bottom - 16}px`;
      }
    };

    const show = () => {
      const range = currentRange();
      if (range) {
        savedRange = range.cloneRange();
      }
      if (!savedRange) {
        return;
      }
      visible = true;
      restoreSelection();
      positionChrome();
      diag(`selection-bar show collapsed=${savedRange.collapsed} len=${savedRange.toString().length}`);
    };

    const hide = () => {
      visible = false;
      bar.style.display = 'none';
      handles.forEach(h => { h.style.display = 'none'; });
    };

    selectionToolbarState = {
      pasteText(text) {
        if (!text) {
          return;
        }
        restoreSelection();
        document.execCommand('insertText', false, text);
        hide();
        postMessage({ type: BridgeMessage.VditorContentChanged, source: editor.getValue() });
      }
    };

    const runAction = action => {
      if (!savedRange) {
        hide();
        return;
      }
      if (action === 'all') {
        const range = document.createRange();
        range.selectNodeContents(surface);
        savedRange = range;
        restoreSelection();
        positionChrome();
        return;
      }
      if (action === 'paste') {
        postMessage({ type: BridgeMessage.VditorClipboardPaste });
        return;
      }
      const text = savedRange.toString();
      if (action === 'copy' || action === 'cut') {
        postMessage({ type: BridgeMessage.VditorClipboardCopy, text });
      }
      if (action === 'cut') {
        restoreSelection();
        document.execCommand('delete');
        postMessage({ type: BridgeMessage.VditorContentChanged, source: editor.getValue() });
      }
      hide();
    };

    for (const button of Object.values(buttons)) {
      // preventDefault on touchstart suppresses the synthetic
      // click entirely (device 1.0.87: bar showed, buttons dead),
      // so the action must run on touchend itself; the click
      // handler stays for mouse, deduped against the touch run.
      let lastTouchRunAt = 0;
      button.addEventListener('touchstart', event => {
        event.preventDefault();
        event.stopPropagation();
      }, { passive: false });
      button.addEventListener('touchend', event => {
        event.preventDefault();
        event.stopPropagation();
        lastTouchRunAt = Date.now();
        diag(`selection-bar action=${button.dataset.action} via=touch`);
        runAction(button.dataset.action);
      }, { passive: false });
      button.addEventListener('mousedown', event => {
        event.preventDefault();
        event.stopPropagation();
      });
      button.addEventListener('click', event => {
        event.preventDefault();
        event.stopPropagation();
        if (Date.now() - lastTouchRunAt < 700) {
          return;
        }
        diag(`selection-bar action=${button.dataset.action} via=click`);
        runAction(button.dataset.action);
      });
    }

    // Drag handles: caretRangeFromPoint gives the text position
    // under the finger; the dragged end follows it, keeping the
    // other end anchored. Order is normalised so dragging the
    // start past the end flips instead of collapsing.
    handles.forEach((handle, index) => {
      handle.addEventListener('touchstart', event => {
        event.preventDefault();
        event.stopPropagation();
      }, { passive: false });
      handle.addEventListener('touchmove', event => {
        event.preventDefault();
        event.stopPropagation();
        if (!savedRange || !event.touches.length) {
          return;
        }
        const touch = event.touches[0];
        const point = document.caretRangeFromPoint
          ? document.caretRangeFromPoint(touch.clientX, touch.clientY)
          : null;
        if (!point || !surface.contains(point.startContainer)) {
          return;
        }
        const range = savedRange.cloneRange();
        if (index === 0) {
          range.setStart(point.startContainer, point.startOffset);
        } else {
          range.setEnd(point.startContainer, point.startOffset);
        }
        if (range.collapsed) {
          return;
        }
        savedRange = range;
        restoreSelection();
        positionChrome();
      }, { passive: false });
    });

    surface.addEventListener('touchstart', () => {
      lastTouchAt = Date.now();
      if (visible) {
        hide();
      }
    }, { passive: true, capture: true });

    surface.addEventListener('contextmenu', event => {
      if (Date.now() - lastTouchAt >= 3000) {
        return;
      }
      event.preventDefault();
      event.stopPropagation();
      show();
    }, true);

    // The host focus flap collapses the live selection right
    // after the long press; while our bar is up, re-apply the
    // snapshot so the highlight and handles stay anchored.
    document.addEventListener('selectionchange', () => {
      if (!visible || restoring || !savedRange || savedRange.collapsed) {
        return;
      }
      const selection = window.getSelection();
      if (selection && selection.isCollapsed) {
        restoreSelection();
        positionChrome();
      }
    });

    surface.addEventListener('input', hide);
    window.addEventListener('resize', () => {
      if (visible) {
        positionChrome();
      }
    });
  }

  function applySource(source) {
    // A fresh document replaces the undo history wholesale; setValue
    // runs with enableInput:false inside Vditor, so this never echoes
    // back as a user edit.
    editor.setValue(source, true);
  }

  const mermaidFence = '```mermaid';

  function unwrapPastedFlowchart(text) {
    const opening = mermaidFence + '\n';
    const closing = '\n```';
    const snippet = text.replace(/\r\n/g, '\n').trim();
    if (!snippet.startsWith(opening)) {
      return null;
    }

    const copies = snippet.slice(opening.length).split('\n' + opening).map(copy => copy.trim());
    const last = copies[copies.length - 1];
    const closed = last.endsWith(closing);
    const diagram = closed ? last.slice(0, -closing.length).trimEnd() : last;
    const recoverable = copies.length === 1 ? closed : copies.length === 2 && copies[0] === diagram;
    return recoverable && /^(flowchart|graph)\s/.test(diagram) && !/^\s*```/m.test(diagram)
      ? opening + diagram + closing
      : null;
  }

  function mermaidPasteMarkdown(markdown) {
    if (!markdown.includes(mermaidFence)) {
      return null;
    }

    const lute = editor.vditor.lute;
    const page = document.createElement('template');
    page.innerHTML = lute.Md2VditorDOM(markdown);
    let found = false;
    let unwrapped = false;
    for (const code of page.content.querySelectorAll('[data-type="code-block"] > pre.vditor-wysiwyg__pre > code')) {
      const mermaid = code.classList.contains('language-mermaid');
      found ||= mermaid;
      if (code.className && !mermaid) {
        continue;
      }

      const flowchart = unwrapPastedFlowchart(code.textContent);
      if (flowchart) {
        const replacement = document.createElement('template');
        replacement.innerHTML = lute.Md2VditorDOM(flowchart);
        code.parentElement.parentElement.replaceWith(replacement.content);
        unwrapped = true;
      }
    }

    return unwrapped ? lute.VditorDOM2Md(page.innerHTML) : found ? markdown : null;
  }

  function enableMermaidPaste() {
    const surface = editor.vditor.wysiwyg.element;
    const forwarded = new WeakSet();
    surface.addEventListener('paste', event => {
      const clipboard = event.clipboardData;
      if (forwarded.has(event) || !clipboard || clipboard.files.length > 0) {
        return;
      }

      const plain = clipboard.getData('text/plain');
      const html = clipboard.getData('text/html');
      if (!plain.includes(mermaidFence) && !html.includes('language-mermaid')) {
        return;
      }

      const selection = window.getSelection();
      const anchor = selection?.anchorNode;
      if (!anchor || !surface.contains(anchor)) {
        return;
      }

      const code = (anchor instanceof Element ? anchor : anchor.parentElement)?.closest('pre > code');
      const codeBlock = code?.closest('[data-type="code-block"]');
      const mermaidCode = code?.classList.contains('language-mermaid');
      if (code && (!codeBlock || (code.className && !mermaidCode))) {
        return;
      }

      const rich = html ? editor.vditor.lute.HTML2Md(Lute.Sanitize(html)) : '';
      const markdown = mermaidPasteMarkdown(rich) ?? mermaidPasteMarkdown(plain);
      if (markdown === null) {
        return;
      }

      let destination = surface;
      let pasteText = markdown;
      if (codeBlock) {
        const current = code.textContent.trim();
        const currentDiagram = mermaidCode
          ? mermaidFence + '\n' + current + '\n```'
          : unwrapPastedFlowchart(current);
        const sameDiagram = currentDiagram === markdown.trim();
        if (selection.toString().trim() !== current && !sameDiagram) {
          return;
        }

        if (mermaidCode) {
          if (sameDiagram) {
            const preview = code.parentElement.nextElementSibling;
            if (preview?.querySelector('svg')) {
              const range = document.createRange();
              range.selectNode(codeBlock);
              range.collapse(false);
              selection.removeAllRanges();
              selection.addRange(range);
              code.parentElement.style.display = 'none';
              preview.style.display = '';
            }

            event.preventDefault();
            event.stopImmediatePropagation();
            return;
          }

          const flowchart = unwrapPastedFlowchart(markdown);
          if (!flowchart) {
            return;
          }
          destination = code;
          pasteText = flowchart.slice(mermaidFence.length + 1, -'\n```'.length);
        } else {
          const range = document.createRange();
          range.selectNode(codeBlock);
          selection.removeAllRanges();
          selection.addRange(range);
        }
      }

      // Vditor otherwise treats a clipboard <pre> as literal code before looking at Markdown.
      const data = new DataTransfer();
      data.setData('text/plain', pasteText);
      const paste = new ClipboardEvent('paste', { bubbles: true, cancelable: true, clipboardData: data });
      forwarded.add(paste);
      event.preventDefault();
      event.stopImmediatePropagation();
      destination.dispatchEvent(paste);
    }, true);
  }

  // Toolbar dropdown panels (headings …) live inside toolbar
  // items, and the toolbar is a permanently single-row horizontal
  // scroller (see vditor.html) whose overflow would clip them.
  // Panels toggle through inline display styles, so an attribute
  // observer catches every open (however Vditor schedules it) and
  // re-anchors the panel to the viewport, fixed under the toolbar
  // at its item's horizontal position — visible and tappable on
  // phone and desktop layouts alike. Repositioning converges:
  // writing the same values back is not a further mutation.
  function armPanelReanchoring() {
    const toolbar = document.querySelector('.vditor-toolbar');
    if (!toolbar) {
      return;
    }

    const reanchor = () => {
      const toolbarRect = toolbar.getBoundingClientRect();
      toolbar.querySelectorAll('.vditor-panel, .vditor-hint').forEach((panel) => {
        if (getComputedStyle(panel).display === 'none') {
          return;
        }

        const item = panel.closest('.vditor-toolbar__item');
        const itemRect = item ? item.getBoundingClientRect() : toolbarRect;
        panel.style.position = 'fixed';
        panel.style.top = `${toolbarRect.bottom}px`;
        const width = panel.getBoundingClientRect().width;
        const left = Math.max(8, Math.min(itemRect.left, window.innerWidth - width - 8));
        panel.style.left = `${left}px`;
      });
    };

    new MutationObserver(reanchor).observe(toolbar, {
      attributes: true,
      subtree: true,
      attributeFilter: ['style', 'class']
    });
  }

  editor = new Vditor('vditor', {
    // wysiwyg, not ir: IR's source-form editing machine (marker
    // expand layer + dual source/preview nodes + whole-block
    // re-render after every input) collides structurally with the
    // Android WebView input pipeline; wysiwyg has none of that
    // machinery, and its plain contenteditable composes cleanly
    // with the platform IME.
    mode: 'wysiwyg',
    cdn: 'shiguang-vditor-assets',
    lang: 'zh_CN',
    theme: 'dark',
    height: '100%',
    // Vditor's own localStorage cache must stay off: the host owns
    // the document, a cached page copy must never shadow it.
    cache: { enable: false },
    counter: { enable: false },
    preview: {
      maxWidth: 1080,
      theme: { current: 'dark', path: 'shiguang-vditor-assets/dist/css/content-theme' },
      hljs: { enable: false, style: 'github' }
    },
    toolbar: [
      'headings', 'bold', 'italic', 'strike', '|',
      'list', 'ordered-list', 'check', '|',
      'quote', 'code', 'inline-code', 'link', 'table', '|',
      'undo', 'redo'
    ],
    after() {
      armPanelReanchoring();
      armTableSelectionReporting();
      armSelectionToolbar();
      armAttachmentOpen();
      if (location.protocol === 'file:') {
        enableMermaidPaste();
      }

      if (pendingSource !== null) {
        const source = pendingSource;
        pendingSource = null;
        applySource(source);
      }

      postMessage({ type: BridgeMessage.VditorReady });
    },
    input(value) {
      postMessage({ type: BridgeMessage.VditorContentChanged, source: value });
    }
  });

  window.shiguangVditor = {
    setTheme(palette) {
      const style = document.documentElement.style;
      style.setProperty('--sg-vd-bg', palette.background);
      style.setProperty('--sg-vd-fg', palette.foreground);
      style.setProperty('--sg-vd-muted', palette.muted);
      style.setProperty('--sg-vd-accent', palette.accent);
      style.setProperty('--sg-vd-panel', palette.codeBackground);
      style.setProperty('--sg-vd-hairline', palette.codeBorder);
      style.setProperty('--sg-vd-divider', palette.divider);
      // Vditor's stock dark styling keys off .vditor--dark (set
      // from the init theme: 'dark'); without toggling it, stock
      // rules keep dark colours under a light palette. Derive it
      // from the palette background luminance instead of a second
      // host flag that could disagree with the palette.
      const hex = /^#([0-9a-f]{6})$/i.exec(palette.background || '');
      let dark = true;
      if (hex) {
        const n = parseInt(hex[1], 16);
        const luminance = (0.299 * (n >> 16) + 0.587 * ((n >> 8) & 255) + 0.114 * (n & 255)) / 255;
        dark = luminance < 0.5;
      }
      document.querySelectorAll('.vditor').forEach((el) => el.classList.toggle('vditor--dark', dark));
      document.documentElement.classList.toggle('sg-light', !dark);
    },
    setFontFamily(cssStack, fontSize) {
      const style = document.documentElement.style;
      if (cssStack) {
        style.setProperty('--sg-vd-font', cssStack);
      }
      if (fontSize) {
        style.setProperty('--sg-vd-font-size', `${fontSize}px`);
      }
    },
    setDesktopChrome(desktop) {
      // Desktop paper: 24px left axis + borderless toolbar.
      // Mobile keeps the 18px inset and the toolbar hairline.
      document.documentElement.classList.toggle('sg-desktop', !!desktop);
    },
    setContentFromBase64(value) {
      const source = decodeBase64Utf8(value);
      if (editor && editor.vditor && editor.vditor.lute) {
        applySource(source);
        return 'applied';
      }
      pendingSource = source;
      return 'pending';
    },
    getValue() {
      return editor ? editor.getValue() : '';
    },
    isCaretInTable() {
      return caretCell() !== null;
    },
    tableOp(op) {
      // Row/column/delete operations on the wysiwyg DOM — the same
      // operations Vditor's own floating table toolbar performs
      // (it has no public JS API for them). The page then reports
      // the fresh value: getValue() serialises the live DOM, so
      // the host's dirty gate sees this exactly like a user edit.
      const cell = caretCell();
      if (op !== 'delete-table' && !cell) {
        return;
      }
      const table = cell ? cell.closest('table') : null;
      const emptyRowLike = (row) => {
        const fresh = row.cloneNode(false);
        Array.from(row.cells).forEach((c) => {
          const empty = document.createElement(c.tagName);
          empty.innerHTML = '<br>';
          fresh.appendChild(empty);
        });
        return fresh;
      };
      const place = (node) => placeCaretAtStart(node);
      if (op === 'delete-table') {
        if (!table) {
          return;
        }
        const paragraph = document.createElement('p');
        paragraph.innerHTML = '<br>';
        table.parentElement.insertBefore(paragraph, table);
        table.remove();
        place(paragraph);
      } else if (op === 'row-above' || op === 'row-below') {
        const row = cell.parentElement;
        const fresh = emptyRowLike(row);
        if (op === 'row-above') {
          row.parentElement.insertBefore(fresh, row);
        } else {
          row.parentElement.insertBefore(fresh, row.nextSibling);
        }
        place(fresh.cells[0]);
      } else if (op === 'column-left' || op === 'column-right') {
        const index = cell.cellIndex;
        Array.from(table.rows).forEach((row) => {
          const anchor = row.cells[index];
          const fresh = document.createElement(anchor ? anchor.tagName : 'TD');
          fresh.innerHTML = '<br>';
          if (op === 'column-left') {
            row.insertBefore(fresh, anchor);
          } else {
            row.insertBefore(fresh, anchor ? anchor.nextSibling : null);
          }
        });
        const target = table.rows[cell.parentElement.rowIndex].cells[op === 'column-left' ? index : index + 1];
        if (target) {
          place(target);
        }
      } else if (op === 'delete-row') {
        const row = cell.parentElement;
        const rowIndex = row.rowIndex;
        row.remove();
        if (table.rows.length === 0) {
          const paragraph = document.createElement('p');
          paragraph.innerHTML = '<br>';
          table.parentElement.insertBefore(paragraph, table);
          table.remove();
          place(paragraph);
        } else {
          const survivor = table.rows[Math.min(rowIndex, table.rows.length - 1)];
          if (survivor && survivor.cells[0]) {
            place(survivor.cells[0]);
          }
        }
      } else if (op === 'delete-column') {
        const index = cell.cellIndex;
        Array.from(table.rows).forEach((row) => {
          if (row.cells[index]) {
            row.cells[index].remove();
          }
        });
        if (table.rows.length === 0 || table.rows[0].cells.length === 0) {
          const paragraph = document.createElement('p');
          paragraph.innerHTML = '<br>';
          table.parentElement.insertBefore(paragraph, table);
          table.remove();
          place(paragraph);
        } else {
          const row = table.rows[cell.parentElement.rowIndex] || table.rows[table.rows.length - 1];
          const survivor = row.cells[Math.min(index, row.cells.length - 1)];
          if (survivor) {
            place(survivor);
          }
        }
      } else {
        return;
      }
      postMessage({ type: BridgeMessage.VditorContentChanged, source: editor.getValue() });
    },
    execToolbar(name) {
      // Mobile hides the toolbar row; keyboard-panel actions click
      // the same buttons programmatically so behaviour is identical.
      const map = { bullet: 'list', numbered: 'ordered-list' };
      const type = map[name] || name;
      if (type === 'heading') {
        const headings = document.querySelector('.vditor-toolbar [data-type="headings"]');
        if (headings) {
          headings.click();
          const h2 = document.querySelector('.vditor-toolbar [data-tag="h2"]');
          if (h2) { h2.click(); return; }
        }
        return;
      }
      const button = document.querySelector(`.vditor-toolbar [data-type="${type}"]`);
      if (button) {
        button.click();
      }
    },
    focusEditor() {
      // Just-created entry: caret in the body + soft keyboard
      // without an extra tap. Vditor's own focus() places the
      // caret; fall back to the contenteditable surface when
      // the instance is not ready yet (the host queues this
      // script behind page-ready, so this is a second net).
      try {
        if (editor && typeof editor.focus === 'function') {
          editor.focus();
          return;
        }
      } catch (e) { /* fall through to the surface */ }
      const surface = document.querySelector(
        '.vditor-wysiwyg .vditor-reset, .vditor-ir .vditor-reset, .vditor-sv .vditor-reset');
      if (surface) {
        surface.focus();
      }
    },
    insertValue(value) {
      if (editor) {
        editor.insertValue(value);
      }
    },
    pasteText(value) {
      if (selectionToolbarState) {
        selectionToolbarState.pasteText(value);
      } else if (editor) {
        editor.insertValue(value);
      }
    }
  };
})();

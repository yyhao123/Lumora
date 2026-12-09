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
    VditorContentChanged: 'vditor-content-changed'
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
    },
    setContentFromBase64(value) {
      const source = decodeBase64Utf8(value);
      if (editor && editor.vditor && editor.vditor.lute) {
        applySource(source);
      } else {
        pendingSource = source;
      }
    },
    getValue() {
      return editor ? editor.getValue() : '';
    },
    insertValue(value) {
      if (editor) {
        editor.insertValue(value);
      }
    }
  };
})();

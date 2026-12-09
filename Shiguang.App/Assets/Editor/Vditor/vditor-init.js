// Shiguang Vditor page — the JavaScript half of the Vditor
// bridge. This file is an embedded resource
// (Assets/Editor/Vditor/vditor-init.js), inlined into vditor.html by
// VditorShell at load time, after the vendored Vditor assets.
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
// vditorI18nScriptzh_CN) with the vendored bytes inlined, and the
// pre-placed content-theme link carries the exact href setContentTheme
// would compute for the dummy cdn root below — so initialisation
// performs zero network fetches. The cdn value is a dummy prefix,
// never a real origin.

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

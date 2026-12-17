# LXGW WenKai (霞鹜文楷) subset

Editor body/title font, chosen by the user 2026-12-16. UI chrome stays
sans-serif; only the writing surfaces use WenKai.

- Upstream: https://github.com/lxgw/LxgwWenKai release **v1.530**
  (`lxgw-wenkai-v1.530.tar.gz`), SIL Open Font License 1.1 — see
  `OFL.txt` in this directory. The subset is a modified version of the
  font software; the reserved font name rules of the OFL apply.
- Subset coverage: 《通用规范汉字表》8105 字 (all present, verified)
  plus ASCII, Latin-1, general punctuation, CJK punctuation, fullwidth
  forms and common symbols (9,609 code points requested, 9,032 glyphs
  in the font; symbols the font lacks fall back to the system font).
  Characters outside the subset fall back through the font stack.
- Files: `LXGWWenKai-Regular.ttf` (body, weight 400),
  `LXGWWenKai-Medium.ttf` (title, weight 500) for Avalonia surfaces,
  `LXGWWenKai-Regular.woff2` for the WebView `@font-face`.
- Storage form: the binaries are stored as `*.b64.NN.txt` base64 text chunks
  (~1 MB each, the push channel rejects larger single files)
  because this repository is pushed through a text-only snapshot
  channel that rejects binary contents. The `DecodeWenKaiFonts` MSBuild
  target in `Shiguang.App.csproj` decodes them next to the sources
  before build; the decoded binaries are git-ignored.

Regeneration (fontTools):

```bash
pyftsubset LXGWWenKai-Regular.ttf --text-file=subset-chars.txt \
  --output-file=LXGWWenKai-Regular.ttf --layout-features='*' \
  --name-IDs='*' --notdef-glyph --notdef-outline --recommended-glyphs
# same for Medium; add --flavor=woff2 for the webfont
```

`subset-chars.txt` = the 8105 standard characters plus the ranges
U+0020–007E, U+00A0–00FF, U+2000–206F, U+2100–214F, U+2190–21FF,
U+2460–27BF, U+3000–303F, U+FF00–FFEF.

# Noto Sans SC (思源黑体) subset

UI chrome font (menus, lists, buttons, meta rows, settings),
chosen by the user 2026-12-17. The diary title/body keep WenKai.

- Upstream: google/fonts `ofl/notosanssc/NotoSansSC[wght].ttf`
  (variable font), SIL Open Font License 1.1 — see
  `OFL-NotoSansSC.txt`. Reserved Font Name is 'Source' only, so
  the subset keeps the "Noto Sans SC" family name. Instances
  wght=400/500 were cut with fontTools varLib.instancer and the
  name table rewritten to Regular/Medium (the variable default
  instance is Thin).
- Subset coverage: same character set as the WenKai subset
  (8105 standard characters plus ASCII, Latin-1, punctuation,
  fullwidth forms and common symbols; 8,941 glyphs). Characters
  outside the subset fall back to the platform CJK sans.
- Files: `NotoSansSC-Regular.ttf` (400), `NotoSansSC-Medium.ttf`
  (500) for Avalonia surfaces, `NotoSansSC-Regular.woff2` for
  WebView UI chrome (`@font-face`; on Windows referenced by file
  path, never inlined — WebView2 NavigateToString caps at 2 MiB).
- Storage form: same `*.b64.NN.txt` chunks, decoded by the
  `DecodeWenKaiFonts` MSBuild target; decoded binaries git-ignored.
- Wiring: both heads call `UiFont.WithShiguangUiFont()` (replaces
  WithInterFont), pointing Avalonia's default family at
  `avares://Shiguang.App/Assets/Fonts#Noto Sans SC`.

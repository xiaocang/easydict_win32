# Device evidence - 3d6b27a6

ZEN14, Windows 11, 1920x1032 maximised, app built Release x64 with
`-p:EasydictUiTestBuild=true` from this commit. One Bing card, fixed
credential-free fixture injected with `Ctrl+Shift+F9`
(`EASYDICT_MARKDOWN_DIAGNOSTICS=1`); the feature switch was enabled in memory
only. Window title / card label still reads "Google Translate" because the
fixture replaces the first row's result without changing the row's service
label; that is cosmetic and unrelated to the render.

## What each shot proves

| File | State | Proves |
| --- | --- | --- |
| `theme-light-before.png` | Light, formatted, before any switch | Baseline: heading, bold, list, inline code, inline math, display math, table and a quote with math all render; the "Markdown + LaTeX" badge sits top-right. |
| `theme-dark-after-switch.png` | same card, switched to Dark from the Settings combo | The rendered block repainted with the dark palette. No light block, no #F3F3F3 band, table and inline code keep their own 5% surfaces. This is the case the old ordering got wrong: the palette used to be built during `UpdateUI()` before the chrome was repainted, so it read the light brush. |
| `theme-light-after-return.png` | same card, switched back to Light | Returning to Light repaints again; nothing of the dark palette is left behind. |

The document was not re-injected and the card was not recreated between the
three shots: only the `App Theme` combo was changed.

## Measured colours (screen pixels)

| | Light | Dark |
| --- | --- | --- |
| Card (`RootBorder`), raw view | `#FFFFFF` | `#222731` |
| Rendered document body | `#FFFFFF` | `#242730` |
| Page behind the card | `#F7F9FC` | `#1F2229` |

Dark document body measures 2/255 lighter than the card. That is the
premultiplied-compositing artefact already documented in
`MarkdownResultWebViewHost.ApplyBackground`; it is uniform across the block
(not a band) and the same value is present in the earlier approved capture
`e9c6e821/dark-formatted.png`, so it is not introduced by this commit. Light is
an exact match.

## Not covered here

- Resize reflow and result-font-size change were verified on device for
  `80cb01cf` and are unchanged by this commit.
- `ServiceResultItemMarkdownInteractionTests` (word selection -> formatted ->
  back to raw, grammar-correction switch, late replies) is written and compiles,
  but the WinUI test host cannot create a window on this machine
  (`WinUI Window creation is not available`), so it is skipped locally and has
  not been executed anywhere yet.
- `MarkdownRenderingDemoTests.MarkdownAndLatex_RenderThenToggleBackToRaw` was run
  locally against this build: passed in 8 s, and produced
  `markdown-formatted.png` / `markdown-raw.png` for the same fixture.
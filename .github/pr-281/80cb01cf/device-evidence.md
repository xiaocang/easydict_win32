# PR #281 device evidence

Captured on ZEN14 on 2026-12-09 from the local Release x64 build at `80cb01cf`. The isolated settings directory had Markdown rendering enabled.

## Resize reflow

The same long result was captured at font scale `1.0`:

- At 1000 px window width, the result card measured 518 × 396 px and its content area 492 × 286 px (`shot-A-1000.png`).
- At 1400 px window width, the result card measured 830 × 309 px and its content area 804 × 199 px (`shot-B-1400.png`).
- At 620 px window width, the result content area measured 504 × 286 px. The bottom capture shows the final paragraph and end of the formatted result (`shot-C-620.png`, `shot-D-620-bottom.png`).

The result remained visible and the card height followed the rendered content during the resize sequence.

## Font scale

The settings slider changed from `1.0` to `1.4`. With the same result and a 1000 px window width, the content area grew from 492 × 286 px to 492 × 482 px; the rendered text visibly grew (`shot-G-font14.png`). The settings change was saved in the task's isolated temporary settings directory.

`shot-H-raw.png` records the same result after switching back to raw text.

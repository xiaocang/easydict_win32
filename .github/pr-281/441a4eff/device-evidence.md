# Wheel handling on device

Captured on ZEN14 on 2026-12-09 from the local Release x64 build at `441a4eff`, isolated settings, Markdown rendering on, Bing Translate as the only service.

## Horizontal gesture inside an overflowing code block

The result contains one long shell line, so the code block keeps its own horizontal scrollbar.

- `wide-code-block-before.png`: the block is scrolled to the left; the line is cut at "…System32 -Recur".
- `wide-code-block-after-hwheel.png`: after four `MOUSEEVENTF_HWHEEL` notches (real `SendInput`, window in the foreground, cursor over the block) the block starts at "32 -Recurse -File" and the scrollbar thumb has moved right. The card itself did not move vertically.

## Vertical gesture still reaches the page

With the window at 620x700 the card no longer fits, so the page has to scroll.

- `vertical-wheel-before.png`: page at the top, card partly below the fold.
- `vertical-wheel-after.png`: three wheel notches down over the card; the page scrolled up and the whole card is visible, including the code block still scrolled right from the test above.

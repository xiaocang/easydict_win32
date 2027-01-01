# Easydict Rust rewrite

This workspace is the isolated destination for the Rust implementation. The
existing .NET/WinUI application remains the behavioral reference and rollback
target while the migration is incomplete; none of its files are removed here.

## Portable preview for Windows

Extract the ZIP to a user-writable folder and run `easydict-rust.exe`.
This unsigned preview uses the same Easydict profile under
`%LOCALAPPDATA%` as WinUI. Back up that profile before testing.
Windows OCR uses the installed recognition languages. The optional
PP-OCR models and ONNX runtime are separate downloads.
The Rust executable runs without a .NET runtime. The MSVC build embeds
the original multi-size application icon and PerMonitorV2 manifest and
uses the Windows GUI subsystem, including for the piped OCR worker.

From the Rust workspace, run `./scripts/Build-Portable.ps1` to build
the locked release and create `Easydict-Rust-preview.zip` beside the binary.
Use `-OutputDirectory` to select another output folder. The archive contains
the app, the native messaging bridge, this README, the repository license
and the Magpie icon attribution and license.

The executable embeds the original 64-pixel service PNGs. Each UI thread
decodes icons on demand and reuses them in service settings, result cards
and saved entries. Accounts use the provider mark regardless of their
display name. GitHub has distinct light and dark variants. Entries with
unknown service IDs retain their labels without borrowing another icon.
Run `./scripts/Test-PortableTray.ps1 -Executable <extracted-exe-path>`
to launch a private test profile directly from PowerShell. It requires
Explorer registration, sends click notifications to that instance's own
tray callback and checks minimize, background close and second launch.
To verify an extracted build through the Rust test runner, set `EASYDICT_TEST_BINARY` to its absolute
executable path. Set `EASYDICT_TEST_REQUIRE_TRAY=1` to require successful
Explorer registration. Run on an interactive Windows desktop with the
OCR fixtures installed.

```powershell
cargo test --locked -p easydict-app --test ocr_flow -- --include-ignored --test-threads=1
```

## Current bootstrap

- In service settings choose 导入 MDX 词典, select a local file, choose
  windows and save. Existing WinUI dictionary entries are also recognized.
  Expand 管理 for the path, associated MDD files and a header and directory
  check. Add individual archives with 添加 MDD or detach one with 解除关联.
  重新扫描 replaces the list with the same-stem archive followed by numbered
  companions up to the first missing number. An explicitly empty resource
  list disables media. An absent list allows automatic discovery.
  移除词典 stages removal from all three windows. Undo before saving or close
  settings to discard the draft. Source and resource files stay on disk.
  Rust reads unencrypted MDX 1.x/2.x directories and opens only the required
  raw, zlib or LZO1X blocks. It follows up to five redirects and displays plain
  text, including when a definition spans multiple record blocks. Blocks
  over 32 MiB, entries over 2 MiB and protected dictionaries are
  unsupported. The live card can show up to six PNG or JPEG illustrations
  referenced by an entry in local MDD archives (same stem or numbered
  companions). Click a 词典发音 button to load a local WAV, MP3 or Ogg
  recording from the MDD archive. Click again to stop. Rust decodes mono
  and stereo Vorbis (8–96 kHz, up to 16 MiB of PCM). Other codecs depend
  on Windows. The app reads up to six recording links,
  loads audio on demand and keeps it in memory. Each encoded image or clip
  is limited to 8 MiB. Playback ends after at most 90 seconds. External URLs,
  scripts and CSS are not loaded. Only readable text goes into
  history and Anki. Local results support copying, speech,
  history, individual and grouped favorites, and Anki. Both `{Definition}`
  and `{Translation}` use the readable text. Screenshot lookups retain
  their own history kind. Disabled history still allows explicit favorites.
- Enable 本地词典输入联想 for up to five prefix matches after 150 ms of
  idle typing. Press Enter with a pattern such as `a?t*` for up to ten
  matches. Use Tab or Down to select, Enter to insert, or Escape to dismiss.
  Clicking a word also inserts it. The search reuses a current WinUI
  LexIndex v1 word table up to 64 MiB if present. Otherwise it reads MDX
  key blocks directly on a worker thread. Leading wildcards can scan all
  key blocks. No WinUI installation is needed for this workflow.

- `easydict-document`: open 长文档翻译 from the main window. Paste text or
  import UTF-8 / BOM-marked UTF-16 text and Markdown, or select PDF pages
  (for example `1-3,5`). PDF text is extracted with lopdf. Pages without usable
  text fall back to Windows.Data.Pdf rendering and local recognition with
  PP-OCRv6 when selected, otherwise Windows.Media.Ocr in the configured
  language. Blank pages are skipped. Inspect the
  editable source before starting translation.
  The window snapshots the main provider and languages, applies the glossary,
  translates distinct text spans once per job, retries each failed span once,
  and keeps the source for failed spans with a warning. The concurrency
  control honors LongDocMaxConcurrency (default 4, range 1–16). Workers
  translate unique spans concurrently and the coordinator restores their
  source order.
  For prompt-capable engines, 文档上下文 uses WinUI's
  LongDocEnableDocumentContextPass (on by default). This makes additional
  requests to the selected model and can incur additional charges. Only
  translatable spans enter the first pass. Protected Markdown code, URLs and
  formulas stay out. Logical pages and bounded text batches yield summaries,
  glossary votes and verbatim preservation hints. The most frequent rendering
  wins, with ties decided by page order. Only matching terms and hints are
  included in each translation request. Failed analyses fall back to available
  context or ordinary translation. LongDocCustomPrompt accepts optional
  {from} and {to} substitutions even with analysis off.
  A session history holds the last 50 jobs in memory. Enable
  保存到本机 to use a separate 50-job SQLite journal at
  `%LOCALAPPDATA%\Easydict\rust-documents.db`. This is opt-in on each launch.
  复用已译片段 follows EnableTranslationCache (on by default, saved on
  translation). The active journal indexes successful spans by exact text,
  language pair, engine and effective translation configuration. It never
  looks in the other store. 清空缓存 clears the current index and keeps
  resumable drafts. Deleting or expiring a job removes its index entries.
  Earlier Rust journals upgrade on open. Their existing spans remain
  available for resume only. When WinUI's `translation_cache.db` exists,
  查询原版缓存 enables an optional read-only fallback for this window.
  A match requires the WinUI service ID, both language enum names, uppercase
  SHA-256 of the UTF-8 source and the exact source text. These translations
  remain in the job for resume, outside the configuration-specific index.
  Original rows lack the model, prompt and glossary. Clearing the Rust index
  also switches this fallback off and leaves the WinUI database intact.
  The journal saves plaintext source, context summaries and terms when enabled,
  translated spans, file paths, provider
  label, languages, page range and progress. Each successful span commits
  independently. Cancellation stops further requests after in-flight work.
  Choose 恢复任务 to inspect a draft locally, then 续译未完成片段 to send
  only missing spans. Resume checks the input, format and provider/language
  label. Model, endpoint and glossary changes within a provider are not
  versioned. Deleting a job leaves its original and exported files intact.
  Markdown parsing retains syntax, code blocks,
  link destinations and math. Plain text protects common formulas and URLs.
  Export UTF-8 TXT, Markdown, escaped bilingual HTML or searchable PDF.
  Parley shapes the text with system fonts and Krilla embeds font subsets.
  The PDF selector honors DocumentOutputMode (Monolingual, Bilingual or Both).
  PDF import records logical page breaks with form feeds. With 保留 PDF 版面
  enabled, bilingual export inserts the selected nonempty original pages before
  their translations. For supported axis-aligned text, translations replace the
  original text at its baseline, preserving graphics and unchanged cells.
  For simple monochrome scans on white paper, the import worker locates
  horizontal ink bands in the raster already used for Windows OCR or PP-OCR.
  When every OCR line has a matching band, the job stores those positions
  and a digest of the recognized page. Export covers changed rows in white
  and draws searchable translations inside their original bounds. The original
  scan remains embedded under the overlay. This is not a redaction tool.
  For monochrome scans, the importer follows each cell's four borders.
  It supports merged rows and columns, empty cells and separate lines
  within a cell. Tables can be stacked vertically with titles, notes and
  single-column text separated by whitespace. Cells follow the order of
  their upper-left corners, with all lines of each merged cell kept together.
  OCR processes batches of nonempty lines without the grid lines.
  If line counts disagree, the importer retries the whole page and discards the cell map. Original rules remain visible.
  Broken or unruled tables, side-by-side tables and text touching rules
  are outside this detector's supported layouts.
  Settings → PDF 公式保护 accepts FormulaFontPattern and FormulaCharPattern
  using Rust regex syntax. Blank fields use the WinUI defaults. On import,
  supported text rows with over 30% of characters in matching fonts, lines with over
  20% math matches, and mostly numeric data are excluded from translation
  and context requests. Scans and fallback text use line content only.
  Jobs retain protected positions on resume. Reimport after changing the
  rules. Editing the source discards the PDF mapping. Lookaround and
  backreferences are unsupported.
  The document window's PDF 版面 selector persists LayoutDetectionMode.
  For supported selectable text, 自动 checks for text on both sides of the
  page before rasterization. With a local detector, the worker renders a
  preview up to 1024 px, maps the existing PDF runs to regions and table
  cells and tries vertical gutters before horizontal cuts. No OCR is needed.
  The saved reading order is checked against the original text on export,
  including after a restart. Ambiguous or incomplete assignments retain
  baseline order. The worker limits reordered text to 16,000 runs across
  1,500 pages per job. Older jobs keep their original order.
  视觉服务 (VisionLLM) asks the selected Gemini, OpenAI, Ollama or
  custom OpenAI-compatible service for text-page regions. VisionLayoutServiceId
  selects a service or AI profile. Each single import or batch needs fresh
  confirmation next to the destination and model. Supported text-layer PDF
  pages are sent as PNG previews up to 1024 px, including visible graphics.
  Scanned pages continue through local OCR only. The parent keeps credentials,
  disables redirects, accepts HTTPS or loopback HTTP and bounds responses
  to 1 MiB and 500 regions. Request errors disable further uploads for the
  task and revert to baseline order. No other layout mode sends previews.
  For scans, 自动 samples for likely columns or graphics, 规则 skips model inference
  and 本地模型 tries DocLayout-YOLO even on simple scans. An exact ruled
  table match takes priority. The PDF worker reuses the installed WinUI
  model in %LOCALAPPDATA%/Easydict/Models/doclayout_yolo.onnx and its
  onnxruntime.dll for one import. Import never downloads models. 版面模型
  checks both shared files off the UI thread. Explicit downloads use the
  Microsoft x64 ONNX Runtime 1.21.0 ZIP and DocLayout-YOLO from Hugging
  Face (fallbacks hf-mirror and ModelScope). The installer verifies exact
  sizes and SHA-256 before publishing missing files, preserving other
  versions. The 表格结构 option separately manages the 116 MB Xenova
  table-transformer-structure-recognition ONNX model (tatr_structure.onnx)
  from Hugging Face or hf-mirror. Confirmed deletion affects both apps
  and removes only the selected package. EnableTatrTableStructure defaults
  to true. In Auto and OnnxLocal, a detected table can load this optional
  model once per import, sharing the layout runtime. It partitions borderless
  tables into cells in row order, including merged cells. Overlapping
  detections, ambiguous ink, more than 400 grid positions per table or
  more than eight tables on one page fall back to standard page OCR.
  The importer splits at clear gutters, reads columns left to right after
  spanning titles and leaves detected figures and standalone formulas
  in the background. Missing models, ambiguous cuts or inconsistent OCR
  counts use the ordinary whole-page path. VisionLLM profiles keep their
  stored value and use rules until a supported mode is selected.
  To exercise the bundled synthetic raster fixture with English Windows OCR,
  set EASYDICT_TEST_BINARY to the built executable and run
  `cargo test -p easydict-app --bin easydict-rust scanned_columns -- --ignored`.
  Unsupported color pages, ambiguous bands, large gutters, unsupported rotations, complex
  forms and text that cannot fit use searchable A4 translation sheets.
  The scan map is limited to 500 rows per page, 1,500 pages and 12,000 rows
  per document. Export reports which source pages needed reflow.
  With layout preservation enabled, local bookmarks retain their titles,
  hierarchy and expansion state. Monolingual output targets the first
  translation sheet, bilingual output the original page. Destinations follow
  the actual number of reflowed pages. A section outside the page selection
  points to its first included descendant. Branches with no retained page
  and external actions are omitted. Bookmarks jump to the page top.
  Restored jobs verify the original PDF against its saved SHA-256 digest.
  Disable layout preservation for a missing or changed file. Editing the source
  or changing format also switches to reflow for both languages.
  Both creates an additional -bilingual.pdf using a hard link to a staged
  file, so an existing sibling cannot be overwritten. On file systems without
  hard links, export each mode separately. All formats stage their output
  beside the chosen destination before replacing it.
  Context and custom prompts bypass the legacy cache. Reusing a guide requires
  matching source, format, languages, service configuration and prompt. Clearing
  the cache keeps the guide available only to resume its original job.
  Select multiple files in Open to run a serial queue with per-file span
  concurrency. Choose an existing output folder and start translation to
  export PDFs. Exit the queue to return to the single draft or restore a job.
  Errors leave subsequent files eligible. Batch outputs use hard links to
  publish without overwriting, adding numeric suffixes for name conflicts.
  With reuse enabled, matching inputs and settings skip completed jobs whose
  outputs still exist in the selected folder. This follows the 50-job history
  limit and cache clearing. Output contents are not revalidated.
  Both single and batch PDF import use an isolated Rust process. A private
  pipe carries the path, page range, Windows OCR language (or local Paddle
  selection), progress, page map and UTF-8 text. The worker parses PDF data,
  analyzes layout, and renders scanned pages. For Paddle it sends raw pixels
  to the shared local OCR service. Cancellation stops the parser, as does
  a 180-second stall between page updates. PDF export uses a separate
  Rust process for template verification, layout and rendering. Each result
  streams into a parent-owned temporary file. Both outputs must arrive before
  publication. Cancellation and incomplete transfers discard staged files.
  A render that stalls for 180 seconds without a file event is interrupted.
  The Rust document worker handles context analysis, Markdown segmentation,
  deduplication, retries and ordered reassembly for single and batch jobs.
  A bounded pool in the app handles provider requests and cache access so
  credentials stay in the host. Responses can finish in any order. Successful
  spans stream back to the job journal before the final document is returned.
  Cancellation stops the worker. Resume passes saved spans to a fresh process.
  Text/HTML export still runs in-process. Complex layout reconstruction remains
  outstanding.
  Run `cargo test -p easydict-document reads_scanned -- --ignored` on a system
  with English OCR to verify recognition of a generated PDF without text.
  With PP-OCR Medium installed, set `EASYDICT_TEST_BINARY` to the extracted
  executable and run `cargo test -p easydict-app --bin easydict-rust scanned_pages_use_the_local_worker -- --ignored`
  to exercise both paths across a blank page, re-read the translated and
  bilingual sheets with Windows OCR and check per-page overflow fallback.
  The regular app test `document_window_import_translate_export` uses a
  headless Slint window, injected file paths and a loopback streaming provider.

- `easydict-core`: platform-independent domain models plus typed settings with
  lossless WinUI `settings.json` compatibility: known PascalCase fields are
  loaded/migrated, unknown fields are retained on save, writes are atomic.
  A raw-string writer preserves protected credential envelopes across
  unrelated settings saves. The shared `Language` catalog mirrors all 44 legacy
  states (auto plus 43 languages), their settings/ISO codes, aliases and
  display names, plus the legacy BCP-47 tags used for TTS voice matching.
- `easydict-youdao` supports Youdao OpenAPI v3. In 翻译服务, enable
  优先使用有道官方 API and enter the App Key and App Secret together.
  The WinUI YoudaoAppKey and YoudaoAppSecret fields use DPAPI and
  YoudaoUseOfficialApi selects the mode. Blank inputs keep saved values.
  测试 calls only the official endpoint using "hello". With both keys and
  the toggle enabled, the official API takes priority for all profiles and
  document spans. Network failures fall back to web translation. Service
  rejections, quota errors and cancellation do not trigger web requests.
  The official and free modes use separate cache scopes.
  The default is the no-key Youdao web translation protocol (dynamic signing
  key, MD5 signature, native TLS request, AES-128-CBC response decoding) and
  the legacy Youdao supported-language gate. Short interactive English
  and Chinese lookups try the web dictionary first. It supplies UK/US
  phonetics, parts of speech, meanings, forms and synonyms when available.
  On word lookups, the speaker beside 英 or 美 reads the English side
  (including translations into English). 原 and 译 read the source and
  target respectively. Click again to stop. Automatic voice selection
  prefers en-GB or en-US when installed. A manually chosen voice still
  takes priority. Restored results use the same controls offline.
  Missing entries fall back to ordinary translation. Long documents skip
  the dictionary request.
- `easydict-mt` adds Caiyun (彩云小译, `caiyun`) and NiuTrans (小牛翻译,
  `niutrans`). Configure them under 翻译服务 or in the main key field.
  Local keys use the original `CaiyunApiKey` and `NiuTransApiKey` settings
  protected with DPAPI. `CAIYUN_API_KEY` and `NIUTRANS_API_KEY` take priority
  at runtime. 测试 translates only “hello” from English into Simplified Chinese
  with the typed key or the active key. It does not record a history entry.
  Both providers support Main, Mini (including screenshots), Fixed, hover
  and document translation. They accept text only and skip grammar queries.
  Caiyun has 17 target languages. NiuTrans has 42 and accepts up to 5,000
  UTF-16 code units per call. Empty or malformed translations produce an
  error to prevent caching a false success. A shared client reuses connections
  to fixed HTTPS endpoints. Tests use loopback fixtures.
- Volcano (火山翻译, `volcano`) supports the same text workflows, automatic
  source detection and 41 targets including Classical Chinese. The limit is
  5,000 UTF-16 code units per request. In 翻译服务 enter both the Access Key ID
  and Secret Access Key to test or replace the pair. Clearing removes both
  DPAPI-protected settings (`VolcanoAccessKeyId` and `VolcanoSecretAccessKey`).
  The environment overrides local settings only when both
  `VOLCANO_ACCESS_KEY_ID` and `VOLCANO_SECRET_ACCESS_KEY` are set. Rust signs
  the exact request bytes with HMAC-SHA256 before sending them to Volcengine.
- `easydict-google`: Google Translate (`google`) uses the gtx sentences protocol with the HTML web-endpoint fallback
  used when gtx returns HTTP 429, with the legacy Google web language gate.
  Google Dict (`google_web`) uses the nested web response. As in WinUI,
  both services have separate automatic query switches and cache entries.
  Older Rust profiles saved as `google_web` now select Google Dict. Select
  `google` for Google Translate. Both public endpoints may be rate limited.
  Word queries read romanizations, meanings, alternatives and examples
  from the same gtx response. The app reuses one client per provider for
  Google and Youdao. Dictionary details survive a cache reload. Copy, TTS
  and history use the plain translation field.
- `easydict-deepl`: ports the WinUI DeepL modes: the keyless iOS one-shot
  protocol and the official `/v2/translate` API with free (`:fx`) or pro host
  selection, DeepL source/target language variants, UTF-16 web length limit
  and web-to-API fallback when a key is configured. The app version used by
  the unofficial web protocol is refreshed through the validated App Store
  lookup (24-hour cache, 15-minute retry backoff, 3-second timeout) with the
  legacy fallback version. `DeepLUseFreeApi`, `DeepLUseQualityOptimized`, the
  old `DeepLApiKey` DPAPI value and `DEEPL_API_KEY` are honored.
- `easydict-gemini`: native Gemini `streamGenerateContent?alt=sse` adapter
  with the legacy system instruction and user prompt, configurable model
  (`GeminiModel` / `GEMINI_MODEL`, default `gemini-2.5-flash`; blank overrides
  fall back) and 0..2 temperature clamp. SSE
  and raw JSON chunks are supported; `candidates[].content.parts[].text` is
  concatenated and final surrounding quotes are removed. The API key is passed
  as the legacy query parameter, but reqwest URLs are stripped from surfaced
  network errors so the key cannot leak. `GeminiApiKey` (DPAPI) and
  `GEMINI_API_KEY` are honored.
- Windows 本地 AI (`windows-local-ai`) supports Foundry
  Local server for translation, screenshots and grammar correction. Select
  the service in 翻译服务. In Windows 本地 AI, set the model ID
  (`FoundryLocalModel`, default `qwen2.5-0.5b`) and optionally a loopback
  URL (`FoundryLocalEndpoint`). Status, load and /v1 URLs are normalized
  to Chat Completions. With no URL, the first request runs
  `foundry service status` via foundry.exe on PATH. A network failure
  before streamed text causes one refresh of a cached CLI endpoint.
  Requests bypass proxies, do not follow redirects and send no API key.
  Cancelling or superseding the query interrupts CLI discovery, model
  lookup and streamed translation, including the wait for HTTP headers.
  The client drops the request without retrying or starting NLLB. The
  local server controls when it stops generating after disconnection.
  The cache separates provider mode, endpoint setting and model ID.
  The Rust implementation of `LocalAIProvider` supports WindowsAI,
  FoundryLocal, OpenVINO and Auto. In the MSIX build, Auto first checks
  whether Phi Silica is ready. When unavailable, or in the portable build,
  Auto tries Foundry Local and then an installed NLLB bundle on failure
  before any output. A Phi Silica generation error is surfaced directly.
  When a CLI-managed Foundry service is unavailable, use 启动并重试
  on the failed result. This can download the configured model. Once
  /models lists the requested model or an appropriate device variant,
  only that service retries with the original screenshot or grammar mode.
  Editing the source or cancelling prevents a late retry. Missing CLI
  installations show 安装指南 and 重新检测. Manual endpoints never
  trigger CLI startup or downloads from a result card.
- Windows AI · Phi Silica uses the Windows App Runtime 2 WinRT interfaces
  for streaming translation and grammar correction. Check the device with
  检查设备. Only 准备模型 requests preparation from Windows, which can
  download components. Changing the source cancels the pending operation.
  This requires compatible Copilot+ hardware and Windows AI permissions.
  An unpackaged process can receive access denied (0x80070005). The portable
  ZIP does not grant systemAIModels. The Rust MSIX uses a separate preview
  identity with the same capability and runtime dependency as WinUI.
  Run `./scripts/Build-Msix.ps1 -MakeAppx <path-to-x64-MakeAppx.exe>`
  with a recent Windows SDK to build an **unsigned** x64 package. Pass
  `-Publisher` matching the signing certificate subject and a four-part
  `-Version` when preparing releases. Sign through your release process
  before installation. The script neither installs nor trusts certificates.
  Run `cargo test -p easydict-windows phi:: -- --include-ignored --nocapture`
  to probe the installed runtime. On an unpackaged machine a permission
  denial exercises the error path only. Real generation needs a ready model.
  连接并列出模型 queries the local /models endpoint. With the URL blank,
  启动服务并加载模型 runs Foundry CLI service start if needed, then model
  load with the entered ID. This may download model files. Cancel stops
  waiting and interrupts pending CLI work. It does not remove downloads
  or shut down an already running service. Save to apply edited settings.
  Ordinary translation never starts the service or loads a model via CLI.
  The first uncached request resolves the configured model against the
  local catalog and reuses that result. Exact names win, then aliases
  starting with <model>-instruct- in NPU, GPU, CPU and other device order.
  If the catalog is unavailable, the request uses the entered ID.
  Tests exercise child process lifecycle with a fixture CLI and screenshot
  translation with a loopback catalog and streaming endpoint. No model
  download or Foundry installation is required for these tests.
- For offline translation choose Windows 本地 AI → OpenVINO · NLLB and
  enable Windows 本地 AI in the desired service lists (Mini for screenshots).
  The old `openvino-local-ai` ID is migrated to `windows-local-ai`, preserving
  enabled lists and manual query settings. OpenVINO is translation-only.
  The 43 language choices use the WinUI FLORES mappings. Automatic direction
  uses the local language detector. The input limit is 1,024 tokens including source
  language and EOS. Greedy decoding stops at EOS, padding or 256 tokens.
  The reusable encoder honors `OpenVinoDevice` (Auto/NPU/GPU/CPU) with
  a CPU fallback. The CPU decoder requests logits only. Inference sessions
  are released after 2–3 idle minutes. Cancelling a request or replacing
  a screenshot stops NLLB between inference steps. A waiting request checks
  for cancellation every 15 ms. Cold initialization finishes so the next
  request can reuse the model. An active ONNX call runs to completion.
  下载模型和运行库 retrieves the WinUI-pinned Xenova NLLB-200 distilled 600M
  int8 export from Hugging Face and Intel.ML.OnnxRuntime.OpenVino 1.21.0
  for Windows x64 from NuGet (about 952 MB total). The portable ZIP
  contains neither. Review the model license before use. Existing
  `%LOCALAPPDATA%\Easydict\Models\nllb-200-distilled-600M` files and the
  corresponding WinUI runtime are reused. The installer verifies SHA-256
  for the package, weights and tokenizers, checks the JSON configuration,
  and keeps verified files between attempts. Cancellation takes effect
  between reads. Restart after installing if another ONNX runtime was
  already loaded. A compatible ONNX Runtime DLL beside the executable
  or the original OCR worker can also provide CPU inference.
  Run `cargo test --release --locked -p easydict-nllb installed_model -- --ignored --nocapture`
  for actual English/Chinese translation. Set EASYDICT_NLLB_TEST_DEVICE=Auto
  to exercise hardware selection. To run the isolated screenshot regression,
  set EASYDICT_TEST_NLLB to a verified model directory on the same volume
  as TEMP with a compatible onnxruntime.dll in its parent, and run
  screenshot_to_local_translation_and_history with --ignored. Unset it
  afterwards for the standard suite.
- Claude Code (`claude-code`), Codex CLI (`codex`) and GitHub Copilot (`copilot`) support translation and
  grammar correction using an installed, signed-in native Windows executable.
  In 命令行翻译, choose a service, verify the model and executable, acknowledge
  the account and data-sharing risk, then save. Enable the service in the
  desired window profile. Each CLI receives the query through stdin, may
  send it to its provider and can consume subscription quota. A legacy
  enabled flag alone does not grant permission in Rust. Clearing the
  executable path selects discovery in user install folders and PATH.
  Shell wrappers such as .cmd are excluded. Use the full native .exe path
  for installations behind a wrapper. Only select executables you trust.
  The Codex adapter checks isolation flags, disables supported agent
  features and uses a read-only ephemeral session. Claude Code runs in
  print mode with tools disabled. Each invocation uses a fresh temporary
  directory, bounded output and a Windows job for process cleanup.
- AI 译文调整 follows WinUI's AiContextLabEnabled and AiWordRefinementLabEnabled
  settings. Both are off by default. On OpenAI-compatible translation cards
  (including screenshots), add context to revise the translation, or choose
  wording from the candidate list. Word refinement automatically requests
  suggestions after translation, cache hits and successful edits. This sends
  the original and translated text to the same provider again and may incur
  extra charges. Cancel stops waiting, but a submitted request may continue.
  Replies must preserve the exact text segmentation and chosen prefix.
  Confirmed revisions update history, copy, speech and favorites without
  overwriting the base translation cache. Context drafts are transient.
- For GitHub Copilot, install the native Copilot CLI. After granting CLI
  consent, use 登录 GitHub in service settings or the account editor.
  Enter the displayed code only at https://github.com/login/device.
  Choose an account if prompted. The client refuses plaintext credential
  storage and discards the code on cancellation or closing settings.
  The Rust client speaks SDK protocol 4 (tested handshake with
  copilot.exe 1.0.119). It requests a new session with no tools, disables
  config discovery and asks the runtime to delete the session after use.
  Local CLI logs or session data may remain, especially after cancellation.
  The limit is 8 MiB per frame and 32 MiB per invocation. Model refresh
  uses the signed-in account's models.list response. Login is shared with
  the CLI, including other profiles using it. Confirming 退出登录 asks
  account.logoutCurrent to sign out the previously displayed identity.
  The client then checks status again, including after account switches.
  A query has 120 seconds after capability probes. To test offline, run
  `cargo test --locked -p easydict-app --bin easydict-rust offline_cli_streaming_grammar_and_job_lifetime -- --ignored`.
- Magpie (`magpie`) supports streaming translation and grammar correction.
  In Settings, use 连接 Magpie to verify the gateway and list its models,
  or enter a model ID directly. The default gateway is
  `http://127.0.0.1:3425/v1/chat/completions`. Discovery verifies
  `/api/hello` before requesting `/v1/models`, with a four-second deadline
  and 512 KiB per response. Cancel discards pending results and skips any
  subsequent request. Local discovery uses the original attribution key.
  Remote gateways require explicit opt-in, HTTPS and a separate key. Changing
  the address drops the saved key. Redirects and system proxies are disabled
  for this provider. This build stores one independent Rust gateway in
  `RustMagpieEndpoint`, `RustMagpieModel`, `RustMagpieAllowRemote` and
  DPAPI-protected `RustMagpieApiKey`.
- On startup the Rust app reads version 1 of the WinUI `AiServiceProfiles`
  collection. Legacy service IDs and `ai-profile:<ProfileId>` entries route
  to their own account configuration for OpenAI, Ollama, DeepSeek, Groq,
  Zhipu, Kimi, OpenRouter, OrcaRouter, Gemini, Custom OpenAI, Magpie,
  Doubao, Claude Code, Codex CLI and GitHub Copilot. Choose the account in 翻译服务 for Main, Mini (including OCR)
  or Fixed, or select it for hover lookup. Disabled accounts are skipped.
  Imported API accounts use their own `AiProfileSecret:<ProfileId>:apiKey`
  and ignore global provider environment overrides. A profile using a legacy
  ID takes precedence over that provider's standalone settings. Account
  identity, configuration and revision participate in Rust cache keys.
  The current 8-bit service table allows 231 additional profiles. Invalid
  collections disable these AI providers until fixed.
- In 翻译服务 → 管理 AI 账户, choose a provider and click 添加账户. Select
  an account to edit its name, model, credentials and provider options.
  Save applies the full draft to the running app. A blank key keeps the
  stored DPAPI value. When changing endpoints, replace or explicitly clear
  the previous key. The first new profile of a legacy provider inherits
  references to that service. Deletion takes effect on Save and redirects
  window modes, hover, layout and text actions to the first remaining
  account of that type, removing references if none remain. Existing requests
  retain their original configuration and credentials. Changes made outside
  Rust require restarting.
- Each CLI profile uses its own model, program path and approval. Codex
  profiles also select reasoning effort. Existing WinUI profiles require
  explicit consent in the Rust account editor before use, including draft
  tests and model refresh. Editing the path clears approval. These profiles
  use the login of the selected executable, without an Easydict API key.
  Several profiles pointing to one installation may share a subscription.
  Refresh reads Claude aliases from `--help` or visible Codex entries from
  `debug models` and merges them with the built-in suggestions.
- 测试账户 uses the selected draft, including unsaved credentials, to
  translate a fixed English sentence into Simplified Chinese. This can
  consume provider quota. It bypasses history and cache and never saves
  the draft. 刷新模型 reads the provider catalog for OpenAI, DeepSeek,
  Kimi, Zhipu, OpenRouter, OrcaRouter, Ollama and Magpie. A refresh
  preserves the typed model. Pick an ID from the list to change it.
  OpenRouter catalog requests omit credentials. Ollama lists registered
  models first and requests cloud suggestions in parallel. If the local
  server returns 404 or 405 for suggestions, it tries the public Ollama
  catalog without sending credentials or source text. Closing settings,
  switching accounts, changing the endpoint or cancelling discards pending
  results. A request already sent may finish on the provider.
- Doubao Seed Translation uses the original `doubao` service ID, the
  `doubao-seed-translation-250915` model and the Ark Responses endpoint.
  It sends source text and translation options for 20 supported languages,
  including `zh-Hant` for Traditional Chinese. Only the source can be automatic.
  The service handles streamed text and skips grammar correction. Select Doubao
  in Mini to translate recognized screenshot text. Only the OCR engine receives
  the image. `DoubaoApiKey`, `DoubaoEndpoint` and `DoubaoModel` have corresponding
  `DOUBAO_API_KEY`, `DOUBAO_ENDPOINT` and `DOUBAO_MODEL` environment overrides.
- `easydict-openai`: OpenAI-compatible adapter with Chat Completions and
  Responses API support and presets
  for DeepSeek, Groq, Zhipu, Kimi, OpenRouter, GitHub Models, OrcaRouter and
  keyless Ollama, official OpenAI (`/v1/responses`, default `gpt-6-luna`) and
  optional-key custom endpoints, including legacy endpoints, default models
  and OpenRouter/OrcaRouter attribution headers. Custom OpenAI auto-detects
  `/responses` from the endpoint suffix. Responses requests fold the system
  prompt into `instructions`, send `input`, `stream`, `store=false`, optional
  `max_output_tokens`, and parse `response.output_text.delta` SSE events.
  Official OpenAI also ports legacy reasoning-effort selection and the
  GPT-5-family temperature compatibility override. It now uses the legacy
  translation system prompt and
  language-aware user prompt for chat models. Ollama adds `Standard`,
  `Concise` and `Custom` prompt styles with `{from}`/`{to}` substitution and
  clamps `max_tokens` to 2048..16384 based on UTF-16 input length. Both
  non-streaming and SSE `delta.content` streaming are ported; the Rust UI
  paints streamed deltas incrementally. Providers share a connection pool,
  with credentials attached separately to each request. Each keyed engine first reads its
  environment key (`OPENAI_API_KEY`, `DEEPSEEK_API_KEY`, `GROQ_API_KEY`, `ZHIPU_API_KEY`,
  `KIMI_API_KEY`, `OPENROUTER_API_KEY`, `GITHUB_MODELS_TOKEN`,
  `ORCAROUTER_API_KEY`, `CUSTOM_OPENAI_API_KEY`), then decrypts the legacy
  `*ApiKey` / `GitHubModelsToken` setting from in-memory settings. Custom
  endpoints can run anonymously; when a key is present it is sent as Bearer.
  OpenAI-compatible services share the legacy `OpenAILanguages` gate.
  Ollama uses its smaller legacy local-model language set and never sends an
  Authorization header.
- `easydict-cache` stores up to 500 results for 24 hours in
  `%LOCALAPPDATA%\Easydict\rust-translation-cache.db`. Interactive lookups
  include the effective model, endpoint, prompt, DeepL options and glossary
  in a configuration fingerprint. A worker imports the sibling Rust JSON
  ledger once on first use and leaves that file intact. It loads the digest
  and timestamp index, fetching result payloads on demand. Results including
  dictionary data and explanations are stored in plaintext. A transaction
  writes changed results, pending LRU timestamps and evictions. This cache
  uses SQLite WAL with NORMAL synchronization. A power failure may discard
  recent cache writes. The history ledger and job journal are separate. The UI
  attempts a nonblocking memory lookup before scheduling disk work. Repeated
  submissions share the active request. Two workers can run at once and
  only the newest waiting input is retained. Superseded HTTP requests may
  finish, but their callbacks cannot update the view, history or speech.
- `easydict-glossary`: when enabled (default), Simplified Chinese translation
  uses the original 31 built-in terms, then overrides from `CustomGlossaryTerms`
  and optional `glossary.txt` in that order. Rules accept `=>`, `=` and `→`.
  ASCII phrases ignore case and tolerate OCR whitespace between words.
  Replacement is longest-first in one pass and skips Markdown code, link
  destinations, URLs, emails, placeholders and formulas. Interactive and
  document jobs reuse the same index and fingerprint. To measure the warm
  matching step on synthetic mixed-language text, run
  `cargo run --locked --release -p easydict-glossary --example measure_terms`.
- Grammar correction uses the active profile's configured OpenAI-compatible,
  Ollama and Gemini services. Choose 纠错 directly or select the same explicit
  source and target with automatic direction off. With no eligible service,
  the button prompts for setup and same-language translation falls back to
  English (Simplified Chinese for English input). Manual services stay manual.
  Screenshot queries follow the same rules. Corrections skip the translation
  glossary and cache separately by explanation preference. 显示纠错说明
  (`GrammarIncludeExplanations`, on by default) controls explanations.
  Copy and speech use only the corrected text.
- `easydict-history`: newest-first JSON history ledger with exact dedupe,
  capacity bound, age retention and atomic persistence. Successful/cached
  results append to `rust-history.json` when `HistoryEnabled` is true.
  收藏本次查询 saves all successful answers as one favorite in service
  order. Later successes, including manual queries and retries, update the
  same favorite without overwriting notes, tags or pins. The group stays
  out of History and is independent of each answer's star. Searching
  Favorites includes every saved translation. Restore displays all the
  saved answers offline, with individual copy, speech and star controls.
  Use 重新查询 to run a new query with current settings. The snapshot
  includes grammar explanations and structured dictionary data. History
  and Favorites can search and display phonetics, definitions, examples,
  synonyms, word forms and alternatives offline. Copy and speech use the
  plain translation. The one-time WinUI import reads these fields when
  available and skips raw HTML and audio URLs. Existing Rust records
  without dictionary data remain readable and are not backfilled.
  Each successful result has its own star, including manual queries,
  screenshots and grammar corrections. A completed row can be starred while
  another service is still streaming. New entries and WinUI imports retain
  the service ID so identically named accounts can save the same text
  independently. Older JSON records without an ID still match by display
  name for primary services. They remain separate from additional AI profiles.
  Automatic recording defaults to off. Users can opt in and choose 1–3650
  days of retention. Starring a result with recording disabled saves it
  only in Favorites. Removing history keeps favorites, and removing the last
  star on a hidden record deletes it. Favorites survive age and capacity pruning.
  Older JSON loads with defaults. Exact repeats preserve favorite metadata.
  History and Favorites show 25 rows per page. Below 960 logical pixels
  details open separately. Search matches source, translation, service,
  languages, explanations, notes and tags. Filter by local calendar date,
  type and service, or by tag and pin in Favorites. Compare other stored
  services for the same source, languages and kind across requests.
  Restore loads the result without a network call. Rerun uses current settings.
  Notes allow 2,000 grapheme clusters and up to 20 tags of 40 clusters each.
  Leaving a changed favorite prompts to save, discard or cancel. Screenshot
  recognition can finish while editing, but translation waits for the choice.
  Cancel or a failed save keeps the draft and original input. Selection,
  hover, tray clipboard, profile shortcuts and exit use the same guard.
  Clearing or expiring History moves an active editor to the matching favorite.
  The one-time read-only import from `saved_items.db` includes hidden favorites,
  pins, tags, notes and starred results from other providers. Query and
  result favorites retain their separate metadata, even for the same preview.
  Existing Rust ledgers are not backfilled. In Settings → 历史记录, 清空历史记录
  requires confirmation and runs independently of Save. Clearing or expiring
  history hides starred items from History while keeping Favorites, pins,
  notes and tags. The Rust ledger is replaced atomically. The original WinUI
  database stays read-only. Retention runs at startup, every 24 hours, after
  saving a shorter limit, and when adding a record.
  Search for OCR to find screenshot translations and imported OCR records.
  Search for 截图翻译 or 文字识别 to distinguish them. Manual and screenshot
  translations remain separate even on cache hits. Silent OCR does not add history.
- `easydict-windows`: native Win32 platform services. Clipboard Unicode read
  and write are implemented directly through OpenClipboard/GlobalAlloc/
  SetClipboardData and wired to the app's Paste source / Copy result buttons.
  Global shortcuts use RegisterHotKey/UnregisterHotKey with message-only
  windows so the Slint message pump dispatches each WM_HOTKEY before polling; the app optionally registers ShowWindowHotkey when
  enabled in migrated settings. WM_HOTKEY hides only a visible foreground
  window; a background or hidden window is shown, restored if minimized, and
  activated.
  An enabled Win+Space binding temporarily replaces Windows input-language
  switching. The settings page previews this effect and notifies on activation.
  Only the exact chord is claimed. Extra modifiers and injected key events
  pass through. Rebinding, disabling the last owner or exiting releases the
  hook. Repeated Space downs trigger once per press, and no keystrokes are
  logged. The first enabled slot wins if two slots request Win+Space.
  Mini and Fixed also register a Shift variant unless Shift is already
  present. These bindings toggle visibility without reading the selection,
  stop speech on hide and invalidate pending shortcut captures. Explicit
  bindings take priority. Bare F1–F24, numpad and OEM keys, whitespace and
  full-width plus separators follow WinUI. Other bare keys are rejected.
  Release builds show changed registration conflicts once using the WinUI
  AcknowledgedHotkeyRegistrationWarnings signature. A successful reload
  clears the signature. Background startup waits for a visible panel.
  悬停取词 uses the WinUI HoverWordLookup settings. It is off by default
  and starts a 50 ms timer only when enabled. Hold Ctrl (or Shift / Alt)
  and dwell for 350 ms by default, configurable from 10 to 600 ms. None
  triggers without a key. While active, the app can send the word under
  the pointer to translation providers. Auto tries enabled Youdao and
  Google Dict first, then enabled MDX dictionaries and remaining providers.
  Local previews share the main reader cache and skip MDD media. A specific choice
  restricts requests to that service, including when a legacy service is
  unavailable. The hover cache is memory-only and no history is recorded.
  A worker checks UI Automation TextPattern word bounds, then optionally
  runs local Windows OCR on a 320 × 64 DIP area around the pointer, clipped
  to the virtual desktop. Below 150% scaling the first pass is enlarged 2×.
  Small text can trigger a second pass from the same pixels. Overlapping
  hits prefer the smallest word box. English I/l correction applies only
  to OCR guesses, leaving accessibility text unchanged. No image
  goes to a translation service. Identified password fields are skipped,
  but applications with inaccessible custom controls may not flag them.
  Disable OCR fallback to require accessible text. A nonactivating preview
  shows the word, translation and provider. It follows the word bounds from
  UI Automation or OCR, moving above the word at the bottom of the screen.
  The area between the word and preview keeps the query active. Selection
  actions take priority over hover, and both popups use the application
  color scheme. Releasing the trigger or moving
  away dismisses it. In-flight calls can finish after dismissal. Click 打开 ↗
  to query the word with the Mini service list. The preview displays
  two distinct readings at most, six definition lines with four meanings
  each, and up to three alternative translations.
  Below 960 logical pixels, the input, language bar and services stack in
  one column. Expand an idle service to check its query mode without sending
  any text. The cube menu includes history, documents, quick start, grammar
  and automatic direction, plus minimize and close. Drag the space between
  the pin and favorites to move a narrow window, double-click it to maximize
  or right-click for the Windows system menu. The top edge resizes the panel.
  Wider windows put results next to the input and
  move documents and quick start into the Easydict menu. Enter submits text.
  Shift+Enter and Ctrl+Enter insert a line break at the selection. Use
  Page Up and Page Down in the editor to scroll the results by one visible
  page without changing the source selection. Modified keys stay with the
  editor. The source card supports IME pre-edit, undo, redo and a context
  menu. 复制原文 copies the complete input without triggering clipboard
  monitoring. The paste tool still replaces the source. Cancel
  drops queued work and ignores late replies. A request already sent to a
  provider can still finish.
  As in the current WinUI app, Main, Mini and Fixed share a window.
  Its outer frame uses WindowWidthDips and WindowHeightDips, falling back
  to WindowWidth and WindowHeight, then 600 × 700. The 400 × 500 DIP
  minimum is capped at the monitor work area. On close, ordinary windows
  save their dimensions. Hidden, maximized and minimized frames are ignored.
  EnableDpiAwareness=false reads physical sizes without writing them back.
  The shared pin uses AlwaysOnTop. Legacy Mini/Fixed positions and pins
  remain untouched. After translation starts, switching to another app
  hides the unpinned window and stops speech. Without a tray icon or a
  working show shortcut it minimizes instead, preserving taskbar access.
  Settings, document windows and saved-item navigation cancel auto-hide.
  Enable
  Ctrl+Alt+M or Ctrl+Alt+F to translate a selection with the Mini or Fixed
  list. With no selection the shortcut focuses input for one routed query.
  Subsequent ordinary queries use Main. Screenshot translations use Mini in
  the shared window, including its manual/automatic service flags. The 翻译服务
  section in settings has separate Main, Mini and Fixed lists. Check a service
  to show it and use its switch for automatic or manual queries. Select
  调整顺序 to move rows up or down, then save. The Mini order controls
  screenshot results. Enabled rows appear first on reload. Unrecognized
  service IDs remain in the file when known services move.
  Automatic rows
  send text to their respective providers, manual rows wait for 查询, and
  disabled rows receive nothing. Unsupported services remain in the settings
  file. Up to two rows run concurrently with independent streaming results.
  Editing the input invalidates queued work and callbacks. A result row
  supports copy, pronunciation, collapse and retry. Click 诊断… during a
  request or click the elapsed time / cache label afterwards to inspect
  per-service timings. The waterfall refreshes every 250 ms while active.
  It covers routing, cache access, queue wait, provider execution, blocking
  HTTP headers, response reading, streaming and dispatch when applicable.
  Local dictionary lookups have their own timings. Copy exports only phase
  names, status and times. Changing the query discards the previous report.
  The WinUI setting
  `HideEmptyServiceResults` defaults to true. Unmatched local dictionary
  rows collapse in gray below other services in their configured order.
  Manual, pending and failed rows keep their place. Turn the setting off
  to inspect individual misses. Collapsing a result preserves its content. The toolbar follows the first
  successful row in profile order. Choosing an engine under 更多操作 selects
  one Main provider until the Main service choices are edited again.
  Bing Translate uses the WinUI service ID `bing`. It sends text to
  www.bing.com (which may redirect to cn.bing.com) or directly to
  cn.bing.com when international services are disabled. No API key is
  required. Regional sessions stay in memory and cache keys are separate.
  Inputs over 3000 UTF-16 units are rejected instead of silently truncated.
  The 启用国际服务 switch reads and saves WinUI's `EnableInternationalServices`
  (default true). Turning it off skips Google Translate, Google Dict, DeepL,
  OpenAI, Gemini, Groq, GitHub Models, OpenRouter and OrcaRouter in new
  translations, including screenshots, hover, practice and documents.
  Saved profile order and automatic/manual choices survive toggling. This
  setting only covers the listed service IDs. Other online services and
  custom endpoints can still send requests.
  Fresh profiles use Google or, for zh-CN and zh-Hans-CN Windows display
  languages, Bing with international services off. A fresh packaged profile
  also includes Windows Local AI when Phi Silica reports Ready or NotReady.
  This probe never prepares a model. Existing lists, including empty ones,
  skip the model probe. A saved international switch overrides locale defaults.
  For other display languages a network failure on an international service
  in China Standard Time can also switch unconfigured profiles to Bing.
  The switch updates Main, Mini and Fixed without resending the failed text.
  Saving Settings or explicitly selecting a provider prevents automatic
  migration. A window-size save alone does not count as a user choice.
  A second hotkey can trigger selection translation using the legacy
  `TranslateSelectionHotkey`/`EnableTranslateSelectionHotkey` settings. A
  dedicated UI Automation worker reads the focused element's TextPattern
  selection ranges (first non-whitespace range), returns empty for unsupported
  patterns, and enforces an 800 ms timeout from the UI worker. Explicitly
  empty UIA selections skip clipboard fallback. Known Electron processes use
  a clipboard-first capture with a 1200 ms wait; other eligible apps retry
  through the clipboard for 450 ms when UIA reports no usable selection.
  Terminals, this process, and targets whose process cannot be identified
  never receive synthetic Ctrl+C. The fallback snapshots clipboard text and
  empty state, preserves held modifier sides, sends Ctrl+C with the legacy
  synthetic-key marker, polling the clipboard sequence number, and restores
  the clipboard only while the captured sequence remains current. Text that
  was already identical stays untouched, an originally empty clipboard is
  cleared, and a non-text original is left as-is because arbitrary formats
  cannot be reconstructed. The app suppresses its clipboard monitor while a
  selection capture is active so the temporary copy cannot trigger
  auto-translation.
  One Rust instance owns the hotkeys and settings in each desktop session
  and local profile. Manual relaunch shows that instance. Launch with
  `--ocr-translate` or pass `easydict://ocr-translate/` as an argument to
  start a capture in the existing process or after a cold start. The portable
  build registers the link handler only when you enable 用 Rust 版打开
  easydict:// 链接 and save. Disabling restores the previous per-user
  command and metadata if Rust still owns the command. Windows default-app
  choices can override the registration. The MSIX declares the scheme in
  its manifest and leaves handler selection to Windows.
  登录 Windows 时启动 is separate from hiding the window on startup.
  Settings reads Windows on open. Saving a changed toggle updates the
  per-user Run value named Easydict Rust Preview for the portable app,
  leaving the WinUI Easydict entry untouched. The MSIX uses its disabled-by-
  default EasydictStartup task and reports Task Manager and policy restrictions.
  The effective setting is recorded in LaunchAtStartup after an explicit
  change. Opening settings or saving unrelated preferences never enables it.
  The registry round-trip test targets a unique temporary HKCU subtree
  (`cargo test -p easydict-windows --lib integration:: -- --include-ignored`).
  Enable 在桌面和资源管理器右键菜单中显示截图翻译 and save to add
  OCR 截图翻译 · Easydict to the file and desktop/folder background menus.
  It runs the quoted Rust executable with `--ocr-translate`. No selected
  file or path is passed. The two per-user entries use a separate Rust
  name and a single registry transaction. Disabling removes only matching
  registrations. The packaged build delegates the operation to the bundled
  bridge outside the desktop process. After moving the app, re-enable the
  entry in its new location. ShellContextMenu records explicit changes.
  Test both verbs with `cargo test -p easydict-windows --lib shell_menu:: -- --include-ignored`
  in a writable test environment. The test uses an isolated HKCU subtree.
  `--startup` starts hidden only when MinimizeToTray and
  MinimizeToTrayOnStartup are enabled and the shell accepted the tray icon.
  The native tray uses Shell_NotifyIconW with its own callback window.
  MinimizeToTray hides a minimized window only with a registered tray icon.
  If Explorer rejects registration, minimizing leaves a taskbar button.
  Background close also keeps this button when the show shortcut is unavailable.
  The More menu includes Exit while the tray is unavailable. Transient failures retry with capped
  backoff. A denied registration waits for a replacement taskbar.
  Left/double-click shows and activates the main window. Right-click builds a
  native Win32 popup menu with Show, Translate Clipboard, OCR Translate,
  Mini, Fixed, Quick Start, Settings and Exit commands. Like WinUI, the Mini and Fixed
  tray toggles show or hide the shared window. OCR, Mini and Fixed labels
  show the current shortcut or disabled state. The tray embeds the original
  Default, E, AJP and 文 artwork for light and dark taskbars. It refreshes
  after a theme or icon change and handles Explorer's TaskbarCreated broadcast.
  In 外观, AppIconId controls the shared window and taskbar independently
  of TrayIconId. Both selectors preview the embedded artwork against the
  settings theme. Windows uses the window theme for the small and large
  application icons and the taskbar theme for the tray. Moving between DPIs
  refreshes the window icon sizes without loading new images on every poll.
  Command IDs are queued atomically and executed on the Slint timer thread.
  Show activates the window, Translate Clipboard fills the source box and
  invokes the selected engine, Settings opens the engine settings window, and
  Exit quits the Slint event loop. 浏览器截图翻译 opens Chrome or Firefox
  native messaging setup. The same actions and extension store links are in
  the tray section of settings. Keep easydict-native-bridge.exe beside the
  desktop executable. An explicit confirmation installs a separate host
  under %LOCALAPPDATA%\Easydict\browser-bridge-rust for each browser and
  switches its current-user com.easydict.bridge mapping. Run setup again to
  update the copy after upgrading, or disable it to restore the previous
  mapping. The extension is installed separately. The host accepts only
  explicit ocr-translate requests, with a 1 MiB frame limit. It signals
  the running Rust app for this profile and session. It never starts
  Easydict itself or sends recognized text or images back to the browser.
  The browser registration test uses a temporary HKCU subtree and is opt-in
  (`cargo test -p easydict-windows --bin easydict-native-bridge -- --include-ignored`).
  The packaged startup regression sends real framed requests to the host
  with and without a running app.
  快速上手 opens from the main window or tray. It also appears once for a
  new profile on ordinary startup, respecting legacy QuickStart progress.
  Launch arguments bypass it. Selection and screenshot walkthroughs play
  offline inside the guide without capturing the desktop. Practice submits
  the selected part of the sample to enabled automatic Mini services, with
  at most two concurrent workers and a 60-second UI deadline. The first
  nonempty result wins. Leaving the page ignores late results. The support
  invitation provides a selectable project address after successful practice.

  HTTP proxy preferences use WinUI's ProxyEnabled, ProxyUri, ProxyBypassLocal
  and ProxyBypassChina. Restart after saving to replace the shared connection
  pools. When disabled, reqwest keeps its default environment behaviour.
  The proxy applies to translation, remote vision OCR, model catalogs and
  built-in PP-OCR and NLLB downloads. Local vision OCR, Foundry Local and
  Magpie keep their dedicated direct connections. External tools retain
  their own network configuration. Use an HTTP or HTTPS proxy origin without
  credentials, path or query. An invalid enabled address blocks requests on
  the shared transport until corrected and restarted. Local bypass covers
  loopback, localhost and single-label hostnames. Mainland bypass matches
  .cn and the WinUI service domains on complete label boundaries.
  Run `cargo test -p easydict-http` for offline routing checks.

  外观 → 使用 Markdown 排版译文 enables native formatting for completed
  translations (off by default, MarkdownResultRenderingEnabled). Switch
  individual cards back to source with 查看源码. Headings, lists, quotes,
  emphasis, fenced code and pipe tables render locally. Links and images
  never initiate network requests. Math remains literal. Large responses
  (over 256 KiB, excessive nesting, blocks or table cells), streaming text
  and dictionary details use plain text. Copy, history and Anki keep the
  original response.

  Anki 制卡与字段模板 in settings opens the AnkiConnect v6 setup window.
  Enable it and click 连接 with Anki and the add-on running. Choose a deck
  and note type, map the fields, then save in that window. The default
  endpoint is http://127.0.0.1:8765/. This dedicated client connects
  directly to the configured HTTP(S) address and refuses redirects.
  Field templates are saved per note type using WinUI's AnkiFieldTemplates
  JSON string. {Word}, {Translation}, {Phonetic} and {Definition} expand
  once, escaping lookup text as HTML and replacing newlines with <br>.
  Template markup itself is preserved.
  Choose 添加到 Anki under the result’s more button or use the preferred
  Anki button to preview and add one note, including
  when history recording is off. Quick add skips preview only on that
  explicit click. Remember-last uses a successful destination as a pair
  when a field mapping still exists. Duplicate notes are disallowed.
  If an add request is interrupted, check Anki before retrying.

  Text actions appear under 更多操作. Open 文本操作与划词按钮 in settings
  to add, rename, remove, enable, reorder or reset actions. The first four
  enabled actions marked 划词 appear beside 译. New profiles offer Google,
  Bing, GitHub, Wikipedia and Baidu searches in the menu only. A saved
  empty TextActions list stays empty. RunService performs just the specified
  service query, including manual services. OpenUrl opens the default
  browser after an explicit click. Use HTTP(S) templates with {encodedText}
  or {encodedTranslation} and optionally {from} and {to}. All substitutions
  are percent-encoded. Without a translation the source text is substituted.
  Placeholder hosts, credentials and unknown placeholders are rejected.

  鼠标划词翻译 watches for a drag or repeated click in another application.
  A transparent strip appears above the end of the selection for up to five
  seconds. It uses the selected tray icon for Mini translation and up to
  four service icons or URL glyphs with hover tooltips. Buttons scale with
  the monitor DPI and stay in its work area. Press and release on the
  same button to run it without activating the strip. Drag away to cancel.
  The observer itself sends
  no text to a translation service. MouseSelectionTranslate defaults to
  true, and changing it in settings takes effect without restarting.
  MouseSelectionPopDelayMs caps the pre-query wait. MouseSelectionExcludedApps
  and MouseSelectionGameExcludedApps use process names, with or without .exe.
  The default game list follows WinUI DefaultGameExclusions.cs.
  The worker checks foreground ownership and password state, then uses
  Windows UI Automation or the native EDIT selection range. Selection
  shortcuts capture the original window and process at WM_HOTKEY delivery.
  Changing focus before the request starts or finishes discards stale text.
  Mouse and hotkey reads share a lazy MTA worker with a 200 ms queue wait
  and 800 ms UIA timeout. TextPattern2 can recover a selection missed by
  TextPattern. A stalled provider cannot spawn additional UIA workers.
  Two confirmed non-text clipboard responses pause selection for that
  application for five minutes. A successful text read resets its counter,
  a timeout leaves it unchanged, and Electron and terminals are exempt.
  Only applications
  explicitly listed in MouseSelectionCopyAllowedApps can fall back to Ctrl+C
  on an unavailable selection provider. Terminals and VS Code are excluded
  from automatic copy. Set EASYDICT_DEBUG_DISABLE_MOUSE_SELECTION_TRANSLATE=1
  to disable the observer for diagnostics.

  The main window and tray offer 截图翻译. Drag across the dimmed virtual
  desktop to select a region. Double-click a highlighted window or child control
  to capture it. Scroll down to select its parent and up to return to a child.
  Double-click blank desktop space to start a selection without holding the
  button, then click the opposite corner. Right-click or Escape resets an
  active selection, or asks for confirmation before leaving detection mode.
  The selector freezes the virtual desktop once and snapshots window bounds.
  Its 8× magnifier, coordinates, pixel color, size label and instructions are
  drawn on a separate buffer. OCR uses only the confirmed crop of the frozen
  frame. Both desktop surfaces are released before recognition. The virtual
  desktop is limited to 67,108,864 pixels and the crop to 16,777,216 pixels.
  By default a dedicated worker runs Windows.Media.Ocr
  locally using the legacy OcrLanguage setting or Windows profile languages.
  Windows OCR skips uniform RGB margins on strips with aspect ratio at least
  8:1 in either direction, retaining 24 pixels of padding where possible.
  It reads the original row stride without making a cropped frame copy.
  Captures exceeding the engine dimension limit are fitted proportionally.
  Both local screenshot modes send bounded BGRA frames over private pipes to
  the same Rust executable in worker mode. The worker starts before any UI,
  hotkey or single-instance initialization. Windows OCR keeps its process and
  WinRT recognizer for up to 60 seconds of inactivity for the same recognition
  language. Each capture still has its own 60-second deadline. PP-OCRv6 reuses
  one process for matching model, thread count and GPU settings, with a
  120-second deadline per capture. The two backends share a single idle slot.
  A failed Paddle startup leaves the previous Windows fallback available.
  Each request sends fresh pixels and discards the frame after recognition.
  A new screenshot or silent OCR shortcut supersedes pending recognition.
  Tray and secondary OCR launches also replace it. Replacement dismisses an
  open selector or its exit prompt. 取消识别 and replacement terminate an active
  local worker, including blocked pipe I/O. Only the current job may update
  the source, start translation or copy the recognized text.
  If the Windows worker cannot start, exits, times out or reports an error,
  retry Windows OCR once in-process with the same validated pixels. This
  also applies to Windows fallback from PP-OCR when enabled. An empty result
  or a cancelled request does not start a retry. An in-process WinRT call
  cannot be killed mid-call. Cancelled results are discarded on return.
  For Windows OCR diagnostics only, `EASYDICT_DISABLE_OCR_WORKER=1` opts out
  of isolation and its timeout. Stored `UseOcrWorker=false` is ignored.
  Hover lookup and PDF recognition do not use this screenshot worker.
  Run `./scripts/Measure-WindowsOcr.ps1 -Executable <path> -Runs 21` with
  English OCR installed, then repeat with `-Fresh` for a new process per
  request. The script verifies alternating generated 600×120 text images
  in memory, excludes the first sample and reports median and p95 time
  through the worker pipes. Use `-WideStrip` for a 3840×240 selection. Capture, UI and translation are excluded.
  In Settings, 截图与静默识别 also offers Ollama Generate and custom vision
  services using Chat Completions or Responses. Set the full endpoint, model,
  prompt and optional custom API key. Check the image permission and save
  to send selected regions as PNG to that endpoint for both screenshot and
  silent OCR. Old profiles without this endpoint-specific permission continue
  using Windows OCR for unapproved endpoints.
  The vision encoder preserves RGB and ignores the Windows alpha byte.
  Only frames with identical R, G and B at every pixel use grayscale.
  It streams lossless PNG rows into the Base64 request string and checks
  for cancellation between rows. Ollama receives raw Base64, Chat and
  Responses use PNG data URLs. No screenshots are written to disk by the
  encoder. Compare against the previous RGBA encoder with
  `cargo test --release --locked -p easydict-app --bin easydict-rust vision::image::tests::encoder_latency -- --ignored --nocapture`.
  It reports median encode time and Base64 bytes for generated patterns
  over nine measured runs per size. Capture, JSON, network, inference
  and translation are excluded.
  PP-OCRv6 runs locally in Rust with ONNX Runtime (1.18 or newer, tested
  with 1.21). Place onnxruntime.dll next to the executable or use an installed
  Easydict OCR worker runtime. The system copy is tried last. Select Tiny,
  Small or Medium and download the model in settings or reuse the WinUI
  model directory under %LOCALAPPDATA%/Easydict/Models/PpOcrV6. Downloads
  use pinned PaddlePaddle revisions and check artifact sizes before publishing.
  The settings page shows byte progress and can cancel a download even
  during a stalled request. 框选测试 runs the selected model, CPU thread
  count and DirectML preference before saving. It skips Windows fallback,
  translation, history and clipboard writes. 移除模型 requires confirmation,
  releases the cached worker and removes only the catalog files. A model
  shared with WinUI will be unavailable there too. Extra files in the model
  directory prevent removal.
  The CPU thread limit, optional DirectML acceleration and Windows OCR
  fallback apply to both screenshot shortcuts. Fallback uses the original
  captured pixels. A single session pair is reused for five minutes of idle time.
  Scanned PDF pages use that same local PP-OCR worker when selected. For all
  other engines, including HTTP services, PDF recognition stays on Windows OCR.
  Embedded text bypasses recognition. Blank pages are skipped. Old profiles
  using OcrModel for a PP-OCR model migrate to PpOcrV6ModelId on save.
  HTTP vision endpoints accept only HTTPS and loopback HTTP. Changing endpoints clears the stored OCR key unless replaced.
  New keys are protected using per-user DPAPI. Requests do not follow redirects.
  Custom services retry truncated output up to 4096 tokens. Cancellation
  drops the HTTP request even while waiting for headers or a partial response,
  and prevents further retries. A server may continue processing data already
  sent. The client still limits each response to 4 MiB.
  Only recognized text enters the normal translation pipeline, which may send
  it to the selected provider. The built-in selector never saves or copies
  the image. In 全局热键, enable 使用 Windows 截图工具 (RustUseWindowsSnipping)
  to use the WinUI app's ms-screenclip flow for both screenshot shortcuts.
  Windows then copies the image and may save it automatically. Silent OCR
  replaces the clipboard image with text on success. On failure or cancellation
  the image can remain. Cancelling the job stops waiting for the system tool.
  Press Escape to dismiss its overlay. The app waits up to 60 seconds for
  a new bitmap from the Windows snipping app or a system clipboard proxy
  observed during selection. It rechecks ownership and sequence under the
  clipboard lock. Unrecognized install paths may require switching back to
  the built-in selector. Both paths use the same OCR endpoint permissions.
  Install Windows OCR language features for the desired languages. Oversized
  regions are rejected at the engine limit. The settings window lists installed
  OCR languages by display name and tag. Refresh the list after installing
  a language pack. Custom tags and the automatic option remain available. The recognition worker retries
  blank or small text with bilinear enlargement up to 4x, bounded by the
  engine and a 16-megapixel budget, keeping the more complete reading.
  Screenshots and hover captures write BGRA rows directly to a locked
  Windows SoftwareBitmap. The resize path retains two horizontally blended
  rows and one output row instead of staging a full enlarged image. Scanned
  PDFs using Windows OCR pass the decoded bitmap directly to OCR. A retry reads its pixel
  rows under a read lock, excluding padding.
  To compare preparation costs with the previous scalar resize and DataWriter
  copy, run
  `cargo test --release --locked -p easydict-windows ocr::bitmap -- --include-ignored --nocapture --test-threads=1`.
  This checks all four channels against the scalar reference and reports
  medians of 11 alternating runs after warm-up. The measurements exclude
  capture, recognition and translation. For worker latency including OCR,
  add `-SmallText` to Measure-WindowsOcr.ps1 to exercise the enlargement
  path on 1280×720 images with 24-pixel text.
  Enable the screenshot shortcut (Ctrl+Alt+S) or silent OCR shortcut
  (Ctrl+Alt+Shift+S) in settings. Silent OCR writes the recognized text to
  the clipboard and skips the app's clipboard translation monitor. New
  Rust profiles keep global shortcuts opt-in.
  Word spacing uses bounding boxes, punctuation, and CJK boundaries. Rotated
  lines use text-only spacing. Rows are grouped by height and vertical position.
  Run `cargo test -p easydict-windows ocr:: -- --include-ignored --test-threads=1`
  on a Windows desktop with English OCR to exercise generated text, cancellation
  and region capture over a temporary test window.
  Run `cargo test -p easydict-app --test ocr_flow -- --ignored --test-threads=1` to launch
  the real application with an isolated profile, send a screenshot hotkey
  message, recognize a controlled window, and verify the request and saved
  translation using a loopback Ollama-compatible streaming response. This
  exercises native OCR plus three loopback vision API fixtures, including PNG
  decoding, control-field fallback, token escalation and translation cache hits.
  To test Windows Snipping Tool interactively, set EASYDICT_TEST_NATIVE_SNIP=1
  and run just screenshot_to_local_translation_and_history with --ignored
  --nocapture. Select the HELLO WORLD test window three times (translation,
  cache hit, silent OCR). This replaces the clipboard and Windows may
  auto-save the snips. Use an empty clipboard or save your work first.
  If the shell refuses activation from the Cargo build path, copy the test
  executable to a short local path and set EASYDICT_TEST_BINARY to the
  absolute path of the portable app. Unset EASYDICT_TEST_NATIVE_SNIP for
  the standard automated suite.
  Native capture copies standard 32-bit CF_DIB rows directly and falls back
  to GDI for other layouts. Both paths normalize alpha after closing the
  clipboard. Run `cargo test --release --locked -p easydict-windows compare_native_bitmap_copy -- --ignored --nocapture`
  for median copy times over 15 alternating runs at 1920×1080, excluding
  clipboard format negotiation, recognition and translation.
  The PP-OCRv6 case uses the installed Medium model with fallback disabled.
  Run `cargo test --release -p easydict-ppocr latency -- --ignored --nocapture --test-threads=1`
  to measure preprocessing, text box extraction, CTC decoding and first versus repeated inference on generated text.
  The detector consumes horizontal runs of adjacent pixels and checks both
  neighbouring rows, including diagonals. Run `cargo test --release -p easydict-ppocr postprocessing_latency -- --ignored --nocapture`
  for a model-free benchmark using a synthetic 1920 x 1088 map and 80 CTC steps.
  Set EASYDICT_BENCH_DML=1 for DirectML.

  DPAPI `edcred1:user|machine:<base64>` credentials are decrypted via
  CryptUnprotectData with the original scope-specific optional entropy. Rust
  writes legacy-compatible current-user `edcred1:user:` envelopes via
  CryptProtectData and the same entropy; plaintext buffers are zeroed after
  encryption. Legacy `edloc1` AES-GCM machine-key values are reported
  unsupported, not guessed.
  Clipboard monitoring uses GetClipboardSequenceNumber on the existing 60 ms
  UI timer when enabled. A lazy background worker reads Unicode text and checks
  the sequence under the clipboard lock. Only the latest change can populate
  the main input or translate when AutoTranslate is enabled. Edits cancel pending
  reads. The monitor skips excluded foreground apps and games, visible Mini and
  Fixed panels, active OCR and the saved-items view without replaying those copies.
  Copying
  a result records the resulting sequence number to suppress self-created
  clipboard events. Clipboard-monitoring and auto-translate buttons update
  shared atomic runtime state immediately and persist both settings. Selection
  capture also pauses the monitor until its clipboard restoration completes
  and then resynchronizes the observed sequence.
  Speech and settings share a lazy background worker. It enumerates Windows
  SpeechSynthesizer and SAPI voices, removes duplicate names and caches the
  catalog until refresh. A new utterance cancels synthesis or playback.
  朗读与纠错 supports refresh, preview/stop and speed (0.5–3× in half steps).
  Preview uses the draft. Saving applies `SelectedTtsVoiceId` and `TtsSpeed`
  to all speech actions. Missing voices fall back to language matching. The
  worker releases COM objects before `RoUninitialize`.
  Run `cargo test -p easydict-windows installed_speech -- --ignored --nocapture`
  for muted playback. Set `EASYDICT_TEST_SAPI_ONLY=1` to exercise the fallback
  in this test. If the Cargo test path yields 0x800455A0 or 0x80070005, copy
  the same test executable to a short local path and run it directly with
  `installed_speech --ignored --nocapture`. Check the printed voice backend.
- `easydict-app`: native Rust UI bootstrapped with Slint (no Electron/WebView),
  with background translation and service selection across Youdao, Google Translate, Google Dict,
  DeepSeek, Groq, Zhipu, Kimi, OpenRouter, GitHub Models, DeepL, Gemini and
  Ollama, OrcaRouter, Custom OpenAI, official OpenAI, Doubao, Caiyun,
  NiuTrans, Volcano, Magpie, Claude Code, Codex CLI and GitHub Copilot.
  In 外观, adjust result text (85–140%) and phonetics (100–240% on top of
  the result scale). Compact mode hides the pin, source speech, screenshot
  and swap controls without changing their individual preferences. During
  screenshot recognition, cancellation stays accessible. The swap button
  selects the reverse of the current direction, switches to manual direction
  and resubmits nonempty input.
  New profiles use the Chinese/English pair with 自动双向 enabled. The
  app checks up to 2,048 UTF-8 bytes using WinUI's script thresholds.
  Ambiguous sentences use Windows Extended Linguistic Services locally.
  No extra network request is made. Short fragments and unavailable
  system detection fall back to the preferred script match. The UI
  shares one detection across result cards and keeps only a keyed
  fingerprint and language for the last query. Providers supporting
  source detection still receive the original text. Disable 自动双向 for a fixed
  source and target. RustAutoDirection takes precedence over WinUI's
  AutoSelectTargetLanguage. Older Rust pairs without either flag keep
  their fixed direction when distinct. Legacy TargetLanguage becomes the
  first preference, paired with English or Chinese. 朗读原文 uses local
  speech with the selected or inferred source language. Automatic mode
  prefers a provider's detection for the current text. Each answer uses
  its saved target language. Press the active speaker or play button again
  to stop manual or automatic playback. Editing the input cancels speech.
  For translations opened from an external window via hotkey, mouse
  selection or hover lookup, use 回填到来源窗口 beside Copy to return the
  selected answer (only corrected text in grammar mode). This leaves the
  answer on the clipboard. After activation, the app checks the original
  process, window, focused control and clipboard sequence before sending
  Ctrl+V. The check mark confirms dispatch, not acceptance by the editor.
  Saved history has no insertion target.
  Both menus follow WinUI's `SelectedLanguages` order by language family.
  Settings offers all 43 languages, with seven enabled by default and a
  minimum of two. Existing manual pairs remain visible, including same-language
  grammar checks. The source also
  supports automatic detection. Set FirstLanguage and SecondLanguage in
  可用语言. Manual selections and swaps use RustManualLanguages so the
  original pair survives. Choosing a fixed target from automatic mode
  keeps source detection. Pick 自动选择 to return to the preferred pair.
  Each provider rejects unsupported pairs with a message. Cache keys and provider requests use the
  legacy language codes. Engine selection is persisted in the Rust-only
  `RustSelectedService` compatibility key, leaving the legacy
  `MainWindowEnabledServices` list untouched; when absent or unknown it falls
  back to the first recognized legacy service. `AppTheme`
  maps System/Light/Dark to Slint's native ColorScheme and the UI cycles and
  persists it at runtime.
  Clipboard paste/copy uses the native Rust Win32 module.
  `AlwaysOnTop` maps to Slint's native window level with a runtime button that
  persists changes. Close requests honor `CloseToBackground` (hide window) or
  quit the Slint event loop.
  The native credential panel accepts a password-masked key for the selected
  API-key engine, encrypts and saves it with DPAPI, and updates the worker's
  in-memory key snapshot immediately. Clearing removes the saved value and
  falls back to an active environment override if present; environment keys
  remain higher priority than saved values on restart. Youdao and both Google services show
  the field disabled. The optional Youdao key pair is managed in settings. DeepL can still run keyless.
  Ollama reads `OllamaEndpoint`, `OllamaModel`, `OllamaPromptStyle` and
  `OllamaCustomPrompt`; legacy `OLLAMA_ENDPOINT`/`OLLAMA_BASE_URL`/
  `OLLAMA_HOST` and `OLLAMA_MODEL` environment overrides are honored.
  Custom OpenAI reads `CustomOpenAIEndpoint`/`CustomOpenAIModel` and the
  optional `CustomOpenAIApiKey`; `CUSTOM_OPENAI_ENDPOINT`,
  `CUSTOM_OPENAI_BASE_URL`, `CUSTOM_OPENAI_API_BASE` and
  `CUSTOM_OPENAI_MODEL` overrides are honored. The legacy
  OrcaRouter service accepts `OrcaRouterApiKey` or the higher-priority
  `ORCAROUTER_API_KEY` environment variable. In 翻译模型, 登录 OrcaRouter
  opens the original browser consent flow (including WinUI's referral code).
  Only a matching state on the temporary 127.0.0.1 callback is accepted.
  S256 PKCE login expires after five minutes. Cancel or close settings to
  discard the attempt. Success immediately replaces the default key using
  Windows DPAPI, sets `OrcaRouterSignedInViaSso`, updates the default
  profile if present and fetches model choices. Use 刷新模型 to reload the
  catalog later. Save to apply a model choice.
  Disconnect clears the local login. It does not revoke keys remotely or
  change named profiles or environment variables.
  Official OpenAI reads `OpenAIEndpoint`/`OpenAIModel` and
  `OpenAIApiKey`; `OPENAI_ENDPOINT`, `OPENAI_BASE_URL`, `OPENAI_MODEL` and
  `OPENAI_API_KEY` overrides are honored. `OpenAIApiFormatOverride` defaults
  to Auto (Responses for a /responses suffix, Chat Completions otherwise).
  Pin Responses or ChatCompletions for a gateway without changing its URL.
  The selection also applies to opt-in PDF layout analysis. Translation uses
  `OpenAITemperature` (0–2, default 0.3) or `OPENAI_TEMPERATURE` at runtime.
  Older GPT-5 reasoning models retain the compatible temperature of 1.0.
  Image recognition has independent settings.
  Under 翻译模型, edit the model for DeepSeek, Groq, Zhipu, Kimi,
  OpenRouter, GitHub Models, OrcaRouter and Doubao. The app also reads
  `DEEPSEEK_MODEL`, `GROQ_MODEL`, `ZHIPU_MODEL`, `KIMI_MODEL`, `OPENROUTER_MODEL`,
  `GITHUB_MODELS_MODEL` and `ORCAROUTER_MODEL`. Overrides take precedence at
  runtime without replacing the saved values. Changing the effective model or
  endpoint selects a separate translation cache.
  Settings, installed OCR languages and the document window load on first use.
  A second native Slint window ("设置") is reachable from the main toolbar and
  tray menu. It edits the Gemini model, Ollama endpoint/model/prompt style and
  custom prompt, OpenAI and Custom OpenAI endpoint/model, plus DeepL web-first
  and quality-optimized modes. Saving
  writes them atomically to `settings.json`, normalizes blank models/endpoints
  to defaults, disables web-first when quality mode is enabled, and swaps the
  in-memory config used by subsequent translations. Environment overrides
  remain higher priority at runtime.
  The main toolbar has a manual "朗读" action for the current result, and
  `AutoPlayTranslation` is editable in the settings window. Manual, cache-hit
  and fresh-translation paths send text to the speech worker with the target
  language's BCP-47 tag; the setting persists and updates runtime state
  immediately.
  The settings window edits shortcut sequences and enable flags for show,
  selection translation, screenshot translation, silent OCR, Mini and Fixed. Saving reloads all six
  immediately on the UI thread: existing registrations are released first,
  enabled slots are re-registered with IDs 1 through 6, and failures are reported
  in the settings status with a concrete parse or Windows error (the main
  status shows registered/failed slot labels). A configuration that already
  registered successfully is not churned on unrelated saves, while a previous
  failure is retried on every save. The 60 ms UI event timer now always runs so
  hotkeys, tray commands, and clipboard monitoring enabled at runtime are
  observed even when everything was disabled at startup.

## Measuring process startup on Windows

Build with `cargo build --release --locked -p easydict-app`, then run
`./scripts/Measure-Startup.ps1 -Executable ./target/release/easydict-rust.exe`
from the Rust workspace, adjusting the target directory if needed. One run
warms the file cache. The script times seven fresh processes using an isolated
profile, waiting for a visible, responding main window. It samples private
bytes, working set and threads one second later. This measures process launch
with a warm file cache and does not measure first paint or cold disk access.

## Migration phases

1. Done: bootstrap native workspace and settings compatibility.
2. In progress: port translation manager, HTTP providers, streaming and caches.
   Youdao, Bing Translate, Google Translate, Google Dict, DeepL, Gemini, Doubao, Caiyun, NiuTrans, Volcano and eleven OpenAI-compatible providers
   (including local Ollama, official OpenAI and custom endpoints) are
   connected, including Chat Completions/Responses SSE streaming; remaining
   provider families still need to be migrated. The WinUI long-document
   SQLite cache is supported as a read-only source.
3. Port storage/dictionary/glossary and long-document worker.
4. Port OCR, clipboard, selection, tray, hotkeys and window lifecycle.
5. Port Settings/Main UI and onboarding; parity/UIAutomation/performance gates.
6. Package signed MSIX/installer; retire .NET runtime from shipped build.

The phases above are the roadmap, not a claim of completed parity.

## Bob translation plugins

The Rust host recognizes WinUI `InstalledBobPlugins` entries in settings.json
and the corresponding `plugins/bob/<identifier>/<version>` directories.
Open 翻译服务 → 管理 Bob 插件 to import a local `.bobplugin`, update a
matching instance, edit text/menu options or remove it. Confirm the source
before saving. An update can access previously saved keys. Secure options
are protected with Windows DPAPI. New services are manual in the main
window and can be enabled in the Mini and fixed profiles. Extraction runs
off the UI thread with limits of 2,000 entries, 32 MiB per file and 64 MiB
total. The preview requires strict JSON and a UTF-8 main.js of at most
8 MiB. A fresh directory is activated only after settings are saved.
Removal clears service references and credentials. Original WinUI plugin
folders are retained.
The registry uses the full `bob:<identifier>:<instance>` ID. It reads ordinary
options and only that instance's protected `BobOption:` values. The original
Bob SDK prelude runs in Boa, inside a disposable worker with a 384 MiB process
limit and a 30-second deadline. It handles CommonJS modules, callbacks,
promises, timers, $data, read-only package files, partial results and dictionaries.
The $file API stores private files in plugins/bob/_sandbox/<identifier>/<instance>.
Relative reads prefer packaged files. Use $sandbox/ to read the private copy.
Writes, mkdir and delete target private storage only. Files persist across updates.
Removing a Rust-managed installation also removes its sandbox. Files are limited
to 8 MiB, with up to 64 MiB written per translation. Plugin files are ordinary
local data, so avoid plugins that store credentials there.
The host honors the instance's cache and retry flags. Completed document spans
are still stored for manual resume.

Network access starts off. Enabling Bob HTTPS under 翻译服务 allows **all**
installed plugins to send text and their own options to HTTPS endpoints they
choose, including private hosts. Only enable this for trusted installations.
GET and POST use the configured proxy and bypass rules, with no redirects
and up to 16 requests per translation. Buffered responses are capped at 4 MiB.
Streaming handlers receive raw bytes and incremental UTF-8 text up to 16 MiB,
with a metadata-only completion. Requests share a bounded queue, leaving the
script free to run timers and process concurrent replies while waiting for data.
The bundled CryptoJS shim supports MD5, SHA-1, SHA-256, SHA-512, their HMAC
variants and AES-CBC with PKCS7 padding and explicit keys and IVs. Passphrase
derivation is unsupported. Script globals reset between translations.
This preview uses the built-in engine and needs no Node or .NET runtime.

## Long-document command line

Run from the extracted portable directory. Piping the GUI executable to
`Out-Host` makes PowerShell wait for the command and display its progress.

```powershell
& .\easydict-rust.exe --translate-long-doc --help | Out-Host
& .\easydict-rust.exe --translate-long-doc --list-services | Out-Host
& .\easydict-rust.exe --translate-long-doc -i paper.pdf -t zh -s ollama --page-range 1-3,5 --output-mode Both --layout Heuristic | Out-Host
$LASTEXITCODE
```

The command runs independently of the desktop window. It accepts PDF, TXT,
Markdown and an optional output path (`-o`). The default adds `_translated`
to the input stem. Both mode also creates a `-bilingual` sibling. Choose a
fresh path for each run. Explicit primary output paths can replace existing
files. The input file is protected.

The desktop page field remembers the WinUI `LongDocPageRange` preference.
For PDF input the CLI checks `--page-range`, then `EASYDICT_LONGDOC_PAGE_RANGE`,
then the saved preference. Use `all` to override a saved selection. Ranges are
one-based, clipped to the file and deduplicated in document order. Invalid
entries are skipped in mixed lists. If a nonempty list selects no pages, the
import stops before translation. For a single document the range is applied
when opening the file. Changing it later does not change already imported text
or the range stored with its job. Batch mode applies it when translation starts.

Select a service explicitly with `-s` to control where document text goes.
Otherwise the first configured service by name is used. Configuration status
does not check network availability or whether a local model is running.
`-e file.env` loads selected provider and document variables for this process,
including `OLLAMA_ENDPOINT`, `OLLAMA_MODEL`, `EASYDICT_SERVICE_ID` and
`EASYDICT_LONGDOC_MAX_CONCURRENCY` (1–16). Settings overrides and the
document journal are session-only.

Auto layout uses installed local models or heuristics. Explicit OnnxLocal can
download missing layout assets. Sending PDF previews requires selecting
VisionLLM by flag or environment variable, even when saved in desktop settings.
With `--vision-endpoint`, supply a model and any required credentials for
that endpoint. Use HTTPS or loopback HTTP.

Exit codes are 0 for success, 1 for errors, 2 for partial translation and
130 for cancellation. Partial output retains failed passages in the original
language and reports their one-based chunk indexes in source order.

## Local toolchain used

The workspace is compiled using isolated rustup/cargo-xwin under
`../rust-tooling` (Windows SDK libraries are provided by cargo-xwin because
the host has no Visual Studio Build Tools). This tooling directory is not part
of the source deliverable.

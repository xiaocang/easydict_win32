# UI fixture regression

From the repository root, build the Unpackaged x64 app and run the Phase 2 CLI checks in a Windows desktop session:

```powershell
dotnet build dotnet/src/Easydict.WinUI/Easydict.WinUI.csproj -c Release -r win-x64 `
  -p:Platform=x64 -p:WindowsPackageType=None -p:PublishReadyToRun=false `
  -p:BuildWorkerOutputs=false -p:IncludeCopilotWorker=false
./scripts/Test-FixturePhase2.ps1 -EvidenceDirectory "$env:TEMP/easydict-fixture-evidence"
```

The script exports Light and Dark PNG and JSON pairs for `theme.brushes-gallery`. The hover and pressed columns force the control template states. The JSON records the resulting template states and brushes. These columns do not simulate physical mouse input.

The script then opens `config.legacy-copilot` with the bundled credential-free snapshot. It checks the rendered cards produced by `MainPage.InitializeServiceResults` and the unavailable-provider editor, renames and saves the enabled profile, and reopens without `--config` using the same `--instance-id`. Supplying `--config` again replaces the instance's saved configuration with a fresh copy of the snapshot.

The UI Automation workflow runs the same script and uploads the exported evidence as `ui-fixture-evidence`.

`card.word-click` also exposes three pointer-lifecycle actions for the states a test runner cannot
produce with real input, and `Test-FixturePhase2.ps1` asserts each one:

- `cancel-then-hover` presses a word, cancels that pointer without a release, then hovers a different
  word: the canceled press must have dropped its anchor so hover can still select.
- `other-cancel` presses with pointer A and cancels pointer B, then releases A: only the owning
  pointer may drop its pending click, so A must still select the word it pressed.
- `transfer-then-drag` presses a word, records a drag, runs the real capture-lost transition, then
  releases over a different word: the press and drag survive because a capture transfer is not a
  cancellation, and the release commits a non-empty selection with no candidate flyout, treating the
  gesture as a drag rather than a click.
- `captured-release` presses a word and releases while capture sits on the scroll viewer, so the
  text element never receives the release. The outer handlers must still finish the press and select
  the pressed word instead of leaving the anchor and pointer ID set.

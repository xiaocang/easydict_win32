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

`card.word-click` also exposes two pointer-lifecycle actions for the states a test runner cannot
produce with real input. `cancel-then-hover` presses a word, cancels the gesture without a release,
and then hovers a different word: the canceled press must have dropped its anchor so hover can still
select. `transfer-then-drag` presses a word, records a drag, and transfers pointer capture: the press
and drag must survive because a capture transfer is not a cancellation.

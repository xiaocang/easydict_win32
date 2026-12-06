---
name: msstore-upload-package
description: Upload a verified Windows app package to an existing Microsoft Store Partner Center draft. Use for MSIX, MSIXUPLOAD, or APPX package updates, human sign-in handoff, or troubleshooting uploads stuck at zero.
---

# Upload a Microsoft Store package

1. Confirm the app, draft and target version on the Packages page. If the same package is already validated, verify it after reopening the draft. If it is uploading or analyzing, monitor that attempt. Remove a failed row only within the user's authorized scope.
2. Use the verified package for the release. If it is missing, download the `easydict-store-upload` artifact from the matching CI run and extract the `.msixupload`. Verify the extracted file size and SHA-256 against trusted release or CI evidence.
3. From this skill's directory on Windows, run `npm ci` with Node.js 20 or later. The helper opens a visible Edge window in a dedicated local browser profile. Allow the account holder to sign in there. Inspect the existing package rows before confirming `UPLOAD` in the terminal.

```powershell
node .\scripts\select-package.cjs --profile <local-profile-outside-repository> --url <verified-packages-url> --title <exact-page-title> --file <package> --sha256 <trusted-hash> --bytes <trusted-size>
```

4. If transfer stalls, check browser request failures and reachability of the observed Blob hostname from the upload machine. Record only the host, method, status or error code. If evidence points to the proxy resetting the Blob connection, reconcile the status of the existing upload before retrying. The helper accepts `--proxy-server` with `--blob-direct <observed-host>` to route that one Blob hostname directly while retaining the proxy for Partner Center.
5. Leave the editing window open through analysis. Review any marked package removals before saving. Reopen the draft and verify that the intended package version is `Validated`. Report any pending stage or disabled Save. Get separate authorization for certification.

Keep browser profiles, cookies, signed upload URLs and local run data outside the repository.

---
name: msstore-update-changelog
description: Update and verify the localized What's new fields of a Microsoft Store Partner Center draft. Use for Store release notes, changelog translations, or checking which locale edits persisted.
---

# Update Microsoft Store changelogs

1. Confirm the app, draft, version and requested locales. Use the matching release or approved release notes. Check each translation against the source and the field limits shown in Partner Center.
2. Open the draft in the authorized Partner Center session. Let the account holder sign in if needed. Confirm the app and draft in the portal.
3. Discover locale editor links from Store listings on first use. Cache the product ID and verified `languageid` and `languagecode` pairs per app in a local file outside the repository. Reuse those pairs with the submission ID from the current draft. Refresh the cache from the portal if a link disagrees with Store listings. Verify the app and locale heading in each editor before filling it.
4. Edit only **What's new in this version**. Put each feature on its own line beginning with `- `. Skip locales whose saved text already matches. Prepare multiple tabs in parallel if useful. Save one locale at a time and wait for the save to finish before starting the next. After an interrupted save, reopen that locale to see what persisted before retrying.
5. Reopen each saved locale and compare the field value with the intended text, allowing equivalent line endings. Verify actual line breaks and `- ` prefixes. Read the textarea value when an accessibility snapshot flattens whitespace.
6. Report which locales are verified and which still need attention. Get separate authorization for certification.

A reusable browser profile can support a headless read-only preflight. Use an authenticated session with a visible browser if an editor needs human sign-in or if the automated save and read-back path has not been verified for that draft.

Use [the notes template](references/notes-template.md) for the offline copy.
The optional `scripts/msstore-notes.cjs` helper uses the sibling upload skill's pinned dependency. Run `npm ci --prefix ../msstore-upload-package` from this skill directory.

- Learn a confirmed listing link with `node scripts/msstore-notes.cjs --learn-url "<listing URL>"`. The helper stores only the locale mapping under `%LOCALAPPDATA%`.
- Open the verified locale tab in a dedicated human-authenticated Edge session with a loopback debugging port. Run `node scripts/msstore-notes.cjs --cdp <port> --url "<listing URL>" --lang <locale> --notes <file>` to compare the current field with the offline copy. To reuse a cached mapping, replace `--url` with `--app <product ID> --submission <current submission ID>`.
- Add `--write` to fill the field. Save manually in that tab, reopen the locale, and rerun without `--write` to check persistence.

# Release checklist

The list to walk before every public release, kept current as releases teach
us things. [`PRE-LAUNCH-CHECKLIST.md`](PRE-LAUNCH-CHECKLIST.md) was the one-time
list for going public; this one is for the weekly cadence after it.

How to use it: copy the checkbox sections into the release PR description (or
tick them in a scratch copy), walk them top to bottom, and add a row to the
[release log](#release-log) at the end. When a release finds something this
list would have caught earlier, change the list in the same PR. A step that
nobody can do in the time a weekly release allows gets automated or deleted,
not skipped silently (see `docs/dev/design/release-checks.md`).

Most of the manual pass can be handed to Claude Code: "go through
docs/dev/RELEASE-CHECKLIST.md for vX.Y.Z". Simple steps (test runs, the hygiene
sweep, release-note drafting) are fine for a Sonnet subagent; the click-through
needs a model that can drive the desktop.

---

## 1. Scope and version

- [ ] `git fetch --all --prune`, then `git log --oneline <last-tag>..origin/main`.
      Nothing half-merged: every PR in a GitHub stack is either all in or all out.
- [ ] Pick the version. A new user-visible feature is a minor bump, fixes only
      a patch bump. Nothing in the repo needs a hand edit: the tag drives
      `$VERSION` everywhere (`.github/actions/version/action.yml`).
- [ ] Write the release notes from the merged PRs in
      `.github/release-notes/vX.Y.Z.md` and merge them to `main` before the
      rehearsal: New / Improved / Fixed, written for users, ending with the
      `**Full changelog**` compare link (`v1.5.0.md` is the shape). Run them
      through the `humanizer` skill (no em or en dashes). Build and CI internals
      don't belong in them. The release is published with this file, and
      GitHub's mail to watchers is sent once, at that moment.

## 2. Automated gates

- [ ] `main` is green: CI does not run on a merge, so start it with
      `gh workflow run ci.yml --ref main`, then
      `gh run list --branch main --limit 10` (ci, docs).
- [ ] No open bug that is a crash, data loss, broken install or security issue:
      `gh issue list --state open`. Triage anything new since the last release.
- [ ] No open security alerts: Dependabot
      (`gh api repos/Shman4ik/pgNimbus/dependabot/alerts?state=open`) and secret
      scanning. No pending Dependabot PR marked as a security update.
- [ ] The full test suites pass **with a live server**, including the
      pg_stat_statements reads that CI's plain `postgres:17` skips:
      ```powershell
      wslc run -d --name pgn-release -e POSTGRES_PASSWORD=postgres -p 5441:5432 pgvector/pgvector:pg17 postgres -c shared_preload_libraries=pg_stat_statements
      wslc exec pgn-release psql -U postgres -c "CREATE DATABASE pgn_tests"
      $env:PGNIMBUS_TEST_CONN = "Host=127.0.0.1;Port=5441;Database=pgn_tests;Username=postgres;Password=postgres"
      dotnet test --project tests/PgNimbus.Core.Tests
      dotnet test --project tests/PgNimbus.App.Tests
      ```
      Port 55432 falls in a Windows excluded TCP range on the dev machine; use
      544x. Expected skips: the two native credential-store tests and the two
      "pg_stat_statements not installed/loaded" tests (this server has it).
- [ ] `dotnet build` shows zero warnings, zero IL2026/IL3050.
- [ ] The screenshot harness renders every scenario:
      `dotnet run --project tools/Screenshot -- <scratch>`. CI already compares
      against the Linux baselines; locally this is a smoke run.
- [ ] Docs build: `mkdocs build --strict` (after `pip install -r docs/requirements.txt`).
- [ ] The privacy claim still holds: `grep -rn "HttpClient\|WebRequest" --include=*.cs src`
      finds nothing. (The build itself sends Avalonia's build-time telemetry, see
      [known caveats](#known-caveats); that is not the app.)

## 3. Manual pass on the shipping build

Test the NativeAOT publish, not a Debug build: trimming and AOT fail in ways
JIT never shows (reflection JSON, bindings).

- [ ] **No Visual Studio on the machine (the QA VM)? Take the CI build instead.**
      `gh workflow run release.yml --ref main -f version=X.Y.Z` builds and smoke-tests every
      package without publishing (it needs a commit already on `main`); then
      `gh run download <run-id> -n windows-zip-win-x64` (or `-n windows-zip-win-arm64` on
      Windows on Arm) and unpack it. It is the very NativeAOT exe
      the tag would ship, and the connection dialog shows the stamped version. 1.2.1 was
      tested this way.
- [ ] Publish it, stamped with the version so the UI shows the right number:
      ```powershell
      $env:PATH = "C:\Program Files (x86)\Microsoft Visual Studio\Installer;" + $env:PATH
      dotnet publish src/PgNimbus.App -c Release -r win-x64 -p:PublishAot=true -p:Version=X.Y.Z -o artifacts\aot
      ```
      (from PowerShell: Git Bash fails at link on `vswhere.exe`). The arm64 build
      (`-r win-arm64`) needs the "MSVC ARM64 build tools" Visual Studio component; on
      an x64 machine it cannot be launched, so test it from the CI zip on an Arm device.
- [ ] **Keep the pass out of your real app data.** Launch the build with
      `PGNIMBUS_DATA_DIR` set to an empty scratch folder (`$env:PGNIMBUS_DATA_DIR = "<scratch>"`
      before `Start-Process`); every store, the credential files and the crash
      log follow it, and you delete the folder afterwards. With the real folder,
      row 2's "press Enter" reconnects to whichever database you used last, which
      on the 1.0.0 pass was a remote one. Back up `%APPDATA%\pgNimbus` anyway
      and compare it afterwards; a launch alone must leave it byte-identical.
- [ ] Seed the stand: `scripts/demo/seed.ps1` (or pipe the six files through
      `wslc exec -i pgn-release psql -U postgres -d demo`), then
      `CREATE EXTENSION pg_stat_statements` in `demo`, run a few queries, and
      create two roles for the permissions check:
      ```sql
      CREATE ROLE app_reader NOLOGIN;
      CREATE ROLE analyst LOGIN PASSWORD 'analyst' IN ROLE app_reader;
      CREATE ROLE intern LOGIN PASSWORD 'intern';
      GRANT USAGE ON SCHEMA commerce TO app_reader;
      GRANT SELECT ON commerce.orders, commerce.customers TO app_reader;
      GRANT SELECT ON commerce.products TO intern;  -- no USAGE on commerce
      ```

Walk each flow; the expected result is what "pass" means.

| # | Flow | Pass when |
|---|------|-----------|
| 1 | Connection dialog: New, paste `psql -h 127.0.0.1 -p 5441 -U postgres -d demo`, type the password, Test, Connect | Fields fill from the string, the profile appears in the list without a Save button, Test reports the server version, Connect opens the main window |
| 2 | Relaunch, press Enter | The last profile is preselected and Enter reconnects |
| 3 | Schema tree: expand `commerce`, double-click a table | Browse opens in a new tab with `LIMIT 100`, timing in the status bar, the node does not stay expanded (relation sizes only with "Show relation sizes" on; it is off by default) |
| 4 | Completion: `SELECT * FROM or` Enter, ` JOIN `, pick the FK row | `orders o JOIN customers c ON c.id = o.customer_id` as one accept |
| 5 | Run (Ctrl+Enter) a join | Rows stream, status shows rows / ms / first byte |
| 6 | Explain and Explain Analyze (Ctrl+E / Ctrl+Shift+E), Text and Tree, Color metrics | Plan renders with buffers, the tree opens expanded, heat bars, bottleneck in red, the Color chips rescale it. A healthy plan has no warnings strip; row 7 shows it |
| 7 | Import query plan (palette), paste a text plan | New tab, warnings for bad estimates |
| 8 | Safe mode: edit a cell, change the same row from psql, Review, Commit | Conflict dialog with before / now / yours; Reload and restage, then Commit succeeds |
| 9 | Browse filters: Ctrl+F in the grid, add a condition; Ctrl+I | A chip, the WHERE in the editor, row details card |
| 10 | `telemetry.api_events`: scroll down and right, Space on a jsonb cell, Tree, right-click a value | Scrolls without stalls; inspector colours keys apart from values, folds, shows no blue link text; the tree opens expanded and Copy SQL Path gives a `->>` expression |
| 11 | Server activity (palette): hold a row lock in psql, block a second session | Blocking tab shows holder over waiter; Terminate on the holder clears it |
| 12 | Database overview, Slow queries (palette) | Sizes and cache hit; statements ranked, interval restarts |
| 13 | Notify monitor: add a channel, Start listening, send a JSON payload | It arrives and the payload pane pretty-prints it |
| 14 | Roles and permissions: Permissions tab, `commerce.products`, `intern` | The explanation names the missing USAGE on the schema |
| 15 | Preferences, theme toggle, F1, About | Both themes readable, overlays close |
| 16 | Tabs: right-click Rename, Ctrl+S | Rename in place; Ctrl+S saves to Saved Queries without a file picker |
| 17 | Export a browsed table to CSV | The file holds every row, not the 100 on screen |
| 18 | Read-only profile: toggle it, reconnect, try an UPDATE | The server refuses it (25006) and the grid is read-only |
| 19 | Every documented chord in F1 | Each one does what the sheet says, including the punctuation ones (Ctrl+, Ctrl+/ Ctrl+= Ctrl+-) |
| 20 | SSH tunnel to the sshd container (Password auth, `Host=127.0.0.1;Port=2299`, target the Postgres container's bridge IP): Test | First connect shows the unknown-host dialog with the key type and a `SHA256:` fingerprint equal to `ssh-keygen -l` on the server; Enter does not accept; Accept connects; a second Test asks nothing. Replace the stored key in `<appdata>/known_hosts` and Test again: it stops and names the host, the file and line, both fingerprints |
| 21 | TLS defaults: new profile on `127.0.0.1`, then on a network host, then Verify CA | Local starts at Prefer, a network host at Require, Verify CA shows a Root Certificate field with Browse; Require against a server without TLS says so and names Prefer/Disable |
| 22 | Close a tab holding unsaved SQL (Ctrl+W), then Ctrl+Shift+T | The status line says how to get it back; the text comes back |
| 23 | Settings, Completion: keyword case, always write the table's schema, Enter accepts | `SEL` + Tab writes `select` on "lower"; a table accepts as `public.customers` with the schema switch on; with Enter off, Enter after `cus` only ends the line |
| 24 | `CREATE ROLE tmp_x LOGIN PASSWORD 'secret123'`, run it, close the app, look at the data folder, relaunch | The history row and the workspace hold `'<redacted>'`, no file contains `secret123`, the tab reopens with the marker. `DROP ROLE tmp_x` afterwards |
| 25 | Alter Table: Drop selected column; right-click an available extension: Install; stage a multi-row delete where a trigger refuses one row, Commit | Drop and Install ask first; the failed batch deletes nothing (count unchanged) |
| 26 | Slow queries after restarting the interval and running one heavy query from psql | Only that query (and the pool's `DISCARD ALL`) is listed; the footer counts pgNimbus's own reads as left out |
| 27 | Rows 6, 9, 10, 15, 20 once more in the other theme | Active chips (Color, Text/Tree, Wrap, View), the host-key dialog and every overlay stay readable |
| 28 | Settings, Appearance: Interface font System and Inter, Code font (pick an installed one, then back), Editor font size 18, zoom with Ctrl+wheel, Ctrl+0 | Every open window changes at once. **On a Mac**, System is San Francisco (a Finder window beside it has the same letters) and its spacing at 13px is neither cramped nor loose (`NimbusFonts.MacSystemLetterSpacing`); the grid's digits stay one per column. Code text is JetBrains Mono, `->>` stays three characters, Ctrl+0 returns to 18 |
| 29 | Ctrl+T, then type `SELECT * FROM or` straight away and Enter | The typing replaces the new tab's `SELECT 1;` (it lands in the editor without a click), and the completion writes `orders` |
| 30 | Back Up Database (palette); also right-click a schema and a table | The window names the `pg_dump` it found (or shows the install steps for the platform), the Command preview holds no password, the file appears only when the run is done (no `.partial` beside it), and `pg_restore --list` reads it |
| 31 | Restore Backup (palette), pick that file, restore into a new database, Open in New Window; then restore into the current database | The archive's contents show before anything runs, the new database's row counts equal the source's (compare per table), the new window is connected to it, and restoring into the current database asks first, naming the database and the server |
| 32 | Explain Analyze a query that seq-scans; Compare ▾ → Save to Query Lab; `CREATE INDEX` on its filter column; Explain Analyze again; Compare ▾ → Compare With → the saved plan. Then Import Plan… twice in the lab (two pasted plans) and compare them; right-click a saved plan → Delete… | The lab opens with the saved plan as Before and the tab's plan as After; Plan changes shows the scan as Changed (was Seq Scan) and any Gather as Removed; Summary's notes include "One run each"; two imports compare with no connection; Delete asks first |
| 33 | On a PostgreSQL 19 server: Explain Analyze a scan of a table evicted from shared buffers (restart the container, or a table larger than `shared_buffers`), then once more warm; in psql `PREPARE p(int) AS SELECT * FROM commerce.orders WHERE id = $1` and `EXECUTE p(1)` eight times, then Slow Queries | The cold plan shows `Prefetch:` and `I/O:` lines under the scan, the warm one leaves them out (they would read `avg=1.00 max=1` on every scan); the statement's Calls cell has a tooltip splitting the calls into generic and custom plans, and its tab comment says the same |

Driving it with Claude Code's computer-use: grant the exe by its **full path**,
type in chunks of 15 characters or fewer (longer strings go through the
clipboard and skip completion triggers), and read small UI by capturing the
window region with ffmpeg rather than the downscaled screenshot. Escape sent by
computer-use does not reach the app; check Escape in headless tests instead.
**Don't report a chord as broken on the strength of one input tool.** On
2026-09-28 Ctrl+, "did nothing" through computer-use (which can't send it) and
through `SendKeys` (whose Ctrl never reaches Avalonia), yet opened Preferences
at once when sent as real `keybd_event` key presses. Check a failing chord that
way, or by hand, before it goes in the log. On 2026-09-29 the same script
(`VK` + `MapVirtualKey` scan code, key-down in order, key-up reversed) drove
Ctrl+/, Ctrl+=, Ctrl+- and Ctrl+, correctly. Two more tool artifacts: a click on
a flyout's Apply straight after `type` can land before the field commits (wait a
second); and parking the pointer on a window's maximize button opens Windows'
Snap Layouts over the app, so move the pointer away before reading the screen.
On 2026-10-04 computer-use also could not zoom with Ctrl+wheel (its scroll
does not hold the modifier) or name the `=` key at all; the `keybd_event`
script sent Ctrl+= and Ctrl+0 fine. On an ultra-wide screen the downscaled
screenshot cannot read the status bar; an ffmpeg `gdigrab` of the region (screen
pixels = screenshot coordinates × the screen width / the screenshot width) can.

### macOS pass (Apple Silicon Mac)

The section above is Windows. The macOS build is a different artifact with its own
failure modes (bundle layout, signature, Keychain, AppKit menus), so it gets its own
pass. 1.0.0 found five defects here that no Windows step could have.

- [ ] Live server: Docker Desktop, then
      `docker run -d --name pgn-release -e POSTGRES_PASSWORD=postgres -p 5441:5432 pgvector/pgvector:pg17 postgres -c shared_preload_libraries=pg_stat_statements`,
      create `pgn_tests` and `demo`, pipe `scripts/demo/0*.sql` into `demo`. Run both
      test projects with `PGNIMBUS_TEST_CONN` set as in section 2.
- [ ] Build what ships: `dotnet publish src/PgNimbus.App -c Release -r osx-arm64 -p:PublishAot=true -p:Version=X.Y.Z -o <dir>`,
      then `scripts/macos/build-app-bundle.sh <dir> X.Y.Z osx-arm64 <out>`. Mount the
      `.dmg` and check: no `*.dSYM` or `*.pdb` in the `.app` (~60 MB installed, not
      190), `LSMinimumSystemVersion` is not below `vtool -show-build` `minos` of the
      binary, `codesign --verify --deep --strict`, and
      `scripts/release/smoke-launch.sh` on the binary inside the image. The first
      launch of a freshly mounted image takes about 2 s (signature check); a second
      launch is about 0.2 s.
- [ ] Never test with your own data: `PGNIMBUS_DATA_DIR=<scratch>` and
      `open -n --env PGNIMBUS_DATA_DIR=<scratch> pgNimbus.app`. Quit with
      `osascript -e 'tell application id "com.pgnimbus.app" to quit'`.
- [ ] Flows 1 to 6, 15, 16 and 19 from the table above, driven with real events
      (`CGEvent`; AppleScript `keystroke` does not reach Avalonia, menu clicks
      through System Events do).
- [ ] Mac only, in this order: the menu bar matches `BuildMacNativeMenu`; ⌘, opens
      Settings **while the SQL editor has focus** and Escape closes it; View,
      Appearance in Light and Dark; Enter Full Screen from a connect form carries
      over to the window it opens; close the last window, then click the Dock icon
      (a connect form comes back); ⌘Q and a Dock "Quit" both end the process at once
      and leave no `pgNimbus` report in `~/Library/Logs/DiagnosticReports`.
- [ ] Keychain: on a **new** data directory the first saved password shows no
      storage warning, and after a relaunch Enter reconnects without retyping it.
- [ ] Not covered until notarization: the real Gatekeeper dialog, and an update from
      the previous release's bundle. See "Known caveats".

## 4. Published media

- [ ] Screenshots: `scripts/screenshots/update-published.sh` on Windows if any
      surface they show changed (UI design rule 9).
- [ ] GIFs: re-record the ones whose screens changed. The README GIFs are not
      covered by the screenshot harness. Scripted recording lives in
      `scripts/demo/record/` (one scene per GIF, see its README). Publish the
      new files to the site with `scripts/website/publish-site.sh` after the PR
      merges.

## 5. Ship

- [ ] Rehearse the pipeline on `main` first: `gh workflow run release.yml --ref main -f version=X.Y.Z`,
      and tag only once every build job is green. GitHub retires runner images
      on its own schedule, and a job that cannot start blocks `release`: on
      2026-11-02 `macos-14` stopped starting, which a 1.3.0 tag would have met
      with nothing published.
- [ ] Tag `vX.Y.Z` on `main` and push it. The pipeline refuses a tag on any
      commit that is not on `main`. Watch `release.yml`: every package is
      launched before it ships, so a red smoke step is a real failure.
- [ ] Read the published release page. Editing it fixes the page, not the mail
      already sent; fold any correction back into the notes file.
- [ ] Microsoft Store: download the `windows-msix` artifact (kept 7 days) and
      upload the `.msixbundle` in it on Partner Center's Packages page. The package
      table must list an x64 and an arm64 package. The first bundle submission must also remove
      the previous release's single neutral package (1.2.1 or later, the last one built
      before the bundle), or 32-bit x86 Windows may keep being offered it. Then submit for certification.
      Once the update is installed from the Store, the ☰ menu's last item, Rate pgNimbus
      in the Microsoft Store, opens the Store's review dialog. Only a packaged build shows
      it, so no other check can see it.
- [ ] Read the benchmark job's summary: the table compares this release with the
      previous one on the same runner, and a regression it trusts is also a warning
      on the run. The absolute chart moves with the runner a release got, but the
      public copy says "0.2 s on Linux" for startup, so that has to stay true.
- [ ] Landing page and docs, if an install channel or a headline feature changed.

## 6. After

- [ ] Clean up merged branches and worktrees (global CLAUDE.md "Git housekeeping").
- [ ] "What's new" post if the release has a visible feature (`docs/marketing/plan.md`).
- [ ] Add the release to the log below with anything the pass found.

---

## Known caveats

Things that are true, known, and not release blockers. Keep them honest; they
are what gets asked in a launch thread.

- **Build-time telemetry.** Building from source pulls in
  `Avalonia.BuildServices`, which reports anonymous build statistics to Avalonia
  at compile time ("Avalonia Accelerate Community requires telemetry" in the
  publish log). It does not run in the shipped app, which still makes no network
  connection except to your databases and SSH hosts. The CI workflows set
  `AVALONIA_TELEMETRY_OPTOUT=1`, which a runner (no Avalonia licence) honours; on a
  machine signed in to Avalonia Accelerate Community the task ignores it and the
  log says an opt-out needs a paid tier (CONTRIBUTING.md).
- **macOS updates lose saved passwords (until notarized builds).** A Keychain item
  belongs to the code signature that created it, and an ad-hoc signature is a hash
  of the binary, so every release is a different app to the Keychain. The app asks
  for Keychain access without a prompt (deliberately, see CLAUDE.md hard rule 4), so
  the older item simply refuses to load, and writing it again does not help. Measured
  on 2026-09-29 with two differently signed binaries: create by A, load by B fails,
  update by B "succeeds", after which neither can read it. The user-side fix is in
  `docs/getting-started/installation.md` (delete the `pgNimbus` items in Keychain
  Access). The first Developer ID build is a new identity again, so it needs the
  same one-time reset; say so in its release notes.
- **Unsigned direct downloads.** The Windows zip and Linux packages are unsigned, the dmg is
  ad-hoc signed. The Store package is signed by Microsoft.

## Release log

| Version | Date | Pass by | What the pass found |
|---------|------|---------|---------------------|
| 0.14.0 | 2026-09-28 | Claude Code (AOT build, Windows 11) | No blockers. Fixed in the checklist's own PR: plan tree opened collapsed and every plan opened as text; checked `ToggleButton.chip` (Wrap, filter pin, history scope) drew white text on the light wash (since at least 0.13); the permissions strip said "can SELECT" for a role blocked by missing schema USAGE; Slow queries listed pgNimbus's own catalog reads first; an imported plan's tab carried `SELECT 1;`; double-clicking a table also expanded its node; the F1 row for Ctrl+1…9 was grey text. Documented: Avalonia's build-time telemetry. A reported "Ctrl+, does nothing" was an input-tool artifact, not a bug. |
| 1.0.0 | 2026-09-29 | Claude (Sonnet 5.5; AOT build stamped 1.0.0, Windows 11, PostgreSQL 17.11) | No blockers, no code changes. Rows 1 to 18 and 20 to 26 passed. The first launch showed the real profile list with a remote database preselected, so the pass moved to `PGNIMBUS_DATA_DIR` (now in the checklist); the real app data was byte-identical to its backup afterwards. Checklist wording fixed: relation sizes are off by default, and a healthy plan has no warnings strip. Observations, not failures: after Ctrl+S a renamed tab takes the saved query's name again; a failed staged commit's red status is cut to "Commit…" in a narrow window; the AOT publish prints IL2104/IL3053 for `Avalonia.Controls.DataGrid` (the package, not our code; zero IL2026/IL3050). Not fully exercised: row 19 covered about 20 chords (the punctuation four included; the rest are pinned by the catalog and binding tests), row 18 did not click into the read-only grid, and row 27 saw the host-key dialog only in the light theme. |
| 1.0.0 (macOS) | 2026-09-29 | Claude Code (AOT bundle, macOS 27, arm64) | Core 1914 of 1926 pass (12 skips: SSH, no server), App tests 698 of 700 (two number-separator failures from the Mac's region only). No crash on ⌘Q, Dock reopen, full screen, menu bar as designed. Found and fixed in one PR: a fresh install's first saved password showed "Password storage is unavailable" because `File.Delete` on a missing `credentials` directory read as a store failure; Settings opened by ⌘, could not be closed with Escape and swallowed typing while the SQL editor held focus; 130 MB of `.dSYM` shipped in the `.app` (case-sensitive glob); Info.plist said macOS 11 for a macOS 12 binary. Documented, not fixed: saved passwords do not survive an update while builds are ad-hoc signed (Known caveats). Not done: TLS against a real server, SSH, Gatekeeper dialog, upgrade in place. |
| 1.1.0 | 2026-10-04 | Claude Code (Opus 5.5; AOT build stamped 1.1.0, Windows 11, PostgreSQL 17.11) | Core 2077 of 2094 pass (17 skips: credential store, unix-only, pg_stat_statements negatives, and the 8 SSH tests, which then passed against the sshd container with `PGNIMBUS_TEST_SSH`); App 792 of 792. Zero build warnings; the AOT publish prints only the known IL2104/IL3053 for `Avalonia.Controls.DataGrid`. Rows 1 to 18, 22, 24, 26 and 28 passed, and 15 in both themes; the real app data was byte-identical afterwards. Found and fixed in the release PR: Ctrl+T now focuses the editor (#340), but with the caret in front of the `SELECT 1;` placeholder, so typed text was glued to it and a completion then swallowed the rest of the word (the placeholder is selected now; new row 29); the Notify monitor's empty-state hint was cut at the pane's edge instead of wrapping. Observations, not failures: a tab saved to Saved Queries keeps its dot (the dot means "edited since the last run" on a non-file tab); an unnamed profile's derived name comes back as real text in the Name field, so typing appends to it; row details offers an editable field for a `GENERATED ALWAYS` identity column. Confirmed live: export writes ranges as ISO literals (#330), an imported plan tab survives a restart (#331), the JSON inspector's colours, folding, tree and Copy SQL Path (#326), fonts and Settings tabs (#346, #347). Not exercised by hand: rows 19 to 21, 23, 25 and 27 beyond 15 (their logic is pinned by `CommandCatalogTests`, `HostKeyDialogTests` and the live SSH tests, `TlsSettingsTests`, the completion suites, `AlterTableConfirmTests`, `ExtensionInstallConfirmTests` and the gated `QueryViewModelDeleteRowsTests`), and the macOS pass. |
| 1.2.0 | 2026-10-11 | Claude Code (Sonnet 5.5; AOT build stamped 1.2.0, Windows 11, PostgreSQL 17.11, pg_dump 18.6 from pgAdmin 4) | Core 2214 of 2231 pass (17 skips: no `PGNIMBUS_TEST_SSH`, the two pg_stat_statements negatives, native credential stores); the SSH tests then ran against the sshd container: 41 of 41. App 846 of 846. Zero build warnings; the AOT publish prints only the known IL2104/IL3053 for `Avalonia.Controls.DataGrid`; the privacy grep is empty; `mkdocs build --strict` is clean; the harness rendered 128 images. The shipping exe printed `window_ms=746` on the smoke launch (this machine; the public "about 0.2 s" is the CI figure, so read the benchmark chart after the tag). Rows 1 to 18, 20 to 24, 26 and 29 to 31 passed by hand (row 31 into a new database only; row 15 without the About box), row 28 for the interface font and the editor size only (not the code font swap or the zoom), 27 only in part (rows 6, 9, 10 in dark, 15 in both); the real app data was byte-identical afterwards. Row 20 compared the dialog's `SHA256:` fingerprint with `ssh-keygen -l` on the server (equal), Enter did not accept, and a second Test asked nothing. Row 21 showed Require for a network host and the "server does not accept TLS" hint naming Prefer/Disable. New rows 30 and 31 cover backup and restore, which the checklist did not know. Observations, not failures: the Back Up window's "Save to" box looks editable but ignores typing (only Change... sets it); the Restore window stays open behind the window that Open in New Window opens; the palette finds "Open connection in new window..." but not "new connection"; one first `dotnet test` of the App suite failed to build with a corrupt reference assembly in `tools/Screenshot/obj` (deleting that `obj` fixed it, not reproduced). Not exercised by hand: rows 19 beyond about a dozen chords, 25, the changed-host-key case of row 20 (pinned by the live SSH tests), the light theme for rows 6, 9, 10 and 20, "Enter accepts" off in row 23, backup of a schema or a table and restore into the current database (pinned by `BackupServiceLiveTests` and `RestoreServiceLiveTests`, which passed), Stop during a backup, and the macOS pass. |
| 1.2.1 | 2026-10-19 | Claude Code (Sonnet 5.5; the CI-built NativeAOT zip stamped 1.2.1 from a `workflow_dispatch` rehearsal of `60f5c2a`, Windows 11 VM, PostgreSQL 17.11) | Core 2208 of 2238 pass with 29 skips (no `pg_dump` on this VM, so the backup and restore live tests skipped; the SSH ones ran separately, below) and one failure, `A_long_document_is_not_lexed_again_for_a_caret_in_its_last_statement` (1514 ms against a 1000 ms limit), which passed alone in 3 s: a timing test that loses to a busy machine. App 862 of 862. The SSH host-key and tunnel tests, 41 of 41, ran against a `linuxserver/openssh-server` container. The rehearsal was green on all five jobs and every package smoke-launched; the Windows zip's exe printed `window_ms=358` in CI and 769 on this VM. Rows 1 to 17, 22, 24, 26 and 29 passed by hand in the AOT exe, and 13 and 14 too; 15 in both themes; 16 (rename in place, and Ctrl+S opens the first-save dialog); 19 for Ctrl+, Ctrl+/ Ctrl+= and Ctrl+0; 27 in part (the plan chips, the F1 sheet and Settings in dark). Row 17 exported 3,000 of 3,000 rows. Row 24 left `'<redacted>'::redacted` in `history.json` and `workspace.json` and `secret123` nowhere. Row 21 was seen only as far as the loopback default of Prefer. New since 1.2.0 and exercised: the **Environment** on a profile. A Production profile opened with a red `production` label, the server refused an `UPDATE` (25006), *Allow writes in this window* asked first, the label became `production · writes on` and the same `UPDATE` ran. Observations, not failures: `scripts/demo/02_commerce.sql` failed once with `invalid input syntax for type interval: "8.86e-05 days"` (a tiny `random()` cast to text gets an exponent; a rerun passes); the Slow Queries window sat under Windows' Snap Layouts popup when the pointer was left on its maximize button, as the notes above warn. Not run: row 18 (the Production lock uses the same startup option), 20 by hand, 23, 25, 28, 30 and 31 (rows 30 and 31 need a `pg_dump`, which this VM lacks and the owner chose not to install), and the macOS pass. |
| 1.3.0 | 2026-11-08 | Claude Code (Opus 5.5; the CI-built NativeAOT zip stamped 1.3.0 from a `workflow_dispatch` rehearsal of `4502c14`, run 42483218045, x64, Windows 11 VM, PostgreSQL 17.11; the fix rechecked on rehearsal run 42514542956 of `b8437e4`, the tagged commit) | **One bug in the new feature, found here and fixed before the tag by #424 (`b8437e4`)**: Compare ▾ on the plan header opened an empty 2x32 px popup, by mouse (SendInput and mouse_event) and by keyboard (Tab, then Enter or Space), while Export ▾ beside it opened normally, and the empty popup swallowed the next click. Its items were added in `MenuFlyout.Opening`, after the flyout had built its presenter; `QueryLabTests` read `flyout.Items` rather than what the popup draws, and so did #423's new click test, so both passed on the broken build. `QueryLabTests` now checks that every item is drawn. In the AOT zip of `b8437e4` the menu opens at 188x94 with its three items, Compare With lists the saved plans and opens the comparison, and Tab + Enter opens it too. Row 32 otherwise passed through the palette (Save plan to Query Lab…, Compare plan in Query Lab…): Changed "was Parallel Seq Scan", Gather Removed, "One run each"; two imported plans compared with the database stopped; Delete… asks first; saved plans survived a restart; a saved plan opens in a tab named after it. Both rehearsals were green on every job (win-x64 window_ms=500, win-arm64 460). Core 2287 of 2316 pass with 29 skips (credential store, unix-only, no pg_dump, no SSH, pg_stat_statements negatives) and no failures; App 876 of 876. Rows 1 to 17, 22, 24, 26 and 29 passed by hand, and 15 in both themes; 27 for rows 6, 9, 10 and 15 in dark. No "Rate pgNimbus" entry in the zip build (menu, palette, About). The MSIX was not installed: its self-signed root is untrusted (0x800B0109), the session is not an administrator, and trusting it is a security-setting change. Settings' font size spin buttons work. Staging a change still makes the status bar 4 px taller (Discard is 23 px), the same as in 1.2.1. Observations: row details offers the generated `full_name` as editable; restored browse tabs show the unsaved dot; several list rows expose record or type names to UI Automation. `%APPDATA%\pgNimbus` did not exist before and does not exist after. Not run: rows 18 to 21, 23, 25, 28, 30 and 31 (no pg_dump), the arm64 zip, and the macOS pass. |
| 1.4.0 | 2026-11-19 | Claude Code (Opus 5.5 with Sonnet and Haiku subagents; AOT build of `02f6a6d` stamped 1.4.0, Windows 11, PostgreSQL 17 with pg_stat_statements) | Localization release (ru, zh-Hans, de, fr, es). Core 2383 of 2412 pass (29 skips: no `PGNIMBUS_TEST_SSH`, credential stores, unix-only), App 954 of 954, both against a live server on the release branch (SSH.NET 2026.0.1, TUnit 1.87.0). One earlier App run crashed the test host with `Could not create glyphTypeface. Font family: JetBrains Mono NL` from a layout pass after 799 tests and then hung; two reruns passed, so it reads as a font-loading flake on this machine, not a regression, but a hung run needs `-- --timeout 20m` to end. The build's one warning (TUnitAssertions0015, from #431) is fixed; the AOT publish prints only the known IL2104/IL3053 for `Avalonia.Controls.DataGrid`. The privacy grep is empty, `mkdocs build --strict` is clean, the harness rendered 138 images. The owner clicked through the AOT build by hand. ru and zh-Hans were walked in an AOT build on 2026-11-18 (#442); de, fr and es were reviewed only from the PR screenshots. The Store draft got a Chinese (Simplified) listing; its screenshots are the Store set rendered in zh-Hans (`design/store/screenshots/zh-Hans/`), which needed `--publish` to accept `--language`, and two harness status lines that were English literals. Not run: the numbered manual rows by Claude, the release.yml rehearsal (it needs the commit on `main`), the macOS pass. |
| 1.4.1 | 2026-11-20 | Claude Code (Opus 5.5 with Sonnet subagents; CI rehearsal 44775828275 and tag run 44777448307 of `9e10ddf`) | A Store-driven patch. Partner Center's 1.4.0 draft listed English as the only language supported in packages: the MSIX manifest declared `en-us` alone beside five translations (#447, with `MsixManifestTests` keeping the two in step). The 1.4.0 release rehearsal had also failed on macOS: .NET 11's binaries need macOS 14 and the plist said 12 (#446, before the 1.4.0 tag). The translation review's 25 "overflows" on #445 were false: `TranslationFitTests` measured on Avalonia's headless drawing stub, which gives every character one em, and listed 412 English blocks as cut too (#448 moved it to Skia with real fonts; it found three real cases, fixed there, and 0 after on the GitHub runner). Verified by hand on a real render of the Russian Roles window. The 1.4.0 bundle in the draft was replaced by 1.4.1 (six languages, x64 and arm64) and the Chinese (Simplified) listing got its eight screenshots before the submission. Not run: a manual pass (the code change is the fit test, three labels and the manifest), the macOS pass. |
| 1.5.0 | 2026-12-10 | Claude Code (Opus 5.5 with Sonnet subagents; the CI-built NativeAOT zip stamped 1.5.0+519019b from `workflow_dispatch` rehearsal 48536462367, x64, Windows 11, PostgreSQL 19.0 and 17 from `pgvector/pgvector:pg19`/`pg17` with pg_stat_statements) | PostgreSQL 19 release (#458) with Npgsql 11, Avalonia 12.2.1 and TUnit 1.91 (#457). Core 2428 of 2457 pass with 29 skips on both 17 and 19 (no `PGNIMBUS_TEST_SSH`, no local pg_dump, unix-only), App 957 of 957 on both; CI ran the backup round trips with PGDG's client 19. Zero build warnings, the harness rendered 138 images, `mkdocs build --strict` clean, the privacy grep empty, no Dependabot or secret-scanning alerts. The rehearsal was green on every job (window_ms: win-x64 407, win-arm64 372, linux-x64 111; macOS 1933 from the freshly mounted dmg, the known first-launch signature check). Rows 1 to 17, 22, 24, 26, 29 and 32 passed by hand on 19, Explain Analyze also on 17; 15 in both themes; 19 for about 17 chords sent as `keybd_event` (computer-use's `key` failed with "user interrupt" every time). The new 19 checks passed: Explain Analyze sends `IO` on 19 only, Slow Queries' Calls tooltip read "0 with a generic plan, 8 with a custom plan" and left out 30 of the app's own reads, REPACK completes, Format keeps `DO UPDATE` on one line, the Settings tabs in Russian cut nothing. A "missing" Prefetch/I/O line on a warm scan was the formatter's deliberate rule (it shows them only for a node that issued I/O; `Pg19PlanTests` pins the cold case), so the checklist gains row 33 to look at a cold scan. Observations: after `WAIT FOR ` the LSN keyword appears on Ctrl+Space, not on its own; browsed tabs and a tab saved to Saved Queries keep the dot (as in 1.1.0 and 1.3.0). Not run: rows 18, 20, 21 beyond the loopback default, 23, 25, 28, 30, 31 (no local pg_dump), Escape, and the macOS pass. |

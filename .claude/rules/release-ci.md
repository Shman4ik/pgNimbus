---
description: "Benchmarks, release pipeline, Actions storage budget, supply chain, Microsoft Store, website and docs publishing."
paths:
  - ".github/**"
  - "scripts/**"
  - "packaging/**"
  - "website/**"
  - "docs/**"
  - "mkdocs.yml"
  - "tests/PgNimbus.Benchmarks/**"
  - "tools/UiBench/**"
  - "Directory.Build.*"
---

<!-- Moved out of .claude/CLAUDE.md so it loads only when working on these paths. Same rule applies: keep it current in the same PR. -->

## Benchmarks pipeline

"Fast" is measured, not asserted. `.github/workflows/benchmark.yml` runs
[`scripts/benchmarks/run-benchmarks.sh`](scripts/benchmarks/run-benchmarks.sh)
(ubuntu runner + a `postgres:17` service container). It's a reusable
workflow (`workflow_call`) invoked as a job from `release.yml` — it no
longer runs on every PR or push to `main`, only as part of the release
pipeline (tag push, or a manual `workflow_dispatch` test run of
`release.yml`), so it measures a real tagged build rather than every commit.
It's also directly `workflow_dispatch`-able on its own for ad hoc
measurement. Results go to the job summary and a `bench-results` artifact;
real tag-triggered releases also append to the gh-pages history via
`benchmark-action/github-action-benchmark` (charts at
`https://shman4ik.github.io/pgNimbus/dev/bench/`) — controlled by the
`record_history` input, which `release.yml` sets from
`startsWith(github.ref, 'refs/tags/v')` so `workflow_dispatch` test runs of
the release pipeline don't pollute the trend history. Four moving parts:

1. **Startup probe** — `PGNIMBUS_STARTUP_PROBE=1` makes the app print
   `PGNIMBUS_STARTUP_PROBE window_ms=… rss_bytes=…` after its first window
   renders its first frame, then exit (`src/PgNimbus.App/StartupProbe.cs`, armed
   in `App.OnFrameworkInitializationCompleted`). `window_ms` is measured from
   OS process start, so it captures AOT-vs-JIT differences honestly.
2. **`PgNimbus.Benchmarks`** — console project measuring connect (cold pool),
   `SELECT 1` round-trip, time-to-first-`RowBatch`, and full-stream
   throughput of a 100k-row mixed-type SELECT, through `QueryEngine`'s
   streaming path (the same API the UI uses). Prints `PGNIMBUS_BENCH
   name=value` lines; config via `PGNIMBUS_BENCH_CONN/ROWS/ITERS`. Before the
   server metrics it prints in-process ones from the 2026-09 UI-thread
   audit (`stage_deletes_ms`, `copy_tsv_ms`, `history_append_ms`,
   `history_load_ms`, `editor_statement_ms`); `PGNIMBUS_BENCH_SKIP_DB=1` runs
   only those. After the stream it times the two paths where round trips add
   up: `script_ms` (a 200-statement seed script, BEGIN … COMMIT, so it counts
   round trips rather than commit fsyncs) and `batch_apply_ms` (safe mode's
   commit of 1,000 staged edits). **`roundtrip_ms` doubled in v1.0.0 on
   purpose**: every single statement is described before its one execution
   (security audit finding 1), which is a second round trip. Don't "fix" it
   by dropping the describe; `script_ms` is where the skippable describes show.
   Read `roundtrip_ms` in the bench with a pinch of salt at the 0.1 ms level:
   run after the in-process metrics, it moves with the GC's state, and an
   isolated loop over the same engine showed no difference where the bench
   showed 0.1 ms.
   **`tools/UiBench`** is the view half: the real views on Avalonia's headless
   platform with the screenshot fixtures, no display and no server, timing a
   5,000-table schema, a 5,000-statement script, a palette keystroke over
   50,000 relations, the widest result the grid shows, 1 MB of plan text and a
   key typed at the end of a 5 MB script (`ui_*`, plus the rows realized). See
   [`docs/dev/design/ui-thread-audit.md`](docs/dev/design/ui-thread-audit.md).
3. **The script** — builds JIT Release, publishes linux-x64 NativeAOT (or
   measures an existing publish dir given via `PGNIMBUS_BENCH_PUBLISH_DIR` —
   the release pipeline passes build-linux's x64 output through the
   `publish_artifact` workflow input this way, as a `.tar.gz` because
   artifact zips drop the exec bit, so the slow AOT publish isn't done
   twice), runs
   the startup probe N times per mode under Xvfb (one discarded warm-up run,
   then medians), runs the query benchmarks, and writes
   `bench-results/benchmarks.json` (github-action-benchmark
   `customSmallerIsBetter` format — keep every metric smaller-is-better, so
   throughput is reported as stream *time*), `environment.json` (CPU, cores,
   RAM, OS, kernel, SDK and server versions, the two commits) and `summary.md`.
   `PgNimbus.Benchmarks` and `UiBench` run as `PGNIMBUS_BENCH_ROUNDS` (3, 5 in CI)
   processes each, and a metric is the median over them; that is also what gives
   `connect_ms` more than one sample, since it is the first connection of a
   cold process and mostly JIT time.
   `PGNIMBUS_BENCH_SKIP_AOT=1` skips the slow AOT publish for local runs. Also
   tracks size: the AOT exe alone (`binary_size_mb`) and the shipped publish
   files (`publish_size_mb` — the publish output minus `*.pdb`/`*.dbg` debug
   symbols, mirroring the exclusion the zip/MSIX packaging applies, so the
   metric tracks what the packages actually hold rather than what publish
   leaves on disk; the publish dir is wiped before publishing so repeated
   local runs never count stale leftovers) — the latter is the more honest
   "app size" number since side-car native libs bundled alongside the exe
   (`libSkiaSharp`, `libHarfBuzzSharp`) dwarf it.
4. **The comparison with the previous release** (2026-12), measured on the same
   runner in the same job, because the absolute numbers say more about the
   runner than about the code: two v1.5.0 runs an hour apart gave 197 and 239 ms
   for AOT startup and 27 and 60 ms for the staged commit, and 15 of 27 metrics
   passed the action's 150% alert against v1.4.1, which had drawn a fast machine.
   [`scripts/benchmarks/fetch-baseline.sh`](scripts/benchmarks/fetch-baseline.sh)
   picks the highest `vX.Y.Z` tag that is an ancestor of HEAD and not the tag
   being released (a `-rc` suffix is skipped; GitHub's own prerelease flag is
   not asked, since `release.yml` sets it on every release), downloads that
   release's `pgNimbus-<ver>-linux-x64.tar.gz` and checks it against its
   `SHA256SUMS.txt`. The script checks the tag out in a temporary worktree,
   builds its JIT app and its own benchmark programs there
   (`PGNIMBUS_BENCH_BASELINE_REF`, `PGNIMBUS_BENCH_BASELINE_PUBLISH_DIR`), and
   takes the samples in turns: current, baseline, current, baseline, launch by
   launch and process by process. Only metrics both tags report are compared.
   It writes `comparison.json` (each metric as a percentage of the baseline, 100
   = unchanged), recorded on gh-pages as a second suite, and a table in the job
   summary with each side's min–max. A change is marked only when the two
   ranges don't overlap **and** it is over 20% for a time, 5% for memory or 2%
   for a size or a count. Those come from comparing one version with itself: 3
   rounds still gave about 0.8 false marks per run, 5 rounds next to none, which
   is why the workflow sets `PGNIMBUS_BENCH_ROUNDS` to 5. The price is that a
   small slowdown (under ~1.5x on a noisy metric) often stays unmarked, so read
   the Change column too. A marked regression is a `::warning::`, never a failed
   job. Any problem with the baseline (no tag, no download, a tag that no longer
   builds or runs) drops the comparison, and the summary says why; the absolute
   numbers still
   come out. The baseline restores with `NuGetAudit=false`, or an advisory
   published after that release would break every later comparison. Started by
   hand, `benchmark.yml` publishes its own AOT build on `ubuntu-latest` while the
   baseline was linked on Ubuntu 22.04, so there the AOT rows also compare two
   toolchains; from `release.yml` both come from 22.04.

Absolute numbers are machine-relative (this sandbox: ~160 ms AOT / ~2 s JIT to
first frame; CI runners differ): read them as a long trend, and read the
comparison to learn what a release changed. If a change renames a metric in
`benchmarks.json`, its gh-pages history starts over under the new name, and it
drops out of the next comparison.

**User-facing copy names the platform of every startup number** (2026-12). The
README, the docs home page and the landing page say "about half a second on
Windows, 0.2 s on Linux" (the landing page's meta descriptions give the Windows
figure alone). The Linux number is what the GitHub runner has recorded
for NativeAOT startup on every release since late July. The Windows one is not in
CI: 0.38 s to the window and 0.53 s to the first frame, the median of 50 launches
on one PC, and the README says so (`docs/dev/design/startup-2026-12.md`, which
also says why the startup probe can't be used for it). Until 2026-12 the copy said
"about 0.2 s" with no platform, in an app whose main platform is Windows. They used to say "~100 ms", a figure from a development sandbox that no
public chart backed, which is exactly the kind of number a Show HN thread asks
about first. If a figure moves for good, change all three together.

## Release pipeline

What to walk before tagging, and what past release passes found, is
[`docs/dev/RELEASE-CHECKLIST.md`](docs/dev/RELEASE-CHECKLIST.md) (living, one log row per
release); this section is how the pipeline itself works.

`.github/workflows/release.yml` runs on every `vX.Y.Z` tag push (or manually
via `workflow_dispatch`, which builds everything but skips the "release"
job so it never publishes).

**What a tag is allowed to mean, and who holds the token** (2026-09, security
audit findings 5 and 15). Four things the audit found, each now a rule:
- **The built commit has to be on `main`.** A tag can be pushed on any commit,
  and the attestation only ever proved "built by this workflow" — nothing said
  "from a reviewed commit". The first step of every build job (and `sbom`) is
  `.github/actions/require-on-main` (`git merge-base --is-ancestor "$GITHUB_SHA"
  origin/main`, over a `fetch-depth: 0` checkout). It runs on every event, not
  only tag pushes, so a `workflow_dispatch` rehearsal exercises the gate too —
  which means a rehearsal has to start from a commit already on `main`. The
  `release` job and the benchmark's `record_history` gate on
  `github.event_name == 'push' && startsWith(github.ref, 'refs/tags/v')`: a
  dispatch with a tag chosen under "Use workflow from" carries the same
  `github.ref`, and used to publish while the file's header said it never would.
  The repo-side half is settings, on since 2026-09-30: the `Release tags`
  ruleset (a `refs/tags/v*` tag can be created, never moved, force-updated or
  deleted) and immutable releases.
- **The workflow token is read-only.** Top-level `permissions: contents: read`;
  only `release` (assets, attestations) and the `benchmark` call (gh-pages
  history) get `contents: write`, and every checkout in `release.yml` and
  `benchmark.yml` sets `persist-credentials: false` — the benchmark action
  pushes through its own `github-token` input (it puts the token in the remote
  URL itself), so nothing needs one left in `.git/config`. Before this, every
  build job inherited a workflow-wide `contents: write`, and the MSBuild tasks
  of ~35 packages, the packaging tools and the smoke-launched app all ran with
  a token that could rewrite releases and `gh-pages`.
- **Nothing user-influenced is spliced into a script.** `inputs.version`,
  `github.ref_name` and `$VERSION` reach every `run:` as environment variables
  (an expression inside `run:` is expanded before the shell sees it, so a tag
  named `v1.2.3;id` would have run `id`), and
  `.github/actions/version/action.yml` refuses anything that is not
  `^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.]+)?$`. Same shape in `screenshots.yml`.
  `docs.yml` is split the same way: a read-only `build` job on every event, and
  a `publish` job that only runs for `main` and is the only one with write.
- **The release is created by `gh release create`**, the preinstalled
  first-party CLI, not `softprops/action-gh-release`: that is the one step
  holding `contents: write` beside `id-token: write`, and third-party code
  there could upload different binaries *and mint valid provenance for them*.
  Deliberately create-only — a re-run after the release exists fails rather
  than quietly replacing assets someone may already have downloaded; delete
  the release and re-run, or cut a new tag. Immutable releases are on
  (2026-09-30), so a published release can only be followed by a new tag.
- **The notes are a file in the repo**, `.github/release-notes/vX.Y.Z.md`, and
  the release is created with `--notes-file` (2026-12). It used to be created
  with `--generate-notes` and the hand-written notes pasted in afterwards:
  GitHub mails watchers once, when the release is created, so every mail held
  the raw list of PR titles while the page looked fine. The version action
  refuses a release version with no notes file, in every build job, so a
  `workflow_dispatch` rehearsal with `version=X.Y.Z` fails before the tag is
  pushed (a tag can't be moved afterwards). A dispatch with no version needs
  none.

**Every package is launched before it ships.** Each build job runs
`scripts/release/smoke-launch.sh` (or `Smoke-Launch.ps1` on Windows) against
its own artifacts with `PGNIMBUS_STARTUP_PROBE=1`, asserting both a clean exit
*and* the probe line — an app that quit before drawing anything also exits 0.
Windows smokes the publish output and the exe of the zip unpacked into a fresh
folder (and fails if a `.pdb` shipped in it), for x64 and arm64 each, and the
MSIX bundle is installed on the x64 runner and removed again; macOS smokes the publish output and the binary
inside the mounted `.dmg`; Linux smokes the publish output, the `.tar.gz`, the
`.AppImage` (`--appimage-extract-and-run`, runners have no FUSE; it also checks
the update information inside it and its `.zsync` file) and the `.deb`
after `apt-get install` resolves its own `Depends` — that last one is how a
missing runtime library gets caught here instead of on a user's machine. The
Linux legs need `xvfb`; macOS runners have a real window server. `release`
already `needs` all three jobs, so this is the publish gate. Note
`PgNimbus.App` is a `WinExe` with no console of its own — the probe line is
still readable because redirecting stdout gives the process a handle to write
to (verified, not assumed).

It produces, per tag:

- **Windows** — `win-x64` + `win-arm64`, a `build-windows` matrix
  (2026-11). Each leg runs `dotnet publish -r <rid> -p:PublishAot=true`, then
  makes a portable `pgNimbus-<version>-<rid>.zip` with
  [`scripts/windows/build-zip.ps1`](scripts/windows/build-zip.ps1): one
  top-level folder of the same name, like the Linux `.tar.gz`, with no `.pdb`.
  **The arm64 leg builds natively on GitHub's free `windows-11-arm` runner**
  (public repos only), like the Linux arm64 leg. A cross-compile on the x64
  runner would need the VS ARM64 build tools there, and its output could not be
  smoke-launched on an x64 machine. It was added when Partner Center's Packages
  page began recommending Arm64 packages (2026-11-07): Windows on Arm had been
  getting the x64 build under emulation, which works but loses the startup
  time the app is sold on. **A smoke launch cannot tell the two architectures
  apart**, because Windows on Arm runs x64 programs too, so each leg first runs
  [`scripts/windows/Assert-PeArchitecture.ps1`](scripts/windows/Assert-PeArchitecture.ps1),
  which reads the Machine field of every native `.exe`/`.dll` in the publish
  output (managed assemblies skipped) and fails on any file of another
  architecture: an x64 publish, or a SkiaSharp/HarfBuzz/ANGLE library restored
  for the wrong RID. The publish step runs from `pwsh`, not bash, as the release
  checklist's local publish does (from Git Bash the link step can fail to find
  `vswhere.exe`).
  Nothing installs; the app's data is in `%AppData%\pgNimbus` either way, so
  replacing the folder is the update. **It replaced a per-user WiX MSI on
  2026-10-01**: the MSI was downloaded about 38 times over 30 releases (none for
  0.13.0 to 1.0.0), the Store package already covers installing and updating,
  and WiX 7 had just started to require accepting its OSMF EULA (WIX7015),
  a build dependency and a licence for a channel nobody used. What the zip gives
  up is the Start menu shortcut, the Apps entry and upgrading in place. The
  tool manifest (`.config/dotnet-tools.json`) now pins only `CycloneDX`.
- **macOS** — `osx-arm64` only, built on a `macos-15` runner (it was
  `macos-14` until GitHub stopped running that image on 2026-11-02: the job was
  cancelled before it started with "The configuration
  'macos-14-arm64-us-default' is not supported", and since `release` needs it, a
  tag would have published nothing; found on a 1.3.0 rehearsal). GitHub retired
  the last Intel macOS runner image (`macos-13`) in December 2025 and has
  said x86_64 macOS support ends entirely once the `macos-15` image retires
  (Fall 2027) — there's no GitHub-hosted way to build `osx-x64` anymore, so
  don't re-add an Intel matrix leg without a self-hosted Intel Mac runner.
  Also pins to the newest pre-installed Xcode below major version 26:
  Xcode 26 changed Swift auto-linking in a way that breaks NativeAOT's
  static link of `libSystem.Security.Cryptography.Native.Apple.a`
  ("symbol(s) not found for architecture arm64" / `pal_swiftbindings`),
  closed "not planned" upstream
  ([dotnet/runtime#116448](https://github.com/dotnet/runtime/issues/116448)).
  The publish output is wrapped into an **ad-hoc signed** (`codesign --sign -`),
  un-notarized `.app` + `.dmg` by
  [`scripts/macos/build-app-bundle.sh`](scripts/macos/build-app-bundle.sh),
  which also generates `.icns` directly from the `design/masters/icon/` tiles
  via `sips`/`iconutil` (stock macOS tools, no extra dependency) — each
  iconset slot uses the exact-size master when one exists, else downscales
  from `icon-1024.png`.
  **The ad-hoc signature is not decoration, it picks which Gatekeeper dialog a
  user sees** (added 2026-08, after 0.11.1 shipped with none): a quarantined
  bundle carrying *no* signature is reported as "pgNimbus is damaged and can't
  be opened. You should eject the disk image", which reads as a corrupt
  download, sends people back to Releases for the same bytes, and has no
  right-click → Open escape. The same bundle ad-hoc signed fails the same
  Gatekeeper check as "Apple cannot check it for malicious software" — true,
  and clearable by right-click → Open (System Settings → Privacy & Security →
  Open Anyway on Sequoia). It is also what makes an arm64 binary loadable at
  all. Two consequences for the script: the NativeAOT `*.dsym` is deleted
  before signing (a `.dsym` is itself a bundle directory, the one shape
  `codesign --deep` won't seal inside `Contents/MacOS`, mirroring the Linux
  packages' `*.dbg` exclusion), and dylibs are signed inside-out before the
  bundle. The `.dmg` also carries the `/Applications` symlink it had always
  claimed to (the volume used to hold the app alone, so the obvious gesture was
  double-clicking it on the read-only image — that is where "the disk image
  should be ejected" came from). `release.yml`'s mounted-`.dmg` smoke step
  gates both: `Signature=adhoc` present after `hdiutil`, and the symlink there.
  **The bundle must not ship debug symbols, and must not promise an older macOS
  than it was built for** (2026-09-29, first real-Mac pass of 1.0.0). The script's
  `rm -rf *.dsym` never matched NativeAOT's `PgNimbus.App.dSYM` (bash globs are
  case-sensitive), so 130 MB of symbols shipped in every `.dmg` (189 MB installed
  instead of 58). It now removes `*.dSYM` and `*.pdb` with `find -iname`. The
  Info.plist's `LSMinimumSystemVersion` said 11.0 for a binary whose `minos` is 12.0,
  so macOS 11 failed in dyld instead of showing "requires macOS 12"; it was 12.0 then.
  **.NET 11 raised the floor to macOS 14** (2026-11, #426): the binaries' `minos` is
  14.0 and the plist stayed at 12.0 until the 1.4.0 rehearsal's mounted-`.dmg` check
  refused it. It is 14.0 now, and the README, the install guide and the landing page
  say macOS 14. The next .NET major may move it again; the check will say so.
  The mounted-`.dmg` step gates both (no `*.dsym`/`*.pdb` anywhere in the `.app`;
  the plist value not older than the highest `vtool -show-build` `minos` of any
  Mach-O), and `MacOSEntitlementsTests` keeps the template from going under 12.
  **Ad-hoc signing has a Keychain cost** that only a Developer ID removes: see
  hard rule 4 in `CLAUDE.md` and "Known caveats" in `docs/dev/RELEASE-CHECKLIST.md`.
  None of this substitutes for a Developer ID signature plus notarization,
  which needs a paid Apple account and would remove the warning outright.
  **Both `codesign` calls also pass `--options runtime`** (security audit
  2026-09, finding 18): without hardened runtime, any process running as the
  same user can launch pgNimbus with `DYLD_INSERT_LIBRARIES` and run
  arbitrary code as it — inheriting whatever the app's ad-hoc code hash is
  trusted for, a Keychain item's ACL included. Hardened runtime also turns on
  library validation, which refuses to load a dylib unless it carries the
  main executable's own Team ID; every dylib in the bundle is ad-hoc signed
  alongside the app (no Team ID at all), so library validation would refuse
  them all at launch. `packaging/macos/Entitlements.plist` sets
  `com.apple.security.cs.disable-library-validation` to allow exactly that
  and nothing else, and both `codesign` calls pass `--entitlements` pointing
  at it. Developer ID plus notarization (ROADMAP T5) is still the fix that
  removes the Gatekeeper warning outright; this closes the arbitrary-code-
  execution gap in the meantime, on the same ad-hoc signature.
  The plist is only read by `codesign` on the release runner, so `MacOSEntitlementsTests`
  parses it as XML in every build: the first 1.0.0 tag run failed there with "Failed to
  parse entitlements: AMFIUnserializeXML: syntax error near line 6", because a comment said
  `(--options runtime)` and `--` may not appear inside an XML comment.
- **Linux** — `linux-x64` + `linux-arm64` (the arm64 leg runs natively on
  GitHub's free `ubuntu-22.04-arm` runners — no cross-compile toolchain).
  **Both legs build on Ubuntu 22.04, never `ubuntu-latest`** (2026-10): a
  NativeAOT binary needs the glibc it was linked against, and the linker
  binds each symbol to the newest version the build machine has. 1.1.0 was
  linked on 24.04 and took `fmod`/`fmodf@GLIBC_2.38`, so none of the three
  packages started on Ubuntu 22.04, Debian 12 or RHEL 9, and the AppImage
  catalog's test (which runs on the oldest supported Ubuntu LTS) refused it
  (AppImage/appimage.github.io#6624). The smoke tests run on the build runner,
  so they could never see it; `scripts/linux/check-glibc.sh` reads the floor
  from the publish output instead and fails above `GLIBC_CEILING` (2.35).
  When GitHub retires `ubuntu-22.04`, move both runners and the ceiling to the
  next LTS in one change.
  Each RID is packaged three ways by
  [`scripts/linux/build-packages.sh`](scripts/linux/build-packages.sh):
  `.AppImage`, named `pgNimbus-<ver>-x86_64.AppImage` / `-aarch64.AppImage`
  (not `…-linux-x64…` like the other two: the AppImage catalog's test warned
  that an AppImage name should not say "linux" and should spell the
  architecture the AppImage way, AppImage/appimage.github.io#6624, 2026-10),
  with update information embedded (`appimagetool -u
  gh-releases-zsync|Shman4ik|pgNimbus|latest|pgNimbus-*-<arch>.AppImage.zsync`)
  and the `.zsync` file that goes with it published beside it, so
  AppImageUpdate can fetch the next release and download only the changed
  blocks. appimagetool writes the `.zsync` into its working directory through
  `zsyncmake` (apt: `zsync`, installed by its own step in `build-linux`) and
  only warns when that is missing, so the script refuses to build without it
  and checks the file exists. The smoke step also reads
  `--appimage-updateinformation` back from the built AppImage. The `.zsync`
  is listed in `SHA256SUMS.txt`, attested and attached like the AppImage; the
  releases are immutable, so a `.zsync` forgotten at tag time cannot be added
  later (the tooling: appimagetool **1.9.1** and the type2 runtime release
  **20251108** downloaded at build time, each checked against a hardcoded
  sha256 — the `digest` GitHub publishes per release asset — and the runtime
  handed over with `--runtime-file`, so appimagetool never fetches "latest"
  on its own; it used to come from the moving `continuous` release with no
  checksum, and the runtime it then downloaded is the first code that runs
  when a user starts the AppImage (2026-09). Run with
  `--appimage-extract-and-run` since CI runners lack
  FUSE; `AppRun` is a plain symlink to the binary — NativeAOT resolves the
  side-car `libSkiaSharp`/`libHarfBuzzSharp` next to `/proc/self/exe`, so
  no wrapper script), `.tar.gz` (the publish output under a versioned top
  dir), and `.deb` (`dpkg-deb`, package id `pgnimbus`, binary at
  `/usr/lib/pgnimbus/` + `/usr/bin/pgnimbus` symlink; `Depends` lists the
  X11-family libs Avalonia's X11 backend uses at runtime plus fontconfig
  for Skia — Skia/HarfBuzz themselves are bundled; a semver prerelease `-` becomes Debian `~` so CI test versions
  sort before releases). The desktop entry comes from
  [`packaging/linux/pgnimbus.desktop.template`](packaging/linux/pgnimbus.desktop.template)
  (`__EXEC__` placeholder: the AppImage execs `PgNimbus.App`, the deb
  `pgnimbus`), icons from the `design/masters/icon/` tiles. The NativeAOT
  `*.dbg` symbols side-file is excluded from all three packages. Unsigned,
  like the other direct-download channels.
- **winget** — the `windows-packages` job renders (via
  [`scripts/winget/render-manifest.sh`](scripts/winget/render-manifest.sh)
  and the templates in `packaging/winget/`) the three manifest files
  winget requires and validates them with `winget validate`. The installer
  manifest lists two installers, `x64` and `arm64`, one per zip, each naming
  the exe inside its own `pgNimbus-<version>-<rid>` folder, so the job needs
  both zips' SHA256. That is why it moved out of the x64 build (where it ran
  to save a runner) into the job after both legs, which builds the MSIX bundle
  too. The installer is `zip` with a nested `portable`
  exe aliased `pgnimbus`, and `ArchiveBinariesDependOnPath: true` puts the
  unpacked folder on PATH instead of symlinking the exe, which loads the
  native libraries beside it. It does
  **not** submit them anywhere, and that is now a decision rather than a
  pending step (2026-09 backlog review, issue #134 closed): `winget install
  pgNimbus` already resolves through the `msstore` source to the
  Microsoft-signed Store package, so a community-source entry would only add
  the unsigned zip beside it. The generated `winget-manifests.zip` release
  asset stays, so the first `winget-pkgs` PR (which registers the
  `pgNimbus.pgNimbus` identifier) can still be filed by hand if the msstore
  source turns out not to be enough — e.g. machines where it is disabled.

The direct-download zip is **unsigned** and stays that way — deliberately
**not** pursuing a paid signing service (Azure Artifact Signing / a purchased
Authenticode cert): pgNimbus is a free OSS project with no revenue. macOS is
the one exception on the plan (ROADMAP T5, confirmed 2026-09-27): a Developer
ID signature plus notarization for the `.dmg`, because there is no free
equivalent of the Store's re-signing there and the ad-hoc signature above still
leaves every Mac user at "Open Anyway". Until that lands the `.dmg` is ad-hoc
signed only. Microsoft
Store publishing gets the trust/SmartScreen benefit for $0 instead (Store
re-signs an uploaded MSIX with its own trusted certificate during
certification — the package only needs a throwaway self-signed cert to
satisfy the upload requirement, not a purchased one), and Store apps are
automatically discoverable via winget's built-in `msstore` source with no
separate winget submission. It's an *additional* channel, not a replacement
for the direct zip, and the two coexist.

### Actions storage is a 0.5 GB budget (2026-08)

The account's included GitHub Actions storage is **0.5 GB**, and it is a
*standing* budget, not a per-run one: an artifact counts for every day it
stays alive. So **every `upload-artifact` must set `retention-days`** — the
default is 90, and at 90 days this pipeline held ~6.8 GB (13x the allowance)
in copies of things that were already stored for free somewhere else. Two
rules keep it there:

1. **An artifact that ships in the GitHub Release gets `retention-days: 1`.**
   Release assets don't count against the Actions allowance, and the `release`
   job consumes these in the same run — the artifact is a job-to-job hand-off,
   not storage. That covers `windows-zip-win-x64`/`-win-arm64`, `macos-dmg-arm64`,
   `linux-packages-*`, `sbom` (from its own job since 2026-09), `winget-manifests`, and `publish-linux-x64`
   (benchmark input). A day is still long enough for a human to grab a
   `workflow_dispatch` test build, where the `release` job never runs.
   `windows-msix` is the one exception at 7 days: Partner Center submission is
   a manual download-and-upload, so it has to outlive the run. It holds both
   architectures since 2026-11, about 50 MB, so each run holds twice what it
   used to for that week. Seven is also the repository's maximum retention:
   the workflow asked for 14 until 2026-11, and GitHub quietly used 7 (the run
   log says "Using 7 instead"). Raising it means raising that setting too.
2. **Diagnostic artifacts upload on `failure()` only, for days not months.**
   The CI `screenshots` artifact is worth looking at exactly when the visual
   regression went red; on a green run it is a byte-for-byte re-render of
   `tools/Screenshot/baselines/`, which is already in git. Pair the condition
   with `if-no-files-found: ignore` — the usual failure is the render step
   throwing, which leaves the directory empty, and a missing diagnostic must
   not turn one red step into two.

Retention is **not retroactive**: lowering it leaves already-uploaded artifacts
on their original 90-day clock, so a change like this needs a one-time purge of
the backlog (`gh api repos/OWNER/REPO/actions/artifacts` → `DELETE`) to actually
free anything. The repo's default retention is set to 7 days as a backstop for
uploads that forget rule 1.

**A tag push that starts no Release run means the quota is spent** (seen
2026-08-26 on v0.11.2). The push succeeds and `actions/permissions` says
enabled, but no run is created and nothing reports an error. With no payment
method on file, GitHub blocks *all* usage, including this public repo's free
runs. kubeNimbus (private) is what fills the quota. Deleting artifacts does not
lift the block: storage bills as GB-hours over the cycle, so the total accrued so far
stays until the billing month resets. Check billing before debugging
`release.yml`, and trim kubeNimbus's artifacts, not pgNimbus's free checks.
The way out is a payment method plus a spending budget, or waiting for the reset.
A tag push does not replay. Re-trigger with `gh workflow run release.yml --ref vX.Y.Z`,
which sets `github.ref` to the tag exactly as a push would.

Runner *minutes* ride the same fix from the other side: every workflow that
triggers on both `push` and `pull_request` keys its `concurrency` group on
`github.event.pull_request.head.ref || github.ref`. Keyed on `github.ref` the
two triggers land in different groups (`refs/heads/x` vs `refs/pull/N/merge`)
and run the whole job twice for one commit — which is also two artifacts.

### Supply-chain proofs (2026-07)

Unsigned binaries still get verifiable provenance, six layers (security audit
2026-09: finding 5 added the pinned inputs, finding 18 the pinned SDK and the
pinned NuGet sources):

- **SLSA attestations** — the release job runs
  `actions/attest-build-provenance` over every published asset (needs the
  job's `id-token: write` + `attestations: write` permissions). Verify a
  download with `gh attestation verify <file> --repo Shman4ik/pgNimbus
  --signer-workflow Shman4ik/pgNimbus/.github/workflows/release.yml
  --source-ref refs/tags/v<ver>` — plain `--repo` with no `--signer-workflow`/
  `--source-ref` accepts an attestation from *any* workflow or ref in the
  repo, which proves nothing about which build produced the file. Without
  `gh`, `sha256sum -c SHA256SUMS.txt --ignore-missing` checks a download
  against the same release's checksum file, which is attested too. This is
  the $0 substitute for Authenticode on the direct-download channel; it does
  nothing for SmartScreen (the Store channel covers that). What it does *not*
  prove is that the workflow ran only reviewed inputs — which is the next
  layer.
- **Pinned inputs** (2026-09, audit finding 5). Every `uses:` in
  `.github/workflows/` and `.github/actions/` is a full 40-character commit
  SHA with a `# vX.Y.Z` comment; Dependabot's `github-actions` ecosystem
  (`.github/dependabot.yml`, monthly since 2026-12-29) moves the SHA and the comment
  together, so a pin is never a freeze. Two of the actions were pinned to
  *branches* before this (`dependency-review-action@v5`,
  `github-action-benchmark@v1`, the latter running with `contents: write`
  during a release). The .NET tool `CycloneDX` is an exact version in
  `.config/dotnet-tools.json`; appimagetool and the AppImage runtime are fixed
  releases with sha256 checks in `build-packages.sh` (see the Linux bullet
  above). The repo-side lock, "Require actions to be pinned to a full-length
  commit SHA" (`actions/permissions` `sha_pinning_required`), is on since
  2026-09-30, so a future `@v8` fails the run instead of slipping past review
  (local `./` actions and the local reusable workflow are exempt).
- **SBOM** — its own `sbom` job (ubuntu, `contents: read`) generates a
  CycloneDX JSON SBOM of the App's full NuGet graph (`dotnet dotnet-CycloneDX`
  from the tool manifest on `PgNimbus.App.csproj`, `-c Release`, the
  configuration the binaries ship in), then
  `scripts/release/sbom_add_runtime.py` (stdlib-only, unit-tested in
  `scripts/release/test_sbom_add_runtime.py`) patches in two components the
  NuGet graph can't see: the `Microsoft.NETCore.App.Runtime.linux-x64`
  runtime pack a NativeAOT publish statically links in (GC, TLS and crypto
  code — exactly the code a security audit would want listed) and the
  matching `Microsoft.DotNet.ILCompiler` toolchain pack. Neither is a
  `<PackageReference>`; the SDK resolves them at publish time for the target
  RID, so `dotnet-CycloneDX` never lists them on its own. The version is read
  from `dotnet --list-runtimes`, filtered to the SDK's own major.minor (from
  `global.json`'s pinned `sdk.version`) rather than the first line, since a
  GitHub-hosted runner carries several side-by-side major versions; the
  `sbom` job installs the same SDK the build legs do, so that is the runtime
  build-linux's x64 leg links. Ships as the `pgNimbus-<ver>-sbom.cdx.json`
  release asset, checksummed and attested like the binaries. Generated once —
  the NuGet graph is RID-independent, and the one runtime component names
  linux-x64 only (the Windows and macOS packs are not listed). It used to be a
  step of the linux-x64 build leg, after the packages were built; moved out so
  a third-party tool never shares a runner with the binaries that ship.
- **Vulnerability gates** — the repo-root `Directory.Build.props` sets
  `NuGetAuditMode=all` (transitive packages too) and promotes
  moderate/high/critical audit warnings (NU1902–NU1904) to errors, so any
  `dotnet build`/`restore` — local or CI — fails on a known advisory; ci.yml
  additionally runs `dependency-review-action` on PRs to block newly-added
  vulnerable packages at review time, a required check beside `build-test`
  since 2026-09-30.
- **Pinned SDK line** — `global.json` carries `sdk.version` `11.0.100` with
  `rollForward: latestFeature`: any 11.0 SDK at or above it builds, so the
  1xx-band SDK Ubuntu's apt package ships (the verify skill's sandbox recipe)
  still works, while a 10.0 or 12.0 SDK does not pick the build up. It is a
  floor, not the release's exact SDK (CI installs the newest `11.0.x`); the
  runtime pack a release actually links is what the SBOM records (above), and
  `sbom_add_runtime.py` reads the major.minor from this file. Moving to a new
  .NET major (10 to 11 on 2026-11-12, two days after 11.0.0 shipped) changes
  this file, every `TargetFramework`, the `dotnet-version` in each workflow,
  the `sdk:` image tags in `.oss-scanner/Dockerfile` and
  `scripts/screenshots/render-linux.sh`, and the `bin/Release/net*` paths in
  `scripts/benchmarks/run-benchmarks.sh`, in one change.
- **Pinned NuGet sources** — the repo-root `nuget.config` clears every
  package source but nuget.org and maps every package id to it with
  `packageSourceMapping`. Without it, a restore reads whatever sources a
  machine has accumulated (a corporate feed, a leftover from another
  project), which is the opening `dotnet restore`/`build` needs for a
  dependency-confusion attack: a package on an extra source, named like one
  this repo already restores, silently wins.

### Microsoft Store (MSIX)

The `windows-packages` job (after both `build-windows` legs) packs the two
unpacked zips into one self-signed `pgNimbus-<version>-win.msixbundle` via
[`scripts/windows/build-msix.ps1`](scripts/windows/build-msix.ps1): an x64 and
an arm64 `.msix` inside, each signed, then the bundle signed, all with the same
ephemeral certificate. It is uploaded as the `windows-msix` CI artifact —
**not** attached to the public GitHub Release, since a self-signed MSIX can't
be installed without the user manually trusting the cert first, and Store
re-signing only happens after you upload it to Partner Center. The packages are
made from the zips rather than the publish folders: a zip holds the publish
output minus `.pdb` files, exactly what the script packs, so the Store gets the
bytes that were smoke-launched.

**One bundle, not two packages** (2026-11). Partner Center takes either (a
submission can hold several `.msix`, one per architecture, or one
`.msixbundle`), and its package requirements say bundles "should be generated
whenever possible"; a bundle is also one file to upload instead of two to keep
apart. The Store installs the package that matches the device. Before the bundle
the single package declared no `ProcessorArchitecture`, which makes it `neutral`,
so Windows on Arm got the x64 exe; the manifest template now takes it from
`$ARCH$`. **The first bundle submission must drop that neutral package**: a
neutral package also applies to 32-bit x86 Windows, which the bundle does not
cover, so Partner Center may keep offering it there unless it is removed from
the submission's package list (it offers to remove redundant packages; check
the last neutral package is gone either way).

**The bundle is installed before it is uploaded.** Partner Center is otherwise
the only place it is ever opened, and it reports a bad package only after the
upload. The job trusts the upload certificate (`-CertificateOutput` writes its
public half) in `LocalMachine\TrustedPeople`, `Add-AppxPackage`s the bundle,
checks that Windows picked the `X64` package and that `PgNimbus.App.exe` is in
it, removes the package and the certificate. It does not launch the installed
app: the zip of the same bytes was already launched.

- **Manifest**: [`packaging/msix/Package.appxmanifest`](packaging/msix/Package.appxmanifest)
  is a template (`$VERSION$` and `$ARCH$` placeholders) with `Identity/Publisher` hardcoded
  to this repo's reserved Partner Center product identity
  (`DmitriiShmanev.pgNimbus` / `CN=04FDF7B0-6D86-4EB7-B798-21CD434897BC`,
  Store ID `9N6SZT42XJ24` — the listing is **live** as of 2026-07:
  <https://apps.microsoft.com/detail/9N6SZT42XJ24>) — plain
  Win32/Desktop Bridge (`runFullTrust`
  capability, `EntryPoint="Windows.FullTrustApplication"`), not Windows App
  SDK, since the app is a native AOT exe with no WinUI dependency.
- **Languages** (2026-11): the manifest's `<Resources>` lists `en-us` and one
  `<Resource>` per `Strings.<tag>.resx`, which is what the Store page shows as
  supported languages. 1.4.0's first bundle said `en-us` alone beside five
  translations; `MsixManifestTests` now keeps the two in step. Each declared
  language wants a Store listing in Partner Center (Store listings › Add/remove
  languages); the texts are in `design/store/listing/`.
- **Tile assets**: `src/PgNimbus.App/Assets/Msix/*.png` (Square44x44Logo,
  Square150x150Logo, StoreLogo — each as 5 DPI-scale files, plus
  Square44x44Logo's 10 unplated targetsize files) are generated by
  [`scripts/windows/make-app-icons.ps1`](scripts/windows/make-app-icons.ps1)
  from the `design/masters/icon/` tiles (44/50/150 px scale-100 bases from the
  48/48/256 px masters respectively; scale-200/400 sizes that exceed their
  small master fall back to the 1024 px master to avoid upscale blur; the
  unplated variants reuse the transparent `window-{dark,light}-256.png`
  masters) — excluded from `AvaloniaResource` in the App csproj since they're
  packaging-time-only. A single flat file per logo used to be enough for the
  package to *build*, but Windows silently backplates/shrinks it on the
  taskbar, Start, and the sideload "Install app?" dialog when it can't find a
  qualifier-matched size — hence the scale/targetsize sets (fixed 2026-07).
- **`build-msix.ps1`**: takes `-Package <arch>=<folder>` once per
  architecture (`x64`, `arm64`) and writes a `.msix` for one or a
  `.msixbundle` for several (`makeappx bundle /bv <version>`; without `/bv`
  the bundle is stamped with the current date and time). Per package it stages
  the folder + tile assets + the manifest rendered for that architecture,
  checks the files with `Assert-PeArchitecture.ps1` (a package marked arm64
  must hold arm64 code: the Store installs it only there), then runs
  `makepri.exe` (`createconfig` + `new`) to compile those
  qualified filenames into a single `resources.pri` — without it, Windows
  only ever resolves the scale-100/unqualified assets and the rest just sit
  in the package unused. `createconfig`'s default `priconfig.xml` splits
  scale-qualified resources into separate `resources.scale-*.pri` side files
  (meant for bundles that carry resource packages, one per scale, with
  matching manifest `<ResourcePackage>` entries); each of our packages carries
  every qualified icon itself (a few hundred KB), so the script strips that
  `<autoResourcePackage>` splitting and everything lands in the one
  `resources.pri` actually included in the package. Then
  packs with `makeappx.exe` and signs with an ephemeral
  `New-SelfSignedCertificate` (Subject matching the manifest's `Publisher`,
  one certificate for every package and the bundle, deleted from the cert
  store with its key at the end). Resolves `makeappx`/
  `makepri`/`signtool` by globbing every installed Windows SDK's
  `bin\<ver>\x64` dir (`arm64` first on an Arm machine) and taking the
  newest, so it doesn't hardcode an SDK version that'll drift on GitHub's
  runner images. MSIX versions are 4-part
  with the last field forced to `0` (Store convention) —
  `ConvertTo-MsixVersion` strips any prerelease suffix like `-ci.42` from
  `VERSION` before padding.
- **Listing media** (2026-09): screenshots (PNG only; GIFs are refused) in
  `design/store/screenshots/`, the trailer and its thumbnail in
  `design/store/trailer/`, and the 16:9 Super hero art the trailer needs in
  `design/store/`. How each is regenerated: `design/LOGO-ASSETS.md` and
  `scripts/demo/record/README.md`.
- **Submission** (manual, not automated yet): the first submission passed
  certification and the listing is live. For updates: download the
  `windows-msix` artifact from the release workflow run and upload the
  `.msixbundle` in it through Partner Center → this product → Packages, check
  the package table lists an x64 and an arm64 package (and, the first time,
  that the old neutral package is removed), then submit for certification.
  Could move to the Microsoft Store submission API later (needs its own
  Entra ID app registration under the Partner Center account — free,
  unrelated to Azure Artifact Signing).
- **Ratings** (2026-11): the packaged app carries a passive "Rate pgNimbus in
  the Microsoft Store" entry (☰ menu, palette, About box) that opens the
  listing's review page. It shows only under a package identity, so a
  sideloaded `windows-msix` artifact shows it too; nothing else does. Check it
  once on an installed Store build: the item is there and opens the Store's
  review dialog. CLAUDE.md UI rule 4 has the details.

## Project website + docs (GitHub Pages)

The `gh-pages` branch hosts three independent things at three paths, and nothing
that writes to one may touch the others: `/` is the landing page, `/docs/` is
the documentation site, `/dev/bench/` is the benchmark history.

### Documentation site (`/docs/`)

MkDocs Material, configured in the repo-root [`mkdocs.yml`](mkdocs.yml), built
from `docs/`. Contributor notes (design records, the release checklists)
live in `docs/dev/`, and `exclude_docs` keeps it and the git-ignored
`marketing/` out of the published site — **only pages listed in `nav`
ship**. Published by
[`scripts/website/publish-docs.sh`](scripts/website/publish-docs.sh), which
replaces `gh-pages:/docs/` alone; `.github/workflows/docs.yml` builds it with
`--strict` on every PR touching `docs/`/`mkdocs.yml` (so a broken link or a page
missing from `nav` fails the check) and publishes on push to `main`. Local
preview: `pip install -r docs/requirements.txt && mkdocs serve`.
`docs/reference/keyboard-shortcuts.md` is **generated** — see UI design rule 5,
don't hand-edit it. `docs/assets/{logo,favicon}.png` are copies of the
`design/masters/icon/` tiles; refresh them if the masters change.

**User-facing prose goes through the `humanizer` skill.** `.claude/skills/humanizer/`
is vendored from <https://github.com/blader/humanizer> (MIT; see its `SOURCE.md`
for the update procedure and the one standing deviation — the README keeps its
emoji section headings). Apply it to the README, the `docs/` pages, release
notes and website copy — its hardest rule is no em/en dashes in user-facing prose,
which is why those files read differently from this one. `CLAUDE.md` and code
comments are internal and keep their own voice.

### Landing page (`/`)

<https://shman4ik.github.io/pgNimbus/> is a hand-written static landing page.
Source of truth is [`website/index.html`](website/index.html) (self-contained
HTML+CSS, light/dark via `prefers-color-scheme`, no external requests);
[`scripts/website/publish-site.sh`](scripts/website/publish-site.sh) assembles
it with assets copied from `design/masters/` and `docs/screenshots/` into the
**root of the `gh-pages` branch** and pushes. The same branch hosts the
benchmark history under `dev/bench/` (written by benchmark-action from the
release pipeline) — the publish script must never touch that directory.
Publishing is manual: edit `website/index.html`, run the script. If the
screenshots or download links change (e.g. a new install channel), update the
page in the same PR.

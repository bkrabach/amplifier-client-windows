# Windows qualification

This is a development candidate, not a signed installable product. Track each
claim against the tested source/artifact; Mac qualification does not transfer.

## Reproducible local checks

.NET SDK is pinned in global.json. Python 3.13 and the exact Pillow version in
scripts/requirements.txt prepare lossless APNG frames.

```powershell
./scripts/build.ps1
& ./.artifacts/preview-win-x64/Amplifier.exe --self-test
& ./.artifacts/preview-win-x64/Amplifier.exe --preview
```

`--self-test` runs off-screen WPF rendering for all six shapes in both finishes
and a synthetic current-user DPAPI round-trip. It never connects to a host.
Results go into the preview's `native-checks` directory in LocalAppData.
`--preview` shows synthetic activity, disables connection enrollment and message
submission, and uses a separate mutex/settings directory. It does not run at login.
Quit from its tray menu. This is the safe visual-review entry point.

The ordinary executable uses a different settings directory and supports explicit
restricted chat pairing. It remains an unqualified development path. Neither mode
contains a browser/desktop task executor or host credentials in navigation.

## Implemented and source-tested

- HTTPS origin restrictions and scoped attach/observation discovery.
- Generic observation-only reads using existing restricted paired credentials;
  explicit identity and shared-dismissal discovery, with no companion-feed fallback.
- Sequential bounded pagination, empty continuation pages, count completion,
  coherent revisions, cursor recovery, authentication failure and response bounds.
- Per-service isolation, explicit global/grouped ordering and shared exact-state
  dismissal receipts. Appearance and layout preferences remain local.
- Saved replies before submission, immutable retry identity/target, uncertain
  delivery retention and no startup/reconnect replay.
- Hover grace/drag hold, anchored viewport limits and semantic animation playback.
- Native shell cross-build and original artwork provenance.

## Required before general release

- Normal independent source review and accepted source identity.
- Synthetic live service acceptance inside an owned DTU using the supported host
  release. HTTP fixtures prove client logic, not actual service integration.
- Windows interactive focus/drag/click/resize/scroll, mixed-DPI displays, screen
  edges, taskbar placement, sleep/resume, Narrator, keyboard and reduced motion.
- Native actionable notifications, duplicate-activation handling and warm browser
  handoff; no claim that opening a URL reuses an existing PWA window.
- Composer new-chat creation and durable editable drafts; current composer targets
  existing observed chats and saves send intent before delivery.
- Broader tool-action coverage beyond bounded host-provided display summaries.
- Stable application/notification identity, opt-in startup, signed installer and
  signed update delivery, including exact-artifact clean install/upgrade/uninstall.
- Windows signing/publisher identity and protected publication workflow. No Mac
  signing credential is suitable for or copied into this repository.

A successful native off-screen test does not qualify user focus, accessibility,
notifications, pairing, browser reuse or signed installation. ARM64 requires its
own actual runtime qualification even though a publish target is available.

## Notification parity follow-up

Core checks cover stable Mac-compatible attention tiers, pinned notices outside
active sessions, unread/working deduplication, size defaults, bounded preview
revalidation, raw-tool exclusion, and exact-origin PWA launch arguments. Native
Windows 11 synthetic-window checks exercise actual wheel delivery through gaps at all
three sizes, no outside capture, retained row anchor and foreground focus, and
visibility-mode changes preserving size/expansion. These checks use synthetic
windows and no service writes. The installed Edge PWA was launched twice through
the candidate: its window handle and total Edge window count stayed unchanged.
That establishes warm root-workspace reuse, not a full browser/profile or deep-link
acceptance matrix. Other origins without an installed PWA retain browser fallback.

The Mac context-menu equivalent is independently qualified and released by its
canonical repository; no Windows result is represented as Mac acceptance.

## Shared observations preview

The generic-only transport passed bidirectional dismissal, host restart and new-state
checks against an isolated real service using separate Mac and Windows credentials.
Existing credentials remain valid on Unified 0.103.0; unsupported hosts require an
update. These are transport checks, not signed installer qualification.

## Complete-host setup candidate

Portable checks cover client-only versus full metadata, changed archive/setup/
manifest bytes, mismatched release and architecture, authenticated readiness,
wrong-root refusal, HTTPS-only localhost and reuse of a newer host. Native
`--self-test` also checks the accessible local setup action exists only in the
full package while remote pairing remains available. Those checks do not execute
the installer or establish Windows 11 consumer acceptance.

`write-build-manifest.py` binds a clean exact client source and actual PE target
to `.artifacts/client-win-x64.json` (or ARM64). Unified’s canonical desktop composer
combines it with the separately qualified host and native setup. Signed full
distribution, real setup/upgrade/rollback, certificate consent, browser pairing
and a clean Windows 11 account remain required before public consumer release.

## Outer installer qualification

The build workflow now compiles an unsigned current-user native installer and
runs `scripts/test-installer.ps1` on the disposable hosted Windows account. It
checks actual installation, every installed file hash, Start-menu registration,
same-artifact reinstall, the installed application's native self-test, uninstall,
and preservation of synthetic saved client state. It refuses an account that
already contains client state. Evidence is `installer-checks/installer-checks.json`
and the three native installer logs. Failed/unknown operations retain owned state.

The full composed path uses the same template and fixture, with all host files in
the verified inventory. Passing this check does not itself run local host setup,
OS certificate consent, browser pairing, a two-release upgrade, or real Windows
11 OOTB acceptance. Artifact receipts continue to say `signed: false` and
`public_acceptance: false`; public release still requires protected signing and
the remaining acceptance gates.

For a distinct-version native upgrade, manually dispatch the build with
`baseline_client_run_id` naming the successful retained preview.4 native build.
The workflow verifies its actual run head and client manifest, safely extracts
the original client ZIP, and wraps those exact bytes with today's installer.
It does not claim that a historical installer existed. Install preview.4 first,
then preview.5; verify the installed assembly version and every candidate file,
read saved synthetic connection/draft records through the installed app's own
state parser, and preserve those bytes through reinstall and removal. Evidence
is `upgrade-checks/installer-checks.json`. Ordinary client-only checks still run
without a nominated baseline. Public signed updates are not established by this
private upgrade fixture.

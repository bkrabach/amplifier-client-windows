# Windows qualification

This is a development candidate, not a signed installable product. Track each
claim against the tested source/artifact; Mac qualification does not transfer.

## Reproducible local checks

.NET SDK is pinned in global.json. Python 3.13 and the exact Pillow version in
scripts/requirements.txt prepare lossless APNG frames. Git and Node 22 with npm build the
pinned web client’s offline Settings entry in a temporary folder. No developer
tools or network fetch are needed to open the bundled page.

```powershell
./scripts/build.ps1
& ./.artifacts/preview-win-x64/Amplifier.exe --self-test
& ./.artifacts/preview-win-x64/Amplifier.exe --workspace-self-test
& ./.artifacts/preview-win-x64/Amplifier.exe --preview
```

`--self-test` runs off-screen WPF rendering for all six shapes in both finishes
and a synthetic current-user DPAPI round-trip. It never connects to a host.
Results go into the preview's `native-checks` directory in LocalAppData.
`--preview` shows synthetic activity, disables connection enrollment and message
submission, and uses a separate mutex/settings directory. It does not run at login.
Quit from its tray menu. This is the safe visual-review entry point.

The ordinary executable uses a different settings directory and supports explicit
normal workspace login and optional restricted Tempo pairing. It remains a
development path until the complete signed installation is qualified. Neither mode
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
- Native actionable notifications, installed shortcut activation, real host sign-in
  and foreground reuse of exact chat destinations.
- Composer new-chat creation and durable editable drafts; current composer targets
  existing observed chats and saves send intent before delivery.
- Broader tool-action coverage beyond bounded host-provided display summaries.
- Stable application/notification identity, preference-preserving service startup, signed installer and
  signed update delivery, including exact-artifact clean install/upgrade/uninstall.
- Windows signing/publisher identity and protected publication workflow. No Mac
  signing credential is suitable for or copied into this repository.

A successful native off-screen test does not qualify user focus, accessibility,
notifications, pairing, browser reuse or signed installation. ARM64 requires its
own actual runtime qualification even though a publish target is available.

## Retain an ARM64 build for installer composition

Dispatch the existing **Windows client** workflow on the exact accepted source
with `runtime: win-arm64`. It runs `scripts/build.ps1 -Runtime win-arm64` on
the ordinary Windows x64 runner and retains `unsigned-windows-preview-arm64`:
the self-contained native ZIP, `client-manifest.json`, and the verified Microsoft
WebView2 prerequisite with `webview2-manifest.json`. The existing builder also
runs the platform-independent core checks. It executes no ARM64 binary and
claims no ARM64 rendering, installation or hardware acceptance.

Ordinary pushes, pull requests and the default `win-x64` dispatch retain the
existing x64 build and native checks. Runtime-specific concurrency keeps the
ARM64 producer independent of those checks. Installer composition consumes the
original artifact and source manifests without relabeling them; ARM64 runtime
and installed qualification remain separate.

## Notification parity follow-up

Core checks cover stable Mac-compatible attention tiers, pinned notices outside
active sessions, unread/working deduplication, size defaults, bounded preview
revalidation and raw-tool exclusion. Native
Windows 11 synthetic-window checks exercise actual wheel delivery through gaps at all
three sizes, no outside capture, retained row anchor and foreground focus, and
visibility-mode changes preserving size/expansion. These checks use synthetic
windows and no service writes. Historical PWA-launch qualification does not transfer to the new WebView2 workspace.

`--workspace-self-test` opens only synthetic loopback pages in a unique temporary
user directory. It exercises real WebView2 rendering, separate account storage,
same-registration session sharing, same-window computer switching with both
drafts retained, repeated opens, exact chat reuse, current-user named-pipe activation and owned profile cleanup. It never uses
saved computer credentials or operates a service. The ordinary Windows build job
retains its finite result; this is distinct from physical sign-in/installer evidence.
Core checks also cover exact removed-target refusal, URI/scheme boundaries, session
binding, activation parsing, new-user-only Tempo defaults, exact installed-owner
observation and uncertain start/stop retention. The native check uses a simulated
service command owner for consent, saved intent, no replay after reload, and
remote-only isolation. Installer cases exercise acknowledgment after save, repeated
registration, changed-installation refusal, preference and uncertain-operation
preservation, and background launch leaving a stopped service stopped. These
remain simulated service checks, not real Windows installation qualification.

The Mac context-menu equivalent is independently qualified and released by its
canonical repository; no Windows result is represented as Mac acceptance.

## Shared observations preview

The generic-only transport passed bidirectional dismissal, host restart and new-state
checks against an isolated real service using separate Mac and Windows credentials.
Existing credentials remain valid on Unified 0.103.0; unsupported hosts require an
update. These are transport checks, not signed installer qualification.

# Initial implementation decisions

Windows 11 is the initial target. .NET 10/WPF supplies Fluent settings controls and
transparent layered windows; Win32 nonactivation and work-area APIs implement Tempo.
This is an implementation choice, not a change to shared state/permission contracts.
Core protocol/presentation code is independent of Windows and testable without UI.

Use advertised version-1 observations: native attachment without browser state,
sessions, attention and incremental activity. The coordinated cutover removes the
companion adapter and its permission-denial fallback. Unsupported hosts report
that they need a compatible service; clients never broaden credentials to recover.
Shared exact-state dismissal and safe preview projection are coordinated with the
canonical service contract. This branch is not deployed compatibility evidence.
One bounded observation traversal per service publishes complete results only;
pagination, deadlines, protocol errors and authentication failures fail closed.
TLS validation stays enabled, redirects and cookies disabled, and advertised URLs
must remain on the registered origin. Device proof remains only in memory.

Connection scope is registration + durable host identity + chat. Pin the durable
host identity after initial authorized attachment; reject replacement rather than
retargeting work. Native identity is per installation, with a separate paired-client
binding for each credential. Local presentation state is not another unread store.

The Windows shell owns tray, passive companion, actionable settings/composer,
Windows user-protected credentials and installation lifecycle. The existing web
client owns full workspace rendering. Browser handoff cannot claim warm PWA reuse
until tested with the chosen Windows installation/profile; do not inspect or copy
private browser profile data to manufacture that proof.

The initial public home is bkrabach/amplifier-client-windows, pending the owner's
Microsoft registration and transfer. Signing identity,
installer/update channel, real Windows hardware and physical acceptance are explicit
release prerequisites. Linux compilation is not Windows interaction qualification.

### Notification interaction and navigation correction

Notification sizes are Compact (default), Comfortable and Large (the initial
pilot size); avatar size is independent. Direct context-menu visibility choices
share Settings state and preserve expansion and height. Mac's attention tiers
and stable host ordering are mirrored: action required, other attention, then
ongoing work. A chat with unread attention and active work occupies one row.
Pinned notice metadata remains sufficient even outside the active-session page.

A near-transparent viewport hit plane spans gaps and faded edges. While visible,
a Windows wheel hook handles only vertical wheel events over this exact,
unobscured window's viewport, returning all other input untouched. It is removed
when hidden/closed; no input is recorded. The independent header and passive
focus behavior remain. Refresh restores the visible row's anchor.

Optional bounded conversation detail reads enrich visible notices; membership and
priority still come solely from observations. Completion text waits for a later
complete matching fingerprint with no active turn. Tool display uses projected
labels/hints only, not raw inputs/results. A detail failure cannot broaden scope,
mark read, replay work or discard the authoritative observation.

Windows installed Edge PWA registrations provide the start origin, app ID and
profile directory. An unambiguous same-origin registration launches through Edge
with the same Chromium app/shortcut URL arguments used by the Mac adapter. No
browser profile database, cookies or credentials are read. Other/ambiguous origins
retain ordinary browser navigation. Launch-handler support in the web app remains
necessary for warm in-place navigation; discovery alone does not prove reuse.

### Shared display receipts

Each active/preparing session and attention row supplies a host-issued dismissal
identity/fingerprint. `SharedDismissals` persists an exact pending intent before
hiding it locally. The client retries only that idempotent display receipt after
connection recovery; it never retargets a newer state or replays a chat command.
A complete fresh observation retires accepted/obsolete intent. Other devices see
the accepted host receipt through the same generic collections. Read/approval
state and counts keep their canonical meanings. Corrupt local state is retained
for recovery. Appearance, geometry, hover/visibility, grouping and sound remain
local; host pins are the shared opt-in for agent-created chats.

Candidate shared wire owner: [presentation contract](https://github.com/microsoft/amplifier-unified/blob/e7bc197dd/docs/clients/presentation.md) at `e7bc197dd`, based on accepted `46f0fe683b6bf87914fcda170e0ef3f6bd26f67f`. Candidate qualification is separate from service release/adoption.

### Full-package local setup

The full Windows x64 distribution places Unified’s exact sealed `host.zip`,
`delivery.json`, `host.manifest.json`, native `Setup.exe` and `setup.json` under
`support/host`. Unified’s desktop composer verifies both producer receipts and
copies the original artifacts before final desktop signing. A client-only
distribution omits that directory. ARM64 client publishing remains available,
but full host setup waits for its native setup producer and qualification.

`LocalHostPackage` validates the release identity, fixed paths, file sizes and
SHA-256 digests before setup execution. The user explicitly chooses local setup.
Unified’s existing Windows owner handles installation, Task Scheduler, TLS/trust,
updates and rollback. The companion never installs Python or registers a service.
It observes `%LOCALAPPDATA%/Amplifier/bin/amplifier-unified.exe` through
`--consumer-setup-observe`, reusing an existing newer host. Explicit continuation
can call `--consumer-setup-service`; a cancelled UI wait never cancels or retries
an installer whose outcome is unknown.

Authenticated host readiness and ordinary Windows TLS validation must both pass
before this client starts its existing restricted browser comparison-code pairing.
The observed CA fingerprint is an additional TLS check, never a substitute for
system trust. If trust needs consent, the original native host launcher presents
the Windows question. No host credential or browser cookie is copied into the
companion. Existing remote connections and saved reply intents are unchanged.

## Guided remote connection

`RemoteHostSetup` uses the same included canonical archive in a temporary folder
restricted to the current Windows user. `HostHelperArchive` checks the selected
archive/manifest digests and rejects traversal, duplicate names, links, special
files and oversized expansion before executing the included interpreter. The
canonical `consumer_bundles.validate_bundle` then checks the full inventory.
`consumer_connection` owns certificate validation and the OS trust operation;
the companion neither writes certificate stores nor duplicates certificate rules.

An initial inspection returns the origin, digest and comparison code without
changing trust. Settings requires an explicit code comparison with the original
host before passing that digest back to the helper. It subsequently consumes the
helper’s bound success result and enters ordinary browser pairing. No local host
state, service or installation receipt is created. The controller retains a
running helper if the person stops waiting, and removes its staging only once
the child exits. Reopening Settings cannot automatically repeat that mutation.

Portable tests exercise archive/confirmation binding. Native presentation checks
exercise full/client-only choices. A real Windows remote certificate prompt and
browser pairing still require a composed, exact-host acceptance run.

## Native outer installer

The Windows client owns `installer/Amplifier.iss` and
`scripts/package-installer.py`. Inno Setup packages the exact self-contained client
tree for the current account, creates its Start-menu shortcut and registers its
uninstaller. The full variant consumes Unified's `desktop.json` and checks the
unchanged host archive, inventory and native setup hashes before compiling. The
installer never invokes a package manager or installs a host. Opening Amplifier
after installation shows the existing first-run local/remote choice.

The application identity and current-user install folder are stable across
updates. An active client must be closed explicitly before replacement; setup
does not terminate it or a host. The uninstaller removes only its installed app
files and shortcut. Connection settings, pending reply state, and independently
installed Unified host/data remain. Switching from full to client-only requires
removing the client app first, so an old embedded helper cannot silently survive
that change. Signed update discovery/delivery remains separate acceptance work;
this unsigned candidate is not an automatic updater.

Private-preview recovery uses those same installation owners: quit Amplifier,
remove **Amplifier for Windows**, then install the explicitly selected retained
earlier preview. This removes the client binaries before restoring the prior
payload, so newer files do not remain mixed with the old version. Connections
and unsent replies stay in the current user's application data. The separately
installed Unified host is not removed, restarted or downgraded. Do not remove
the host when recovering only the client.

The maintained native installer journey can select a distinct prior client run
and exercise upgrade, explicit uninstall/reinstall rollback, and subsequent
upgrade while checking exact installed bytes, native rendering, saved state,
and owned-resource cleanup. It records the prior native build wrapped by the
current installer owner; it does not invent a historical installer or automatic
failed-update recovery. Hosted Windows results remain separate from Windows 11
interactive installation and real sign-in acceptance.

Unified's full composition runs the same supplied installer tooling with
`--client <composition>/Amplifier --client-manifest <exact manifest>
--composition <composition>/desktop.json --output <new directory>`. Inno Setup
exists on the build runner only. `installer.json` records exact client source,
all included file hashes, composition hash, compiler identity and native setup
artifact hash. The original host archive and host Setup.exe remain byte-identical.

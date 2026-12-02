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
client owns full workspace rendering. The native workspace uses the host-served web client through WebView2; no frontend
source is copied into this repository.

The source home is bkrabach/amplifier-client-windows. Signing identity,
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

### Workspace and activation

`ClientController.Preferences.Services` is the only computer registry. A direct
workspace registration needs only its origin; its normal login occurs inside
WebView2. Optional Tempo pairing adds the existing restricted observation/reply
credential in DPAPI. Pairing is separate from the web session and cannot supply
local lifecycle or computer-control authority. Adding Tempo to an unpaired entry
pins its durable host identity; subsequent workspace opens use that newly bound
session and may require sign-in again. Existing open views are not retargeted.

`WorkspaceWindows` owns WebView2 environments and windows. Persistent user-data
folders use the SHA-256 of registration ID, normalized origin and host binding.
Two registrations on the same origin deliberately retain separate account sessions.
An explicit chat reuses only its matching window, or creates a new one; default
opening reuses an existing window without navigating. Changing preferred computer
never changes an existing window. Forget asks before closing that computer's views;
its saved replies and private session data are retained, never retargeted.

Only same-origin navigation stays embedded. External HTTP(S) user navigation opens
in the normal browser, and redirected external navigation requires a click. Other
schemes and credential-bearing URLs are refused. Certificate failures are canceled;
no bypass, host objects or web-message bridge is installed. The canonical served
web client remains the sole workspace implementation.

`ActivationPipe` forwards allowlisted presentation intent to the existing process.
The pipe is limited to the current OS user and desktop session, bounds input/time,
and carries registration/chat IDs rather than arbitrary URLs or native commands.
The launching process grants foreground permission only to that pipe's server PID.
No activation replays a message, changes a preferred computer or starts a host.

The Microsoft Edge WebView2 Evergreen runtime is separate from the browser. The
client pins its SDK package; a missing runtime offers Microsoft's normal download.
The eventual installer must satisfy this prerequisite through its ordinary owner.
Stable installation binding and local start/quit/start-at-sign-in require the
canonical installed launcher. Until that integration is qualified, this preview
connects to existing hosts and Quit closes only the native app. It does not infer
ownership from localhost or invoke Task Scheduler directly.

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

Tempo requests the optional sidebar chat status from both generic observation
collections when the service advertises it. It groups visible occurrences by
service and session, keeps unread separate from the current status, and counts
the resulting chat bubbles including working chats. Dismissing a bubble records
the displayed occurrences' exact fingerprints. Earlier v1 hosts retain the
existing notice-based status until their service is updated.

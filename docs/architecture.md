# Initial implementation decisions

Windows 11 is the initial target. .NET 10/WPF supplies confirmation dialogs and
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
Each window retains its visited computer views in memory; this is rendering
state, not another computer registry. The Computers menu switches that window to
the chosen view without reloading either page or losing drafts. An exact chat
activation reuses the most recently active workspace whose currently displayed
`SessionKey` matches the captured registration. A hidden retained view never
retargets a window displaying another computer. The window's stable `ChatWorkspace`
purpose keeps Reset windows separate even after their entry query is
consumed. With no matching workspace, the existing cold chat URL opens a window;
explicit New window still creates an independent one. Default opening brings the
most recently active workspace forward without selecting a computer, navigating
or checking its service. The preferred computer applies
when no workspace is open or when a new window is explicitly requested. Changing preferred computer
never changes an existing window. Forget asks before closing that computer's views;
its saved replies and private session data are retained, never retargeted.

`WorkspaceView` installs its embedded chat-launch adapter before the first
navigation, awaiting WebView2's document-start registration. The adapter runs only
in the bound top-level workspace document. It supplies `launchQueue.setConsumer`
when absent; when WebView2 exposes that API, it preserves the native queue object
and delegates consumer registration and native deliveries. A synthetic initial
URL receipt primes the shared client's cold-launch deduplication if native
registration supplies no synchronous receipt. If the first native callback is
URL-only and matches that initial URL, it is treated as the delayed initial
receipt; the standard API supplies no startup identity. A different first callback,
callbacks carrying files and all later native callbacks are forwarded unchanged.

Warm delivery passes only the captured chat or Settings URL to the existing shared-client
receiver. It does not reload the document, directly select a session, or send a
native command. The shared client's ordinary navigation owns drafts, Settings
confirmation, errors and explicit retry. Only the latest undelivered target is
retained while the document or consumer starts. Registration, document identity
and activation order bind that handoff; switching computers or closing the view
invalidates pending delivery. Leaving a document (`pagehide`) clears its queued
target and rotates its document identity. A retained document can accept a new
explicit target on return, but no delivery captured before it was left. This
transient intent adds no saved queue, timer or semantic retry. Source and adapter
checks remain separate from actual Windows workspace qualification.

Only same-origin navigation stays embedded. External HTTP(S) user navigation opens
in the normal browser, and redirected external navigation requires a click. Other
schemes and credential-bearing URLs are refused. Certificate failures are canceled;
no bypass or host objects are installed. The canonical served
web client remains the sole workspace implementation.

### App-only restart continuity

Each retained `WorkspaceView` has its own opaque 32-lowercase-hex identity, including
hidden views and independent windows showing the same registration. The document-start
adapter exposes only read-only `amplifierView` version, ID and exact origin. The shared
web client's existing private view/storage owners retain drafts, reading position and
uncertain input; native code never exports those values, credentials or page URLs.

`ClientController.PrepareAppRestart` freezes native window input for one correlated
attempt. Every retained document must confirm `amplifierViewLifecycle.prepareRestart`
with that request ID. The fixed WebView2 receipt is bounded and carries only its
view, document and request identity, readiness and a closed refusal code. Hidden
documents use the same top-level origin and current-registration checks. Navigation,
renderer loss, cancellation and changed registration invalidate readiness. A missing
receiver, unsaved editor or failed storage flush refuses the restart; a finite wait
also refuses rather than becoming permission to exit. All attempted views receive
`cancelRestart` and all native windows regain input. Nothing retries preparation or
replays a user action.

The authored workspace and exact `/login` documents use that same lifecycle.
An empty idle sign-in page or expired entry with private readers unmounted can
confirm readiness through its owner; the URL or absence of a consumer is never
evidence of readiness. Typed credentials, unresolved entry tickets/submissions
and current local edits keep their normal safeguards. A mounted offline workspace
uses its durable storage and current unsaved-work checks, not network availability.

Only after every view is ready does the existing atomic Preferences owner save the
window grouping, active retained view, registration/session binding, purpose and
geometry. `ExitForAppRestart` rechecks readiness and uses ordinary application
shutdown, bypassing `PrepareQuit` and every local service command. Disposal preserves
the saved metadata. On the next ordinary startup the same owner consumes it and
restores each view's ID at its captured origin before web boot; the web client owns
content recovery. New unrelated windows get new IDs. Removed or rebound registrations
cannot inherit a saved view; unrelated valid windows are retained. If a removed
visible view leaves valid hidden views, the window restores neutral native Settings
with those views still retained, without selecting another computer. The installed
command owns replacement and relaunch as described below; native code adds no
browser store or content serialization. Actual two-process Windows
installation/restart remains separately unqualified.

Portable checks cover metadata, correlation and all-view cancellation. The existing
native workspace fixture additionally exercises real WebView2 admission, hidden-view
refusal, cancellation and native-owner recreation in one process with synthetic
lifecycle receivers. It does not establish cross-process or real web-client recovery.

`WorkspaceChrome` integrates the shared web header with native non-client controls.
Composition alone does not keep DWM's caption pixels visible: the web page and
WPF background can still paint over them. The browser/settings region is clipped
to exclude the top-right caption strip. A sibling WPF visual draws font-independent
Minimize, Maximize/Restore and Close vectors there, with light/dark, inactive,
hover and pressed states. Its 36-DIP height and measured DWM width are also the
geometry offered to the web client, independent of page zoom and monitor DPI.
Windows retains HTMINBUTTON/HTMAXBUTTON/HTCLOSE and Snap hover. A bounded
mouse-capture transaction supplies pressed feedback without DefWindowProc's
modal caption loop starving WPF rendering; release on the same target calls the
ordinary Windows system command, and release elsewhere cancels.
Client releases use the message's signed coordinates, not the later global cursor.
Capture loss clears only presentation; cancel/deactivation releases capture only
when this window owns it. Stroke-edge guidelines retain one-device-pixel ink.
Maximized integrated windows inset the entire content root by the measured
per-monitor frame overhang, so both caption controls and web header remain fully
inside the work area. The top-right screen corner remains a Close target.
`WindowChrome` keeps the resize border; native
non-client hit tests use only validated title-area drag rectangles, retaining
Windows movement, double-click, system menu and Snap. WebView2 CSS non-client
handling stays off so there is only one movement owner. The controls' measured
bounds and page zoom determine the available CSS rectangle; device pixel ratio
is never treated as browser zoom. Fullscreen removes both strip and reservation.

An ordinary launch with no retained workspace shows a native startup panel before
the installed owner's first read or service command. Reopening after Close uses
the same path; an already open workspace is brought forward without reloading.
Only real owner milestones change the status, and navigation completion retires
the panel. A 45-second presentation deadline stops activity and exposes help and
computer selection; it neither kills nor repeats an uncertain service command.
Retry remains disabled while that original request is active. Closing the window
or selecting another computer invalidates its pending navigation, not the service.
Each window's selection generation fences both preparation results and browser-entry
issuance/navigation. Browser construction can finish hidden without acquiring a
grant; an entry already issued for an abandoned selection is discarded, never replayed.
Already-open retained documents keep their drafts. Empty Settings/startup windows
are reused for the same computer. Startup recovery keeps the exact installed-owner
failure text and offers Open Settings, Retry, Troubleshooting and Choose another
computer in that window; tray-only recovery retains its existing dialog.
The panel uses the app's System theme, independently of Tempo's avatar Finish.

The [shared presentation adapter](https://github.com/microsoft/amplifier-client-web/blob/main/docs/native-window.md)
is the only web-message capability. `CoreWebView2.WebMessageReceived` is bound to
the current top-level view and registered origin; no frame handlers are attached.
Only a bounded layout and a request to show the native computer menu are accepted.
The paired version-2 layout adds only `settings: null | {group: null | general |
ai | computers | appearance | updates | privacy}`. It reports the actual mounted,
interactive Settings experience, not a requested route. No values or commands
cross this interface. The receiver requires the advertised schema version;
version-1 parsing remains exact for independently released version-1 adapters.
The paired web protocol source is
[`b235d478`](https://github.com/microsoft/amplifier-client-web/commit/b235d478096b6da619841bafaf9232a6300a050d).
That source acceptance is not Unified selection or installed paired qualification.
Current document revisions fence queued callbacks across navigation, resize and
computer switches. Native state exposes only the displayed friendly name, geometry
and scale, never other connections or credentials. Invalid input restores the
ordinary native titlebar; an older page needs no bridge to remain usable.

The separate native menu row is removed. F10 opens the application menu;
Ctrl+Shift+M opens Computers; Ctrl+N opens a window; Ctrl+Shift+B opens the current
destination in the default browser. These menus are also in the native window
system menu. F11 toggles fullscreen. Failure panels offer Choose computer. The
ordinary web navigation stays in place, and web sign-in/profile/draft owners are
unchanged. Settings already makes Use for new windows a separate explicit action.
Source and hosted checks do not by themselves establish a physical Windows 11
Snap or installed-client acceptance result.

`ActivationPipe` forwards allowlisted presentation intent to the existing process.
The pipe is limited to the current OS user and desktop session, bounds input/time,
and carries registration/chat IDs rather than arbitrary URLs or native commands.
The launching process grants foreground permission only to that pipe's server PID.
No activation replays a message, changes a preferred computer or starts a host.

The Microsoft Edge WebView2 Evergreen runtime is separate from the browser. The
client pins its SDK package. The build selects Microsoft's official bootstrapper,
checks its Authenticode signature and retains its exact digest and publisher.
The integrated installer must use those verified bytes if `--webview2-status`
reports that the runtime is absent; a compile does not qualify installation.
`InstalledLocalService` discovers the existing current-user Windows uninstall
record, named `AmplifierUnified-<identity>` and owned by `windows_consumer_shell`.
It accepts that owner's exact product name and InstallLocation, then calls only
the bound `<root>/bin/amplifier-unified.exe`. `--consumer-setup-observe`
validates the private payload, service registration and authenticated health. Its
root/launcher, home and HTTPS origin must match the saved binding on later reads.
No path from a web server or companion observation becomes an executable.

After initializing a new local WebView2 view, the client asks that same installed
command for `--data-dir <bound home> open --native-json --next <relative destination>`
through redirected child pipes. The existing host owner supplies one browser-entry
grant after its private-leaf, same-account and running-instance checks. The native
client requires exit 0 and exactly one JSON object of at most 4 KiB, schema 1, with
the exact saved HTTPS loopback origin and `/login#ticket=<grant>`. The relative
destination retains its path, query and fragment through the host's existing
validated next-page behavior; a numeric transport address is never rewritten into
the saved browser origin by the client.

The entry is navigated once in its intended view and is never saved as Destination,
in preferences, in activation messages, or in errors/logs. The ordinary login page
removes the fragment and redeems the grant into its own secure session cookie;
first-use password setup remains the host's normal optional page. Navigation and
external-browser handlers refuse other ticket-bearing URLs. Entry failures have
no automatic retry; the 120-second child wait neither kills the command nor uses
a late reply. Existing views, including ordinary warm reopening and switching back,
keep their current page and draft and issue no entry. Remote registrations retain
their normal sign-in and cannot acquire local authority from a loopback address.

In this separate preview, Use this PC asks once before saving the local binding
in the existing Preferences registry. Only that binding permits normal `service
start --json`, `service stop --json` and `service restart --json` calls, with argument arrays and no shell.
Opening an existing workspace does not rescan the installation or reload the page.
Quit confirms before stopping a running service because the current observation
does not report active work. Close never stops it; remote registrations never
claim ownership even on loopback. Existing scheduled sign-in choices are not
rewritten. Setup uses `--register-installation` with its exact existing Apps-list key.
The key only selects a record: the app rechecks the installed owner before saving it. An already
running app accepts this through its existing per-user/session pipe and confirms
only after saving. Repeated setup preserves the selected computer, name,
credentials and pending start/stop/restart intent. Registration opens no workspace or
service; a separate ordinary launch may do so. `--background` observes status and
shows the tray without starting a deliberately stopped service. The installed
owner can use `--background-installation` with its exact key to combine that
registration and passive startup in one process. Sign-in policy
remains with the installed service owner; no second task or startup list is used.

A pending start/stop/restart is saved before invocation and retained when completion is
uncertain. Passive checks, background startup, app-only restart restoration, Settings entry
and tray Retry / Reconnect observe the exact owner's state rather than replaying it.
Confirmed command completion plus authenticated ready health settles Start/Restart;
confirmed completion plus the canonical stopped state settles Stop. A refusal before
process creation clears only that unissued intent. An issued command is awaited until
its process exits, with no caller timeout releasing the active operation. Bounded
read-only requests never kill the service or launcher tree. This is client correlation, not a second
service controller, updater or task registration owner. Actual installed-service
and signed consumer qualification remain separate from simulated lifecycle tests.
If service state cannot be confirmed, Quit offers an explicit app-only exit with
the remaining service outcome stated. It retains the pending intent and checks it
on the next launch; closing the client never manufactures a successful service stop.

Current authenticated health or canonical stopped state governs new explicit
actions, host editors and tray status. A saved unknown outcome does not prove that
a command is still active and cannot fence a healthy service. A new explicit action
retains the previous unknown as one bounded `LastUnconfirmedAction` fact in the same
preferences; it does not call that earlier action successful. Explicitly opening or
reopening Amplifier for the bound local computer, or choosing Retry / Start Amplifier
on a failed startup panel, is a new explicit Start action when the installed owner
confirms the service is canonically stopped; it starts the service through the same
owner and retains any prior unconfirmed action in `LastUnconfirmedAction`. Reopening
Amplifier while a failed local startup window is open brings that window forward and
retries its local startup; stalled startups, remote failures and already-loaded
workspaces are not retried on reactivation. No second command, task or recovery journal is created.
Tray opening and native Settings request bounded read-only status rather than
starting a polling worker. Concurrent passive checks, Offline Settings Reconnect,
and opening the bound local computer coalesce onto an in-flight passive status
check (without relaxing the exclusive fence on an active Start/Stop/Restart
command). If a passive check fails or leaves status unavailable, opening performs
one fresh bounded observation and surfaces an actionable modeless recovery dialog
(**Retry / Reconnect** / **Open Settings** / **Close**). The tray also offers
an observe-only **Retry / Reconnect** action that re-probes current readiness,
reconnects an existing Offline Settings window when permitted, or brings forward
a healthy workspace without reloading its document or auto-starting a stopped
service. Optional cooperative idle-refresh on binary/host generation drift is
deferred to a follow-up so any future idle relaunch integrates with the existing
host-coordinated `FinishNative` / `NativeUpdatePipe` handoff rather than adding a
second restart path.

Settings uses the six shared groups and ordinary `?settings` host destinations
through the existing URL-only LaunchQueue, never another editor window or reload.
The originating workspace supplies a captured computer; changing the preferred
computer cannot retarget that link. The shared client's draft guard decides when
navigation takes effect; only a current mounted-group report selects native
content. Windows supplies a separate, document-bound `amplifierSettings`
adapter. The shared client renders desktop and host controls together. Offline
the same window serves the shared client’s native-settings page from a dedicated
WebView2 virtual host. The Windows build checks out the pinned public web client, runs its
locked npm and branding preparation, then copies only the shared HTML, script
and stylesheet after verifying their hashes. There is no host request or second editable copy of host state.

Only the active top-level document at the captured origin and path can exchange
Settings messages. A document identifier correlates replies. Every action also
requires a current snapshot revision, registration, mounted group and explicit
supported operation. Only a matching installed computer or the local no-host
surface may maintain this PC. Native dialogs own address editing and pairing.
Neither browser credentials, address values nor pairing codes enter the adapter.
Navigation, computer switches and renderer loss invalidate the current binding.
Settings entry performs no service start. Native confirmation dialogs remain
owned by the containing window. The web view stays at the content origin so
validated drag coordinates keep their existing meaning. Version 3 of the
presentation adapter reports `localMaintenance` only while the exact local
registration/address/host and mounted Updates controls match. The shared client
then moves the service summary to Details and omits duplicate primary controls.
It retains actionable problems, restart/work choices and channel policy. Other
groups, remote workspaces and offline native Settings do not claim that flag.
The layout message fields remain version 2's; this adds no browser command.
Local appearance and connection controls remain usable while the service is
stopped or unavailable. General shows local service controls and the running native assembly version. The matching local workspace presents one installation Check/Update; the
named computer retains its channel and automatic-update editors. Remote
workspaces keep their own web update controls beside clearly local PC controls. The Windows CLI does not implement Repair: the native control
opens the maintained Windows Setup guide, explicitly for this PC.

For app updates, the installed stable command reads authenticated `service status
--json` for the exact saved data folder. Its current maintenance projection supplies
the service version, channel, native version comparison and native-operation state.
One coalesced reader observes while Updates & repair is visible or an accepted
Update action is awaiting its result; repeated rendering
does no filesystem work, setup inventory or network update check. A slow original
read stays owned until exit rather than spawning overlapping status children.
Neither a saved version nor command acceptance means an update check completed.

The explicit Check and Update controls save one request ID/action in the existing
local-installation Preferences record before invoking `update --check` or `update`,
with `--json --request-id` and the exact data folder. The installed update owner
carries the service, components and desktop through that one request. Desktop
preparation waits for its captured service and launcher, not unrelated component
work, and does not add a desktop to a service-only installation. Canonical
rejection/unavailability receipts may return exit 1 and remain distinct from a lost
reply. A matching host projection takes over correlation. After a lost reply or app
restart, the authenticated owner's current idle eligibility can also retire the
transport-only hold, allowing a new explicit action without completing or replaying
the old request. Active and unknown native operations remain with their owners.
Current check/status fields are observations, never reconstructed completion proof.
There is no new native update
catalog, recipe resolver, command ledger or automatic resubmission.
Changing the selected channel does not invalidate an original outcome or hide the
rest of Settings. A prepared update can finish only on its captured channel.

The accepted Update action keeps its exact installation and request in memory
until the existing reader observes its result. Its matching ready result continues
once through the same reopen path, even if the person leaves Settings. No continuation
is saved or restored at startup. A temporarily unavailable read during service
restart preserves only the already-accepted original intent. A changed installation,
terminal preparation result or failed/cancelled reopen ends that continuation;
it never repeats an issued command. Reopen to finish remains the explicit recovery
action for an already prepared update after a refusal, cancellation or earlier app
process. Both paths revalidate the exact ready operation and launch the installed
`update --finish-native` helper with this app's PID and Windows creation identity.
The running image must be the installed `bin/desktop/Amplifier.exe`. The helper owns
original-stage validation, the parent process handle, replacement, verification and
relaunch. Its private pipes exchange only fixed UTF-8 READY/COMMIT lines, each at most
1024 bytes including LF and bound to operation plus original request digest. No path,
credential, recipe or generic native action is transported over that pipe.

After READY, all retained views prepare the existing restart checkpoint. The final
readiness check, synchronous bounded COMMIT write/flush and app-only shutdown occur
in one dispatcher turn. Before COMMIT any refusal/cancellation resumes every view
and closes the helper's input without replacement. Once emission begins the app
exits even if the pipe result is uncertain, preserving the checkpoint; it never
leaves a committed helper waiting for a later unrelated quit. No helper is killed
or retried. Service Start/Stop/Restart remain separate actions and are not entered
by this app-only update path.

Current Apps-list records display Amplifier; exact older preview records remain
accepted without rewriting them. Both retain the packaged installation's
`bin/amplifier-unified.exe` command and its private receipt checks. A generation's
`Scripts/amplifier.exe`, another executable or a PATH lookup is not a fallback.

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

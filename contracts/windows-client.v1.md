# Windows client promises — v1

Implementation target derived from the approved desktop experience. The shared
DC/CX/CS contracts remain canonical in Unified; this document owns Windows choices.
Source implementation, physical acceptance and published delivery are distinct.

- **WP1: Native interaction.** Tray and optional nonactivating Tempo windows retain
  the previous app's focus during passive interaction. Settings/composer intentionally
  accept input. Accessible names, keyboard paths and reduced-motion behavior apply.
- **WP2: Presentation continuity.** Semantic state is independent of avatar/palette.
  Preserve expansion, scroll, grouping and maximum height across polling and hover.
  The notice viewport stays above its avatar and within the current work area.
  Dismissal is shared through host-owned exact-state receipts, never a read receipt
  or approval. Display preferences remain local.
- **WP3: Independent services.** Each registered origin owns its credential,
  host identity, status, polling and captured command destination. Default global
  attention ordering can optionally group services, sorting within each group.
- **WP4: Deliberate authority.** Browser comparison-code approval issues the existing
  restricted chat credential. Windows protects secrets for the current OS user.
  No session cookies, control or pairing credentials, or machine identifiers enter
  navigation or logs. An explicitly bound local workspace may consume its installed
  owner's one-use browser entry in that view only; the transient grant is never
  saved, logged, forwarded to another browser or replayed after uncertainty.
  Unsupported discovery fails visibly; no implicit full-control fallback. The
  generalized observation capability is required; unsupported hosts remain
  explicitly unsupported without a legacy feed or authority fallback.
- **WP5: Recovery.** Save reply intent before sending. Uncertain commands retain
  their original ID, payload and destination. No automatic resend on startup,
  reconnect, wake or a repeated activation. An unavailable service cannot receive
  another service's command. Forget does not silently discard uncertain messages.
- **WP6: Native workspace.** One registry feeds windows, Settings and Tempo.
  Persistent web sessions are isolated by registration and host binding. Exact
  destinations stay captured; ordinary reopening preserves the existing view and
  draft. Chat activation brings forward the most recently active workspace already
  displaying that registration/account and selects the requested chat without
  reloading. With no match, it opens a window for that computer. A hidden retained
  computer does not retarget another computer's visible window. Settings reuses
  that window and document; Reset keeps its separate destination. The shared client's normal navigation preserves drafts,
  confirms unfinished Settings changes and reports unavailable targets. Switching
  computers, leaving a document or closing a view invalidates its pending chat
  activation; returning does not replay it.
  Switching computers in a window restores each retained view without
  reloading. Explicit new windows are supported. External websites use the default
  browser. A single themed header retains real Windows caption controls, Snap,
  movement, resizing and accessible keyboard navigation. Its compact computer
  menu uses the shared native registry. A bounded presentation adapter may exchange
  current-window geometry and open that native menu; it grants no credentials,
  service control or general native script bridge. Unavailable and older pages
  retain native window controls and menus without a duplicate navigation toolbar.
  Settings has the shared six groups in the current window. Online group
  navigation belongs to the shared client; native “This PC” controls follow only
  its actually mounted Settings group. The presentation bridge carries no setting
  values or actions. A separate document-bound adapter supplies local values and
  fixed actions to the shared Settings UI. It refuses stale changes and never
  gives remote workspaces service or update control over this PC. Offline and no-host Settings keep those same native controls
  and normal Start, Reconnect and Repair available, without starting a service on
  entry or presenting host editing as available. A Settings link captures that
  window's registration and identity rather than following a later preference.
- **WP7: Lifecycle and delivery.** Close leaves the app and managed service running.
  Quit ends the app and only its managed local service, with an active-work choice.
  Remote-only use starts no local host. New local installs start their service at
  sign-in; existing choices are kept. New users have Tempo hidden. Signed delivery
  and updates preserve settings and saved intent. Unsupported lifecycle integration
  and unsigned development builds are labeled honestly.
  The tray shows the installed owner's local service status. Start, Stop and
  Restart use that same owner; an uncertain issued action is retained and never
  automatically replayed. Current verified state permits new explicit actions,
  including explicitly opening or retrying a local workspace when the service is
  canonically stopped; historical uncertainty does not disable a healthy computer. Native version display is the running desktop version,
  not a claim that a desktop update check passed. Repair names this PC and uses
  ordinary Windows Setup while preserving the host's separate update settings.
  An app-only restart leaves that service and its work running. Every retained
  workspace must confirm that its current local state is safe before native windows
  close; refusal or cancellation leaves all windows usable. Reopening restores each
  distinct view in its original registered account and window. Recovery content stays
  browser-owned and never authorizes replay of uncertain input.
  Updates & repair offers one Check and Update for this installation's service,
  components and desktop through the installed owner's current update state.
  The matching local workspace presents those controls once; remote workspaces
  retain their named computer's web controls. Desktop preparation follows the
  exact selected service and launcher without depending on unrelated components.
  Accepted requests are not completed
  updates. Lost replies retain their original identity and never trigger another
  preparation automatically. The accepted action continues once in the current
  app process, retaining its original intent through service-restart read gaps;
  initial command uncertainty, refusal or cancellation requires explicit recovery.
  Final reopening requires the same ready installation operation and every
  retained view; it never stops the service or active work.

Acceptance follows shared DJ1–DJ7 on Windows with exact client/host versions,
synthetic fixtures, real interaction and separately qualified release artifacts.

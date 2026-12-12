# Amplifier on Windows

Amplifier is one application: the native workspace, its tray menu and optional
Tempo share the same registered-computer list. The common product direction lives
in [Amplifier](https://github.com/microsoft/amplifier/tree/main/docs/product).
These Windows choices refine that direction; implementation is not delivery evidence.

Open the host-served web client in WebView2. Each registered computer/account has
its own persistent sign-in session. Existing browser profiles and chat-pairing
tokens are never copied into it. Opening an exact chat brings forward the most
recently active workspace already displaying that computer/account and selects
the chat without reloading. Otherwise it opens a window for that computer.
The shared client keeps drafts and handles unfinished Settings changes through
its normal navigation. Settings opens in the current workspace without reloading
its document; Reset retains its separate destination and New window remains an
explicit choice. Repeated ordinary opens preserve the existing page. External
websites open in the person's default browser.

The shared workspace fills the window, including its themed header. Windows keeps
its real caption controls, resizing, Snap and system menu. One compact computer
menu shares that header with the existing navigation; there is no second native
toolbar. Window commands remain available from native menus and keyboard shortcuts
when a computer is unavailable or its page does not support the integrated header.

One Settings surface groups General, AI & tools, Computers & connections,
Appearance & notifications, Updates & repair, and Privacy & data. Desktop choices
remain usable without a running host. Online, the shared client owns group
navigation and host editors for the current named computer. Matching native
preferences appear in the same groups under “On this PC”; they are never host values.
Offline or before choosing a computer, the same window offers the same six
groups and Start, Reconnect or Repair through their existing owners. Opening
Settings never starts a service. Other windows and drafts are preserved. Tray service
status and Start, Stop and Restart refer only to the explicitly bound local
installation. Repair leads to the ordinary Windows Setup path; a remote computer
never inherits this PC's lifecycle authority.

Windows 11 is the supported desktop target. New users start with Tempo hidden.
Existing preferences remain unchanged. New local installations enable their
managed service at sign-in; remote-only use starts no local service.

Close keeps the app and service running. Quit ends the native app and only its
managed local service, with a meaningful choice if work is active. Remote services
remain independent. Lifecycle operations belong to the installed service owner,
not the browser, chat pairing, a URL, or another controller.

The workspace, installer registration and manual Use this PC connection all use
the existing installer record and normal service commands. Setup can register its
exact completed installation without another confirmation; existing preferences
and uncertain operations are preserved. Background launch observes the service
without starting it. Integrated delivery and actual hardware acceptance remain
unqualified until tested with the selected installer.

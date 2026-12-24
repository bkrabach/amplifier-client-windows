# Release notes

## Unreleased

- Opening or reopening Amplifier on Windows now starts the local service when it is canonically stopped even if an earlier service action had an unconfirmed outcome, retaining the earlier unknown in `LastUnconfirmedAction`.
- Clicking Retry (or Start Amplifier when the service is observed stopped) on the startup failure screen starts the stopped local service directly, and reopening Amplifier onto a failed local startup window retries that startup automatically.

## 0.1.0-preview.5

- Reopening Amplifier brings your current workspace forward and keeps its selected computer and unfinished draft. Your preferred computer is used when opening the first window or a new one.
- New This PC windows use the installed Amplifier service’s normal local sign-in flow. Switching back to an open workspace keeps its page and draft.

This version requires Amplifier service 0.141.27 or later for local workspace sign-in.

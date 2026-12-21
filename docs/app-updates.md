# Optional application updates

heirowInstaller and heirowUpdater use `https://update.socketjack.com/` for SocketJack release delivery. Built-in SocketJack account approval stays at `https://socketjack.com/`. Older signed feed URLs and the API paths used by legacy updaters remain valid. Custom publisher feed origins are unchanged.

When an interactive update check, download, or installation fails, heirowUpdater opens the application's SocketJack download page once and explains the manual installer recovery in the result window. **Open download page** can reopen the page or retry if the browser could not start. FruityLoopsCollab opens its Downloads tab; other applications use their signed package's SocketJack homepage. Browser recovery never includes updater credentials or URL query values. Cancelled and headless operations do not open a browser. The updater continues to require a signed incremental package matching the installed version for file updates.

Every app installer is standalone. Selecting its optional updates feature creates
a small `heirowUpdater.json` in the app's root and provisions the runtime once in
a scope-wide, content-addressed `.updater-runtime` directory. Matching applications
reuse the same immutable executable. The profile binds its version, SHA256 and
size; the bootstrap derives its location and verifies its bytes. The installer
provisions it automatically, without a separate authoring-tool installation.
Leaving the feature off creates no application profile or reference. Existing
signed profiles with no shared binding retain their legacy app-local behavior.

At startup call `SocketJack.HeirowUpdaterBootstrap.StartAfterExit()` from the
dependency-free C# or VB template in `templates/bootstrap`. The SDK equivalent is
`ApplicationUpdater.StartAfterExit(configurationPath)`. Installer-authored main
shortcuts use the resolved shared executable with `launch --config <profile> -- <app arguments>`.
The launcher opens the app once; a direct bootstrap and launcher can coexist.
Each native prompt runs as a short-lived trusted UI process; the single lifecycle
owner remains active between manual checks.

One companion owns each canonical app root. It binds the exact app PID and UTC
creation time and waits until all instances of that app executable have exited.
It then checks the publisher's feed through SocketJack. A newer release opens a
native Project-Z prompt with **Update now** and **Postpone 24 hours**. Closing the
prompt postpones. A postponed choice is stored per user and app root; it never
permits automatic installation. Reopening an app during a prompt or download
defers file replacement until all instances close again.

New native packages select `updateMode: "files"`. The companion downloads a
compressed `.hupd` transition containing changed files and signed old/new
metadata. It verifies the installed base, publisher, versions, roots and payload,
then runs the already trusted shared runtime as a helper. It waits for the exact
watcher and all application dependencies before applying files. It reconstructs
the full repair cache locally without downloading a Setup executable. Existing
opaque MSI/executable adapters retain their legacy delivery protocol until
migrated. Machine updates request UAC after the user chooses to update. Legacy
scheduler `enable --apply` remains an explicit separate opt-in. See
[incremental updates](incremental-updates.md) for format and crash recovery.
Re-enabling a schedule with `enable --config <schedule.json>` keeps the saved
settings and registers the updater running that command.

Repair, uninstall, and updates-feature removal signal a root-specific maintenance
event. The companion closes its prompt or cancels its wait without terminating
the app or host. A staged helper retains that signal during startup and checks
the installed receipt inside the installation lock, so maintenance cannot leave
a waiting updater that later recreates a removed app. `heirowUpdater.exe stop
--config heirowUpdater.json` requests the same polite stop.

## App and plugin integration

The template methods are optional and never throw into the app:

```csharp
SocketJack.HeirowUpdaterBootstrap.StartAfterExit();
SocketJack.HeirowUpdaterBootstrap.CheckForUpdates();
```

For a protected SocketJack feed, pass the active app session in memory:

```csharp
SocketJack.HeirowUpdaterBootstrap.StartAfterExit(
    SocketJack.HeirowUpdaterBootstrap.CaptureSession(bearerToken: currentSessionToken),
    applicationDirectory);
```

Capture the immutable snapshot before queueing background work. Capture from the
active in-memory account, then pass that snapshot to `StartAfterExit` or
`CheckForUpdates`. On login changes, capture and submit a replacement; capture
with both credentials empty to explicitly clear an old login. A stale queued
snapshot cannot replace a newer account snapshot. The running owner accepts
replacements through an authenticated same-user local pipe with exact process
identity and replay checks.

The optional `sessionCookie` argument accepts a complete Cookie header value.
Credentials are set only on the child process's `HEIROWUPDATER_TOKEN` or
`HEIROWUPDATER_COOKIE` environment entries. They are never placed in command-line
arguments, profiles, global environment variables or desktop preferences.
Profiles name the corresponding environment variables and exact credential
origin. The transport sends credentials only to that origin.

If a protected request returns HTTP 401, the companion can retry with a newer
session supplied by the application. If none is available, manual checks direct
the user back to the application and unattended checks record their status
without opening a dialog. HTTP 403 remains an access or entitlement error.

Plugins pass their known installation root through `appRoot`. The exact supplied
host PID and creation time remain bound, and the updater also waits for all
instances of that canonical host executable. A host path grants no execution or
update authority; it adds a wait condition. This prevents replacing plugin files
while an FL Studio host still has them loaded.
When a plugin joins an already running standalone app's watcher, it registers
the host's verified identity with that app root. The existing owner and its
trusted update helper include that host and all its instances in their waits.

## Manual checks

Apps that own their update status UI should use the code-only `SocketJackVersionCatalogClient.CheckAsync` operation described in [the SDK guide](sdk.md#version-checks-without-installer-executables). Set an immediate busy indicator, supply the actual installed version and current in-memory account session, then show the returned `Current`, `UpdateAvailable` or `Ahead` result. This small catalog request does not require or launch an updater/installer executable, and it does not download an installation payload. Account or network errors stay visible as failures. Starting an actual update remains a separate explicit action.

`CheckForUpdates()` starts a check immediately with native progress and a visible
result. A current application reports that it is up to date; a newer release
offers **Update now** and **Postpone 24 hours**. Check failures remain visible so
the user can retry. An existing watcher accepts the request so there is one
long-running companion per app root.

When the app is still running, choosing **Update now** prepares the update, then
offers **Close apps and continue** or **Cancel update** before replacing files.
Normal close requests preserve an application's own save prompts. A kept-open
app returns to retry/cancel. Dismissing a current-version result keeps the
application running and preserves its later automatic check after exit.

On Windows, an explicit single-application update uses a small progress
window. A successful update can reopen the application in the original
user session. The updater checks the installed product, version, publisher
and executable before launching. Canceling, a failed install or a pending
Windows restart keeps the updater from launching the application. Scheduled
and bulk updates do not open applications.

The Project-Z diagnostics observer exits when its last client closes. Windows
updates allow a short interval for that shutdown. When another app still uses
the observer, an update can leave its executable in place if both signed
releases, the installation receipt and the file on disk agree. If the observer
needs replacement, save your work and close the remaining Project-Z apps.
The installer never force-stops the shared observer. Reopening the updated
app starts or reconnects to diagnostics in the user's session.

An app that prepares a signed website package can use the existing
`--prepared-package`, `--launch`, `--wait-pid` and `--wait-start` handoff.
The verified setup checks the existing installation and preserves its
location, scope and features. It shows progress directly and asks separately
for any required license acceptance or Windows permission. Fresh installs
still use setup.

To keep a working session open until setup is ready, the app can create a
new manual-reset event named `Local\HeirowInstaller.Prepared.` followed by
32 random lowercase hex digits. Pass the name only in the child environment
as `HEIROWINSTALLER_PREPARED_READY`. Wait for the event while monitoring
the setup process. Exit normally only when signaled and safe to close.
The event is a readiness notification. It does not authorize installation
or replace checks on the signed package and the running application.

### File updates approved in an application

Windows shared companions from 2026.12.20.4 support a desktop app that has already
shown the available version and obtained the user's approval. This is limited to
registered, signed installations using the hfiles1 protocol. The installed entry
point starts its verified shared companion with `install-from-app`, the installed
profile, the expected version and the target manifest SHA-256. Use the SDK's
one-shot UpdaterOwnerHandshake with the product, install directory, state root,
scope, target manifest hash and selected version as the stage identity.
Application credentials stay in the child environment.

The companion checks the live feed against that exact selection and owns the
compact download and installation progress window. It rejects other affected
processes before requesting elevation. Only after the helper acknowledges the
handoff does the companion acknowledge the app's pipe. Recheck for unsaved or
active work at that point and exit normally when safe. The helper waits up to
45 seconds for that exact process. It never closes the host on its behalf.
Shared diagnostics images under a component root can remain open only when
the signed destinations and ownership also agree across both versions.

Existing integrations can also use the read-only JSON command below when a companion executable is available:

```text
heirowUpdater.exe check-for-updates --config heirowUpdater.json --json --no-prompt
```

It returns `status` (`current` or `available`), `productId`, `name`,
`currentVersion`, `latestVersion`, `available` and `deferredUntilExit`. Errors
return a nonzero exit code. This command never installs an update.

The generated profile includes `formatVersion`, `productId`, `name`,
`currentVersion`, `feedUrl`, absolute `installDirectory` and `stateRoot`, `scope`,
`publisherKeySha256`, selected `features`, relative `entryPoint`, `mode`,
`credentialOrigin` and optional cookie/token environment-variable names.
Production feeds and credential origins use HTTPS. Explicit isolated validation
can use loopback HTTP. An installed publisher pin is required for the optional
lifecycle feature. Shared profiles also contain `sharedRuntime` and new native
profiles select `updateMode: "files"`; neither field contains credentials.

`scripts/Test-AppUpdateLifecycle.ps1` runs the supplied self-contained companion
with generated signed fixtures. It compiles the public app bootstrap, protects
the loopback feed with an ephemeral child-process token, drives the actual
native prompt, and checks feature-off startup, all-instance waiting, persisted
Postpone, manual Update now, reopening, per-app isolation and trusted-helper
installation without a global installer payload.
It also checks external-host identity, repeated manual requests, and real repair
and uninstall while a companion is waiting for an external host.

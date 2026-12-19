# ezvpn-windows — notes for Claude

Native Windows GUI (WinUI 3, .NET) for the `ezvpn` VPN. Sibling of `ezvpn-apple`.
The Rust core + C FFI live in the `../ezvpn` repo (`src/ffi_windows.rs`,
`windows/ezvpn.h`, `build-windows.ps1`, `docs/Windows-App.md`).

## Key facts

- Strict no backward compatibility (0.0.x) or legacy code paths
- The transport is iroh (Rust-only) — never reimplement the protocol in .NET.
  `ezvpn.dll` is P/Invoked (`ezvpn_start` / `ezvpn_status` /
  `ezvpn_conn_path` / `ezvpn_stop`) by the **tunnel service**, not the app.
  State changes come from `ezvpn_start`'s `on_event` callback (`CONNECTED`,
  `RECONNECTING`, final `ENDED` — the core stopped trying, shown as "Stopped"
  with the reason); it runs on a library thread and is only queued for the app.
  `ezvpn_status` is polled every second (by the app, through the service) for
  the live details (uptime, the retry countdown); `ezvpn_conn_path` (paths +
  custom-relay `/healthz`) runs only on demand from the "Connection path…"
  dialog, as on Apple and Android — never poll it.
- Two processes, the split every mainstream Windows VPN client uses:
  `Ezvpn.Service.exe` (`src\Ezvpn.Service`, Windows service `EzvpnService`,
  LocalSystem, auto-start, registered by the MSI) runs the tunnel in-process;
  `Ezvpn.App.exe` is **unelevated** (`asInvoker` — never put
  `requireAdministrator` back) and drives it over the named pipe
  `ProtectedPrefix\Administrators\ezvpn\service`. Both ship in one directory
  (`Ezvpn.App` has a `ProjectReference` to the service project, which is what
  puts the service in the app's build and publish output); `wintun.dll` must be
  beside `ezvpn.dll` there. The app still loads `ezvpn.dll` itself for the
  unprivileged calls (key generation, protocol version).
- The pipe protocol is line-delimited JSON, both ends in `Ezvpn.Core\Ipc`
  (`ServiceConnection` = service side, `ServiceTunnel` = app side,
  `IpcMessage` documents the messages), so it is unit-tested end to end with a
  fake core. **One connection carries one tunnel, and the service stops the
  tunnel when the connection closes** — Quit, a crash, a sign-out and a service
  stop all disconnect; there is no reattaching to a running tunnel. The service
  allows one tunnel at a time (`TunnelGate`).
- Security rules for the service, which any interactive user can reach: the
  pipe ACL (`ServicePipeEndpoint.CreateSecurity`) grants interactive users
  read/write but **not** create-instance (never grant generic write on the
  pipe: it includes creating a server instance); everything a client sends is
  untrusted (bounded lines, bounded queues, at most 16 connections, and a
  connection with no tunnel and no start under way is hung up on after 10 s);
  the config goes to the core unchanged, and nothing in the protocol may ever
  name a program or file for the service to run or write.
  The service's data is `%ProgramData%\ezvpn-service` (`ServiceDataDirectory`:
  SYSTEM/Administrators write, users read), which it creates itself and points
  the core's lock files at (`EZVPN_RUNTIME_DIR`). A folder of that name that
  a user made first is taken over at start (owner and access of the folder
  itself, set on a handle that follows no link — never by name, never its
  contents), as Tailscale and Mullvad do; a link, or one the system is denied
  access to, stops the service from starting. It never touches `%ProgramData%\ezvpn`, which is the
  `ezvpn` CLI's (its config and keys) — the app and the CLI share nothing.
  The app in turn gives every request a deadline (`ServiceTunnel`), so a
  service that stops answering can't hold a connect, a disconnect or the exit
  for ever, and a start the user gave up on (Cancel, another profile, Quit) is
  cancelled by closing its connection: the service stops what it had begun,
  and the next start waits its turn there (`TunnelGate`, up to 30 s).
- The app is installed, not portable: the MSI is the only supported way to get
  it, and it installs to `%ProgramFiles%\ezvpn` only — no folder page, and the
  directory's Id (`InstallFolder`) is deliberately not an upper-case public
  property, so `msiexec` can't move it — because the service runs from there
  as LocalSystem. A copy the MSI didn't install (a dev build, the publish
  output) installs the service with `Ezvpn.Service.exe install` — the app's
  "Set up service" button runs it elevated — which **copies** the build to
  `%ProgramFiles%\ezvpn-service` and registers the service from the copy,
  never from the folder it was run in (a user may be able to write there); the
  service already installed keeps running until the copy is complete and is
  put back if the new one doesn't start. The app flags a service of another
  version (it can't tell a rebuild of the same version: run the install from
  an administrator terminal). `Ezvpn.Service.exe run` serves from a console
  instead.
- `ServiceLog` (in the service) points the process's stderr (where
  `ezvpn_init_logging` writes) at a pipe and copies each line into
  `%ProgramData%\ezvpn-service\ezvpn.log`, stamped to the millisecond on arrival,
  beside the service's own connect/stop timings. Read it first when a connect
  is slow. The app itself keeps no log beyond
  `%LOCALAPPDATA%\ezvpn\startup-error.log`.
- `Ezvpn.Core` is `net10.0` and pure (unit-tested). `Ezvpn.App` is
  `net10.0-windows…` WinUI 3, needs a RID to build (defaults to `win-x64`);
  `Ezvpn.Service` is a `net10.0-windows` console exe with the same default RID.
- Build the whole solution with `dotnet build ezvpn-windows.slnx` (no `-r` — the
  app has a default RID; passing `-r` to a *solution* is rejected by the SDK).
- Native DLLs are runtime-only, so the app compiles/tests without them. They are
  copied into output for running/packaging (from `native/`, or from
  `..\ezvpn\dist\windows` when `EZVPN_LOCAL_DLL=1`).
- **To check a change on Windows, run `pwsh ci/windows/remote.ps1`.** From the
  macOS dev box (where none of this builds) it ships the *working tree* —
  uncommitted changes included — to the Hyper-V VM (`windows-ci-build`, shared
  with `../wrustic`) and runs build, test, publish and the MSI there.
  `remote.ps1 doctor` reports the VM's toolchain, `remote.ps1 provision`
  (re)installs it. See `docs/windows-vm-ci.md`.
- Do **not** reach for `.github/workflows/windows-ci.yml` to find out whether
  something works: it needs a commit, a push and a manual dispatch, and it is
  slow even warm, because a GitHub runner starts with a cold NuGet cache every
  time.
  `ci\windows\ci.ps1` is the same steps on the VM, with a NuGet cache
  that stays there between runs;
  when the two disagree, the workflow is right and `ci.ps1` is stale.

## Conventions

- The `ezvpn_start` config JSON shape is defined in `../ezvpn/windows/ezvpn.h`;
  `EzvpnConfig.Build` produces it. Keep them in sync.
- `ClientStatus` mirrors the Rust `ClientStatus` (snake_case) from
  `../ezvpn/src/control.rs`.
- Authentication is mutual, with **ML-DSA-87 keypairs**, not a pre-shared token:
  the config's `auth_key` is the client's `mldsa87-sec:…` secret, and its
  public key ID (`mldsa87-id:…`, the public key's SHA-384 and a checksum, 81
  bytes, so the FFI key buffers are 1 KiB; the UI shows it beside a copy
  button as the "Public key ID") goes in the server's `authorized_clients` file.
  Keys are generated and parsed only through the FFI
  (`ezvpn_generate_client_key` / `ezvpn_client_public_key_id`, wrapped by
  `Core/Interop/AuthKey`) — never reimplement the key format in .NET.
- Each profile pins the server key's fingerprint (`TunnelProfile.ServerFingerprint`,
  `SHA384:` + 64 base64url chars, non-secret, in the profile JSON), passed as the
  config's required `server_fingerprint`. `ServerKeyFingerprint.IsValid` is an
  exact check of the core's format: the editor refuses to save without one, and
  a saved profile lacking one (`TunnelViewModel.LacksServerFingerprint`) loads
  but can't connect from any entry point (detail pane, tray, `ConnectAsync`, and
  `EzvpnConfig.Build` throws) until it is edited.
- Like the Apple and Android apps, the app keeps one shared list of **named**
  keys (`AuthKeyStore`) that profiles reference by id (`TunnelProfile.AuthKeyId`);
  saving a profile copies that key's secret into the profile's own credential,
  which is what `ezvpn_start` is handed. So a key deleted from the list doesn't
  break profiles already saved with it.
- All secrets live in Windows Credential Manager (`SecretStore`), never in the
  profile JSON: `ezvpn-profile-key:<profileId>` (the profile's auth key),
  `ezvpn-relay:<profileId>` (the optional relay token) and `ezvpn-key:<keyId>`
  (one record per named key — one credential each, because a credential blob caps
  out at 2560 bytes).
- For end-to-end and QA runs set `EZVPN_KEYCHAIN=mock` (`KeychainMode`): the same
  targets live in memory (`SecretStore.UseMemory` swaps the `ISecretBackend` from
  `CredentialManager` to Core's `MemorySecretBackend`, so Credential Manager is
  never called) and profiles go to `%LOCALAPPDATA%\ezvpn\mock-profiles`, emptied
  at every start, so the machine's credentials and profiles are never touched.
  (Real profiles are in `%LOCALAPPDATA%\ezvpn\profiles`: per user, like the
  secrets.) The mock is the app's alone; the tunnel still runs in the service.
  Any value other than `mock` is a fatal startup error. See the README.
- Tests run against that same mock: `MemorySecretBackend` under the real
  `CredentialAuthKeyStore` record format (both in `Ezvpn.Core`). Don't write a
  separate fake store; wrap the mock when a test needs a failing call.
- Installer uses **WiX v5** (v6/v7 require accepting the paid OSMF EULA). The MSI
  is unsigned by design; code signing and MSIX/Store packaging are out of scope.
  It registers the service from a hand-authored component (`ServiceInstall` /
  `ServiceControl` need the executable as the component's key path), which is
  why `Ezvpn.Service.exe` is excluded from the `Files` harvest; the service
  name there must match `ServicePipe.ServiceName`.
- Use classic `[DllImport]` (not `[LibraryImport]`) for the `advapi32`
  Credential Manager calls — the `CREDENTIAL` struct isn't source-gen
  marshallable.
- Icons: `assets\icon.svg` (the shield/keyhole glyph, shared with ezvpn-apple) is
  the source of truth. `scripts\render-icons.ps1` renders it to the committed
  `src\Ezvpn.App\Assets\ezvpn.ico` (teal, multi-size) plus a gray
  `ezvpn-gray.ico` and an amber `ezvpn-standby.ico` (pause bars in place of the
  keyhole, ezvpn-apple's standby glyph) via GDI+ — re-run it (needs Windows
  PowerShell 5.1) only when the SVG or a variant changes; CI just uses the
  committed `.ico`s. The teal `ezvpn.ico` is the `.exe` icon
  (`<ApplicationIcon>`) and the title-bar icon (`AppWindow.SetIcon`); the tray
  shows `ezvpn-gray.ico` until the tunnel is connected, then the teal one, or
  the amber one while it stands by.
- **Back on at sign-in.** The profile that connected last is remembered
  (`Ezvpn.Core.ResumeState`, `%LOCALAPPDATA%\ezvpn\resume`; in memory for a
  mock run) once its status first shows Connected (`ezvpn_start` returns
  before that), until the user disconnects it, deletes it or picks another
  profile; a Quit, a sign-out or a shutdown leaves it. The MSI's `HKLM\…\Run` value starts the app at every
  user's sign-in with `--at-sign-in` (`App.AtSignInArgument`): it exits at
  once with nothing remembered, else opens to the tray and connects it, trying
  again every 10 s for 5 minutes while the start fails (no network yet, the
  service not up); between tries it stays Connecting, so Disconnect ends
  them. Every launch resumes the same way. The app is one instance
  per user (`Local\ezvpn-app` mutex; a mock run has its own): a second launch
  shows the first one's window through the `Local\ezvpn-app-show` event and
  exits.
- The system tray (`Services\TrayIcon.cs`) is hand-rolled on `Shell_NotifyIcon`
  (WinUI 3 has no tray API): it subclasses the window's WndProc for callbacks and
  uses a native `TrackPopupMenuEx` menu. Closing the window hides to the tray;
  only the tray's Quit exits the process. `SetState` swaps between the teal
  (connected), amber (standby) and gray (not-connected) icons and `SetTooltip`
  names the state; `MainWindow` drives both from `TunnelsManager.Current` (the tunnel that
  is up or still in setup). The menu lists every profile (picking one connects
  it); Disconnect acts on `Current`, never on the window's selection.
- User guides live on the website, not in this repo:
  <https://flexaccess.dev/ezvpn/windows> (source:
  `../flexaccess.dev/src/guides/ezvpn/windows.tsx`; the README's "Using the
  app" links to it). After a user-facing change (UI labels, settings,
  behavior), check whether that guide needs updating. Development docs
  (building, CI, the installer, releases, the mock keychain) stay here.

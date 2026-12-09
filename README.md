# ezvpn-windows

A native Windows GUI for [`ezvpn`](https://github.com/flexaccessdev/ezvpn), the
IP-over-QUIC VPN. This is the Windows sibling of
[`ezvpn-apple`](https://github.com/flexaccessdev/ezvpn-apple): a **WinUI 3** app
that drives the `ezvpn` Rust core through its C FFI (`ezvpn.dll`), P/Invoked
from .NET.

Connections are post-quantum resistant, as with every ezvpn client: an
ML-KEM-1024 key exchange protects the traffic end to end, and the app and the
server authenticate each other with ML-DSA-87 keys
([what post-quantum covers](https://flexaccess.dev/post-quantum)).

The app is distributed as an unsigned MSI for x64 Windows; ARM64 packaging is
currently out of scope.

## Install

Download the unsigned x64 `ezvpn.msi` from the
[latest release](https://github.com/flexaccessdev/ezvpn-windows/releases/latest)
and run it (SmartScreen: *More info* → *Run anyway*); it bundles `wintun.dll`.
Installing asks for administrator approval once, to register the tunnel
service. After that the app starts like any other, with no UAC prompt.
See [the user guide](https://flexaccess.dev/ezvpn/windows#install).

## How it works

The app reuses the Rust core for the VPN protocol and its
[iroh](https://github.com/n0-computer/iroh) transport instead of reimplementing
them in managed code. Unlike the Apple app (whose Network Extension is handed a
`utun` fd), the Windows FFI wraps the desktop `VpnClient`, which creates the
**wintun** adapter and installs routes itself, and that takes Administrator.

The app is split the way the mainstream Windows VPN clients are (Tailscale,
OpenVPN, Mullvad, WireGuard): a small **service** holds the privilege, and the
GUI runs as the user who started it.

- **`Ezvpn.Service.exe`** is a Windows service (`EzvpnService`, LocalSystem,
  started at boot). It hosts `ezvpn.dll` and runs the tunnel. The MSI registers
  it; nothing else in the product is elevated.
- **`Ezvpn.App.exe`** is the WinUI 3 app, unelevated (`asInvoker`). It keeps the
  profiles and the keys, and asks the service to start and stop a tunnel over a
  named pipe (`\\.\pipe\ProtectedPrefix\Administrators\ezvpn\service`).
- `wintun.dll` (from [wintun.net](https://www.wintun.net/)) must sit next to
  `ezvpn.dll`. The MSI bundles both, in the one directory the two executables
  share.

```
Ezvpn.App (WinUI 3, as the user)          Ezvpn.Service (LocalSystem)
  profiles + keys ── start(config) ──▶      ezvpn_start(json, on_event) ──▶ ezvpn.dll ──▶ iroh + wintun + routes
  state changes   ◀── events ──────────     on_event(CONNECTED | RECONNECTING | ENDED)
  poll (1 s)      ── status ───────────▶    ezvpn_status()      (uptime, retry countdown)
  on demand       ── conn_path ────────▶    ezvpn_conn_path()   ("Connection path…")
  disconnect/quit ── stop / pipe closes ▶   ezvpn_stop()
```

See `docs/Windows-App.md` in the `ezvpn` repo for the FFI contract.

### What the service will do, and for whom

- **Who can connect.** Any user signed in at the PC or over Remote Desktop,
  administrator or not: the pipe grants interactive users read and write, and
  nothing over the network. Like Windows' own VPN settings, connecting a VPN is
  not an administrator's task. A user can therefore route this PC's traffic
  through a server of their choosing; what they cannot do is make the service
  run a program or write a file, because the config it accepts (the
  `ezvpn_start` JSON) has no such field.
- **Whose tunnel it is.** A connection to the service carries one tunnel, and
  the service stops the tunnel when that connection closes. So the tunnel
  lasts exactly as long as the app that started it: Quit disconnects, and so
  do a crash, a sign-out, or stopping the service. One tunnel runs at a time;
  a second session is told the first has it.
- **Secrets.** They stay in the user's Credential Manager. The app sends the
  profile's key to the service when it connects, and the service keeps it only
  in memory.
- **The pipe's name** is under `ProtectedPrefix\Administrators`, where Windows
  lets only administrators and services create a pipe, so an unprivileged
  program cannot pose as the service to collect keys.
- **Where the service runs from.** As LocalSystem it must run from a path only
  administrators can change, every folder of it. So the MSI installs to
  `%ProgramFiles%\ezvpn` and nowhere else: its wizard has no folder page, and
  no property on the `msiexec` command line moves it.
- **What the service writes.** Only its own `%ProgramData%\ezvpn-service` (the
  log, and the core's lock files), which it creates for SYSTEM and
  Administrators to write and users to read. A folder of that name that is
  already there without that access (any user can make one under
  `%ProgramData%`) is taken over when the service starts, as other VPN
  services do with theirs, so nobody can keep the service from starting by
  making it first; the service says so in its log, leaves what was inside as
  it was, and only ever opens its own file names there. It refuses to start
  only if the folder is a link, or its maker denied the system access to it.
  It never touches `%ProgramData%\ezvpn`, where the `ezvpn` command-line client
  keeps its configuration and keys.
- **An app that goes quiet.** The service serves at most 16 connections, and
  hangs up on one that has had no tunnel, and no start under way, for 10
  seconds.

### A copy the MSI didn't install

The MSI is how the app is installed; it is not a portable app. A development
build (or the publish output run in place) has no service registered, so the
app shows *The ezvpn service isn't running* with a **Set up service** button.
That runs `Ezvpn.Service.exe install` elevated (one UAC prompt), which copies
the build to `%ProgramFiles%\ezvpn-service`, registers the service from that
copy and starts it: the service never runs from the folder the build is in,
which its user may be able to write to. The copy is complete before the
service that is already installed is stopped, and that one is put back and
started if the new one doesn't start. A rebuilt copy has to be set up again to
replace the service. The app offers the button only when the service isn't
running or is another version, which a rebuild of the same version is not: for
that, run the install from a terminal:

```powershell
# In an administrator terminal, in the app's directory
.\Ezvpn.Service.exe install      # copy to Program Files\ezvpn-service, register EzvpnService, start it
.\Ezvpn.Service.exe uninstall    # stop and remove the service and that copy
.\Ezvpn.Service.exe run          # or serve from this console, without registering
```

## Layout

| Project | What |
|---|---|
| `src/Ezvpn.Core` | Pure model + config JSON builder + validation + status DTOs + the `ezvpn.dll` P/Invoke wrapper (`EzvpnSession`) + both ends of the app/service pipe protocol (`Ipc\`). No WinUI; unit-tested. |
| `src/Ezvpn.App` | The WinUI 3 app, unelevated: profile list/detail/edit, the auth-key manager, connect/disconnect through the service, live status polling. Stores profiles under `%LOCALAPPDATA%\ezvpn\profiles` and every secret in Windows Credential Manager. |
| `src/Ezvpn.Service` | The tunnel service (`Ezvpn.Service.exe`, LocalSystem): hosts `ezvpn.dll`, serves the app over the named pipe, writes the log. `Ezvpn.App` references it, so it is built and published into the app's directory. |
| `tests/Ezvpn.Core.Tests` | xUnit tests for the pure logic. |
| `installer/` | WiX v5 MSI that bundles the published app + service + `ezvpn.dll` + `wintun.dll`, and registers the service. |

## Build & run (local)

Prerequisites: .NET 10 SDK.

The app **compiles and tests without any native DLLs** (P/Invoke resolves them at
runtime), but it **refuses to start** unless both `ezvpn.dll` and `wintun.dll` are
in the build output beside the exe. On launch it checks for them and, if either
is missing, shows an *"ezvpn cannot start"* dialog naming what's absent and where
it looked, then exits — rather than crashing with no window (missing `ezvpn.dll`)
or failing only later at connect time (missing `wintun.dll`). The service makes
the same check when it starts, and logs what is missing.

### 1. Native DLLs — fetched automatically

The build acquires both native DLLs for you (see `native/native.targets`), stages
them under `native\`, and copies them into the build/publish output — no manual
copying:

- **`wintun.dll`** — downloaded from the official WireGuard build at
  <https://www.wintun.net/> (amd64), verified by SHA256. Always automatic.
- **`ezvpn.dll`** — downloaded from a **pinned `ezvpn` release** asset
  (`ezvpn-windows.dll.zip`), verified by SHA256. This is the "reference the
  release zip directly, no local core build" path, mirroring how `ezvpn-apple`
  pins the xcframework. Pin/update the release with `scripts\bump-dll.ps1`
  (the Windows analog of `ezvpn-apple`'s `bump-xcframework.sh`):

  ```powershell
  pwsh ./scripts/bump-dll.ps1             # latest release
  pwsh ./scripts/bump-dll.ps1 v0.0.23     # or pin an explicit release
  ```

  The script is cross-platform — on Linux/macOS run it with PowerShell Core
  (`pwsh scripts/bump-dll.ps1`). It only needs the `gh` CLI when resolving the
  latest release (i.e. when no tag is given).

To iterate on the FFI against a **local core build** instead of a release, set
`EZVPN_LOCAL_DLL=1`; `ezvpn.dll` is then linked straight from
`..\ezvpn\dist\windows` (build it there with `./build-windows.ps1`). `wintun.dll`
is still downloaded automatically.

```powershell
# Local FFI dev against ..\ezvpn\dist\windows\ezvpn.dll
cd ..\ezvpn; ./build-windows.ps1; cd ..\ezvpn-windows
$env:EZVPN_LOCAL_DLL = "1"
```

The currently pinned tag and checksum are recorded in `native/native.targets`.
An ordinary build can still compile while offline if the runtime DLLs are
unavailable, but publish fails rather than producing an unusable MSI.

### 2. Build & test

```powershell
dotnet build ezvpn-windows.slnx        # fetches native DLLs; honors EZVPN_LOCAL_DLL
dotnet test tests/Ezvpn.Core.Tests/Ezvpn.Core.Tests.csproj
```

### 3. Run

The app is an ordinary unelevated program:

```powershell
dotnet run --project src/Ezvpn.App
```

Note it's a GUI app: output goes to a window, never to the terminal.

The build puts `Ezvpn.Service.exe` beside `Ezvpn.App.exe`, but nothing has
installed it, so the first run shows **Set up service**
([above](#a-copy-the-msi-didnt-install)): press it and accept the UAC prompt.
That copies the build to `%ProgramFiles%\ezvpn-service` and runs the service
from there, so rebuilding never touches a running service, and a change to the
service takes `Ezvpn.Service.exe install` in an administrator terminal to
reach it (the button is gone once a service of this version answers). To
iterate on the service, run
`Ezvpn.Service.exe run` in an administrator terminal instead of installing it.
An installed MSI's service is the same `EzvpnService`: **Set up service** from
a development build points it at the development copy, and reinstalling the
MSI points it back.

### Mock keychain for end-to-end tests

Set `EZVPN_KEYCHAIN=mock` for an end-to-end or QA run that must not touch this
machine's Credential Manager entries or saved profiles:

```powershell
$env:EZVPN_KEYCHAIN = "mock"
& "C:\Program Files\ezvpn\Ezvpn.App.exe"   # or: dotnet run --project src/Ezvpn.App
```

- Every secret (named auth keys, each profile's auth key and relay token) lives
  in memory and is gone when the app quits. The window title says
  *ezvpn (mock keychain)*.
- Profiles go to `%LOCALAPPDATA%\ezvpn\mock-profiles\`, emptied at every start
  (the last mock run's secrets are gone, so its profiles could never connect).
  The real `profiles\` directory is never read or written.
- The variable takes `mock` or nothing: any other value is refused at launch
  rather than read as Credential Manager.
- It is the app's setting only. A mock run still connects through the real
  service.

## Installer (MSI)

```powershell
dotnet publish src/Ezvpn.App/Ezvpn.App.csproj -c Release -r win-x64 --self-contained -o publish
# native.targets stages ezvpn.dll + wintun.dll into publish\ automatically, and
# the publish carries Ezvpn.Service.exe (Ezvpn.App references the service project)
dotnet build installer/Ezvpn.Installer.wixproj -c Release -p:PublishDir="$(Resolve-Path publish)" -p:ProductVersion=0.1.0.0
# -> installer/bin/Release/ezvpn.msi
```

Releases are built on demand (`.github/workflows/release.yml`, `workflow_dispatch`),
like the sibling repos: the release is tagged `v<EzvpnAppVersion>` from
`Directory.Build.props`, a run aborts if that tag already exists (so bump
`EzvpnAppVersion` before each release), and it is a real release on `main`, a
prerelease from any other branch. The asset is `ezvpn.msi`. It does **no** Rust /
core build — `native.targets` downloads the prebuilt, SHA256-verified `ezvpn.dll`
from the pinned `ezvpn` release (and `wintun.dll` from wintun.net) during publish.
Change which DLL ships by re-pinning with `scripts\bump-dll.ps1`.

## CI

`.github/workflows/windows-ci.yml` runs on every push to `main`, every PR, and
on demand: build the solution, run the Core tests, publish the self-contained
app (the step where the native DLLs become *required*, so a bad pin fails here;
it also checks the service landed beside the app), and build the MSI. It never releases anything — that stays with `release.yml`.

Two other workflows are `workflow_dispatch`-only: `release.yml` above, and
`verify-ezvpn-commit.yml`, which builds `ezvpn.dll` from an arbitrary `ezvpn`
*source commit* and runs the app against it — for validating a core change
before it is released and pinned.

The same CI steps run on a local Hyper-V Windows Server VM, against your working
tree including uncommitted changes, so a Windows-only failure can be found
without pushing:

```powershell
pwsh ./ci/windows/remote.ps1            # build, test, publish, MSI — on the VM
pwsh ./ci/windows/remote.ps1 doctor     # what toolchain the VM has
```

See [`docs/windows-vm-ci.md`](docs/windows-vm-ci.md) for the VM, provisioning
(`remote.ps1 provision`), and where it differs from the GitHub runner. On a
Windows dev box, `.\ci\windows\ci.ps1` runs the same steps locally with no VM
involved.

## Using the app

The user guide — install, the first launch, auth keys, profiles, reconnects,
the tray, and troubleshooting — is on the website:
[flexaccess.dev/ezvpn/windows](https://flexaccess.dev/ezvpn/windows).

### Server node id and key fingerprint

The app's **Server node id** is the server's endpoint ID. The server prints it
when it starts; on a server running as a service, print it from the server key:

```bash
ezvpn show-server-id --secret-file ./vpn-server.key
```

The **Server key fingerprint** (`SHA384:…`) is the fingerprint of the server's
authentication key (`[auth] auth_key_file`), which the server also logs at
startup. Every profile needs one: on each connection the server proves that key
before the app sends its own ML-DSA-87 public key and proof or any VPN traffic.
Print it from the key file with:

```bash
flexaccess-keys show-auth-key --private-key-file ./vpn-server-auth.key --fingerprint
```

The app's own auth keys are ML-DSA-87 keys (`mldsa87-sec:`); the server
authorizes one by its public key ID (`mldsa87-id:…`, the public key's
SHA-384 and a checksum — use the copy button), which goes in the server's
`authorized_clients` file.

### Connection states

| Status | Meaning |
|---|---|
| Connecting… | Reaching the server. |
| Connected | The tunnel is up. |
| Reconnecting… | An attempt has failed and the core is retrying; the card says how many attempts have failed and when the next one is due. |
| Couldn't connect | The tunnel could not be started at all. The reason is shown below; fix it and connect again. |
| Stopped | The core stopped trying, with the reason below: retries used up, a permanent error such as a refused key, or a dropped connection with automatic reconnect off. |
| Disconnected | Not connected. |

## Logs

The service logs to `%ProgramData%\ezvpn-service\ezvpn.log`, with the previous run kept
as `ezvpn.log.1`: the Rust core's log, filtered by `RUST_LOG` (default
`info,iroh=warn,tracing=warn`), and the service's own timings for each connect
(when `ezvpn_start` returned, when each event arrived) and disconnect. Every
line is stamped to the millisecond when it is logged, so the gaps between them
show where a slow connect spends its time. A connect names the profile, its
relay count and routes; secrets never appear in it. The directory is the
service's to write (SYSTEM and Administrators); every user can read it.
`RUST_LOG` is read by the service, so set it machine-wide and restart
`EzvpnService` to change it.

An app that fails to start writes why to
`%LOCALAPPDATA%\ezvpn\startup-error.log`.

## License

MIT — see [LICENSE](LICENSE).

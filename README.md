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
See [the user guide](https://flexaccess.dev/ezvpn/windows#install).

## How it works

The app reuses the Rust core for the VPN protocol and its
[iroh](https://github.com/n0-computer/iroh) transport instead of reimplementing
them in managed code. Unlike the Apple app (whose Network Extension is handed a
`utun` fd), the Windows FFI wraps the desktop `VpnClient`, which creates the
**wintun** adapter and installs routes itself. So:

- The whole GUI runs **elevated** (the app manifest requests Administrator; a UAC
  prompt appears at launch). There is no separate service and no IPC — the tunnel
  runs in-process.
- `wintun.dll` (from [wintun.net](https://www.wintun.net/)) must sit next to
  `ezvpn.dll`. The MSI bundles both.

```
Ezvpn.App (WinUI 3, elevated)
  profiles ──▶ ezvpn_start(json, on_event) ──▶ ezvpn.dll ──▶ iroh + wintun + routes
  events   ◀── on_event(CONNECTED | RECONNECTING | ENDED)
  poll     ──▶ ezvpn_status()   (uptime, retry countdown)
  on demand──▶ ezvpn_conn_path()   ("Connection path…")
  stop     ──▶ ezvpn_stop()
```

See `docs/Windows-App.md` in the `ezvpn` repo for the FFI contract.

## Layout

| Project | What |
|---|---|
| `src/Ezvpn.Core` | Pure model + config JSON builder + validation + status DTOs + the `ezvpn.dll` P/Invoke wrapper (`EzvpnSession`). No WinUI; unit-tested. |
| `src/Ezvpn.App` | The WinUI 3 app: profile list/detail/edit, the auth-key manager, connect/disconnect, live status polling. Stores profiles under `%ProgramData%\ezvpn\profiles` and every secret in Windows Credential Manager. |
| `tests/Ezvpn.Core.Tests` | xUnit tests for the pure logic. |
| `installer/` | WiX v5 MSI that bundles the published app + `ezvpn.dll` + `wintun.dll`. |

## Build & run (local)

Prerequisites: .NET 10 SDK.

The app **compiles and tests without any native DLLs** (P/Invoke resolves them at
runtime), but it **refuses to start** unless both `ezvpn.dll` and `wintun.dll` are
in the build output beside the exe. On launch it checks for them and, if either
is missing, shows an *"ezvpn cannot start"* dialog naming what's absent and where
it looked, then exits — rather than crashing with no window (missing `ezvpn.dll`)
or failing only later at connect time (missing `wintun.dll`).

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

### 3. Run (elevated — this is the part that trips people up)

The app manifest requests Administrator, so it can only start **with UAC
elevation**. That has one important consequence:

> ⚠️ **`dotnet run` does _not_ work from a normal terminal.** It launches the exe
> with `CreateProcess`, which cannot elevate — Windows blocks the launch and you
> see *nothing* (no window, no UAC prompt, no error).

Use one of these instead:

```powershell
# A. Launch the built exe so Windows shows the UAC prompt (or just double-click it
#    in Explorer). Works from any terminal.
Start-Process src\Ezvpn.App\bin\Debug\net10.0-windows10.0.19041.0\win-x64\Ezvpn.App.exe

# B. Or run `dotnet run` from an ALREADY-elevated terminal (open Windows Terminal /
#    PowerShell "as Administrator"). The child inherits elevation, so it starts.
dotnet run --project src/Ezvpn.App
```

Note it's a GUI app: output goes to a window, never to the terminal.

### Mock keychain for end-to-end tests

Set `EZVPN_KEYCHAIN=mock` for an end-to-end or QA run that must not touch this
machine's Credential Manager entries or saved profiles. Start the app from an
**already-elevated** terminal so it inherits the variable:

```powershell
$env:EZVPN_KEYCHAIN = "mock"
& "C:\Program Files\ezvpn\Ezvpn.App.exe"   # or: dotnet run --project src/Ezvpn.App
```

- Every secret (named auth keys, each profile's auth key and relay token) lives
  in memory and is gone when the app quits. The window title says
  *ezvpn (mock keychain)*.
- Profiles go to `%ProgramData%\ezvpn\mock-profiles\`, emptied at every start
  (the last mock run's secrets are gone, so its profiles could never connect).
  The real `profiles\` directory is never read or written.
- The variable takes `mock` or nothing: any other value is refused at launch
  rather than read as Credential Manager.

## Installer (MSI)

```powershell
dotnet publish src/Ezvpn.App/Ezvpn.App.csproj -c Release -r win-x64 --self-contained -o publish
# native.targets stages ezvpn.dll + wintun.dll into publish\ automatically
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
app (the step where the native DLLs become *required*, so a bad pin fails here),
and build the MSI. It never releases anything — that stays with `release.yml`.

Two other workflows are `workflow_dispatch`-only: `release.yml` above, and
`verify-ezvpn-commit.yml`, which builds `ezvpn.dll` from an arbitrary `ezvpn`
*source commit* and runs the app against it — for validating a core change
before it is released and pinned.

The same CI steps run on a local Hyper-V Windows Server VM, against your working
tree including uncommitted changes, so a Windows-only failure can be found
without pushing:

```powershell
pwsh ./ci/windows/remote.ps1            # build, test, publish — on the VM
pwsh ./ci/windows/remote.ps1 ci -Msi    # ...and the MSI, for installer/packaging changes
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

The app's own auth keys are ML-DSA-87 keys (`mldsa87-sec:` / `mldsa87-pub:`);
put a key's public half (about 3.5 KB of text — use the copy button) on the
server's `authorized_keys` file.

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

The app logs to `%ProgramData%\ezvpn\ezvpn.log`, with the previous run kept as
`ezvpn.log.1`: the Rust core's log, filtered by `RUST_LOG` (default
`info,iroh=warn,tracing=warn`), and the app's own timings for each connect
(when `ezvpn_start` returned, when each event arrived) and disconnect. Every
line is stamped to the millisecond when it is logged, so the gaps between them
show where a slow connect spends its time. A connect names the profile, its
relay count and routes; secrets never appear in it.

## License

MIT — see [LICENSE](LICENSE).

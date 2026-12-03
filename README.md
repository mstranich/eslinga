# Eslinga

Lightweight, portable Docker Engine manager for **Windows 11 + WSL 2 (Alpine Linux)** — without Docker Desktop.

Eslinga is built in **C# (.NET 10)** and provides:

- **Desktop Workbench & System Tray (`eslinga-gui.exe`)**: Avalonia UI with EN/ES localization, container management, live logs/stats, LAN port visibility, engine lifecycle, maintenance, and settings.
- **Background Elevated Daemon (`eslinga-gancho.exe`)**: On-demand UAC elevation over a user-scoped Named Pipe (`eslinga-gancho-<sid>`), managing WSL 2, `data.vhdx`, native TCP/UDP LAN port forwarding, and Windows Firewall rules.
- **CLI (`eslinga.exe`)**: Full command-line control supporting modern `--kebab-case` flags (as well as legacy `-PascalCase` aliases).

---

## Architecture

```text
Windows 11
├─ docker.exe / docker-compose.exe / docker-credential-wincred.exe
│  ├─ DOCKER_HOST=tcp://127.0.0.1:2376
│  ├─ DOCKER_TLS_VERIFY=1
│  └─ DOCKER_CERT_PATH=<bundle>\runtime\certs\client
│
├─ eslinga.exe          (CLI & GUI launcher)
├─ eslinga-gui.exe      (Avalonia workbench + system tray flyout, unprivileged)
└─ eslinga-gancho.exe   (Elevated daemon: WSL lifecycle, native TCP/UDP proxy, Firewall)
   └─ Named Pipe IPC    (\\.\pipe\eslinga-gancho-<user-sid>)
│
└─ WSL 2 (eslinga-marco, Alpine Linux)
   ├─ OpenRC + dockerd (mTLS on 127.0.0.1:2376 + /var/run/docker.sock)
   ├─ host-gateway-ips synced dynamically to active Windows IPv4
   └─ /mnt/docker-data/docker  <──  runtime/data.vhdx (ext4)
```

### Multi-Process Design

- **`eslinga.exe`**: Entry point. With no arguments, launches `eslinga-gui.exe`; with a subcommand (`install`, `start`, `stop`, `status`, etc.), dispatches the CLI operation.
- **`eslinga-gui.exe`**: Runs unprivileged in your user session. Connects directly to `dockerd` over mTLS for container inspection, logs, stats, and actions, and delegates privileged host operations (start/stop engine, VHDX mount, LAN proxy, Windows Firewall, scheduled task registration) to `eslinga-gancho.exe` via Named Pipe IPC.
- **`eslinga-gancho.exe`**: Runs elevated only when needed (launched on demand via UAC or at Windows logon via Task Scheduler). Keeps `LanExposureCoordinator` running in real time while Docker is active.

### Portable Directory Layout

The system rootfs and Docker data are stored in separate virtual disks inside `runtime/`:

```text
<eslinga-root>/
├─ dist/eslinga-win-x64/   # Portable binaries (eslinga.exe, eslinga-gui.exe, eslinga-gancho.exe)
├─ etc/
│  ├─ config.default.json  # Default configuration template
│  └─ config.json          # Local installation config (created on install, unversioned)
└─ runtime/                # Unversioned runtime state
   ├─ eslinga-marco/
   │  └─ ext4.vhdx         # Alpine Linux system & Docker packages
   ├─ data.vhdx            # Expandable ext4 disk for images, containers, volumes & metadata
   ├─ certs/client/        # ca.pem, cert.pem, key.pem for Windows mTLS clients
   ├─ downloads/           # Cached Alpine minirootfs tarball
   ├─ backups/             # Distribution exports created before updates
   └─ logs/                # app.log, start.log, expose.log
```

`data.vhdx` is attached and mounted at `/mnt/docker-data` before `dockerd` starts. If the mount fails, Docker Engine does not start.

---

## Install with Scoop

```powershell
scoop bucket add eslinga https://github.com/mstranich/eslinga
scoop install eslinga
```

Scoop installs `eslinga.exe` and `eslinga-gui.exe` to your `PATH` and adds an **Eslinga** Start Menu shortcut. All persistent data (`config.json`, the WSL 2 distribution, `data.vhdx`, certificates, backups, and logs) is stored in `%LOCALAPPDATA%\Eslinga`, outside Scoop's directory, so `scoop update eslinga` preserves your installation.

Alternatively, download `eslinga-<version>-win-x64.zip` from [GitHub Releases](https://github.com/mstranich/eslinga/releases) and extract it anywhere.

---

## Requirements

- **Windows 11 (x64)** with hardware virtualization enabled.
- **WSL 2** (Eslinga can enable `Microsoft-Windows-Subsystem-Linux` and `VirtualMachinePlatform` during `install` if needed).
- **Winget** available to install missing Windows CLI tools (`Docker.DockerCLI`, `Docker.DockerCompose`, `Docker.docker-credential-wincred`), unless `windowsCli.installWithWinget` is `false`.
- **Internet connection** during initial installation and Alpine/Docker updates.
- **.NET 10 SDK** (only required when building from source).

---

## Building the Portable Bundle

To publish all three self-contained `win-x64` executables into `dist\eslinga-win-x64\`:

```powershell
.\scripts\publish-portable.ps1
```

This produces `eslinga.exe`, `eslinga-gancho.exe`, and `eslinga-gui.exe`.

To run the unit test suite:

```powershell
dotnet test Eslinga.sln -c Release
```

---

## Installation

From an **elevated** terminal (or directly from the GUI):

```powershell
.\eslinga.exe install
```

On the first run, you are prompted for the `data.vhdx` location (press Enter to accept `runtime\data.vhdx`), or pass it explicitly:

```powershell
.\eslinga.exe install --data-vhdx-path "E:\Docker\data.vhdx" --non-interactive
```

During installation, Eslinga:

1. Verifies/enables WSL prerequisites and sets WSL 2 as the default version.
2. Installs `Docker.DockerCLI`, `Docker.DockerCompose`, and `Docker.docker-credential-wincred` via Winget if missing.
3. Downloads and verifies the Alpine Mini Root Filesystem (SHA-256).
4. Imports Alpine into WSL 2 (`eslinga-marco` by default).
5. Installs `openrc`, `docker`, `docker-cli`, `docker-cli-compose`, `openssl`, `e2fsprogs`, `util-linux`, and `ca-certificates`.
6. Configures `/etc/wsl.conf` with `automount.root=/` so Windows drives map to `/c`, `/d`, etc., matching `COMPOSE_CONVERT_WINDOWS_PATHS=1`.
7. Creates and formats the expandable `data.vhdx` as ext4 (default max size: 256 GB).
8. Generates a local CA, server certificate, and client mTLS certificates.
9. Persists `DOCKER_HOST`, `DOCKER_TLS_VERIFY`, `DOCKER_CERT_PATH`, and `COMPOSE_CONVERT_WINDOWS_PATHS` for the Windows user.
10. Registers the logon scheduled task (`Eslinga Gancho` with `--startup`).
11. Starts Docker Engine and validates execution with `docker run --rm hello-world`.

Open a new terminal after installation so the updated user environment variables take effect:

```powershell
docker info
docker run --rm hello-world
docker-compose.exe version
```

---

## Desktop GUI & System Tray

Launch the graphical workbench and system tray icon:

```powershell
.\eslinga.exe
```

Or start minimized to the system tray only:

```powershell
.\eslinga.exe --tray
```

- **System Tray Flyout**: Live engine status badge, quick Start / Stop / Restart actions, LAN Exposure toggle, and one-click links to open published HTTP services in your browser.
- **Workbench Window** (Sidekick-inspired layout with EN/ES language switching):
  - **Containers**: Running and stopped containers, container start/stop/restart, live multiplexed logs, CPU/memory stats, and direct browser launch for local/LAN HTTP ports.
  - **LAN Ports**: Real-time table of forwarded TCP/UDP ports, host/WSL bindings, firewall rule status, and manual reconcile/clear controls.
  - **Engine & Maintenance**: Engine health, scheduled autostart toggle, WSL distro backup & Alpine/Docker package update, and uninstall tools.
  - **Settings**: Inspection and management of configuration paths, storage, and localization preferences.

---

## CLI Reference

Usage: `eslinga.exe [--tray]` or `eslinga.exe <command> [options]`

| Command | Supported Options | Description |
| --- | --- | --- |
| `install` | `--data-vhdx-path <path>`, `--non-interactive` | Install Alpine WSL 2 distro, `data.vhdx`, mTLS certs, CLI tools, and Docker Engine |
| `start` | `--non-interactive` | Mount `data.vhdx`, start Docker Engine, and launch/sync LAN exposure |
| `stop` | `--force`, `--all` | Stop LAN exposure and Docker Engine (`--force` terminates distro; `--all` shuts down WSL) |
| `restart` | `--force` | Stop and start Docker Engine |
| `enable` | — | Register and enable automatic startup scheduled task (`Eslinga Gancho`) |
| `disable` | — | Disable automatic startup scheduled task without stopping the running engine |
| `update` | `--skip-backup` | Export a distribution `.tar` backup to `runtime\backups` and upgrade Alpine/Docker packages |
| `uninstall` | `--delete-docker-data`, `--remove-configuration`, `--non-interactive` | Remove scheduled tasks, LAN forwards/firewall rules, distro, certs, and managed env vars |
| `status` | `--json` | Show configuration, resolved paths, distro/engine state, and elevation status |

**Global options:**
- `--config <path>` (or `-Config <path>`): Use an explicit `etc/config.json` path.
- `--help`, `-h`, `-?`: Show CLI usage.
- `--version`, `-v`: Show application version.

> Note: Legacy PowerShell `-PascalCase` switch aliases (such as `-NonInteractive` or `-SkipBackup`) are still accepted by the parser for convenience.

---

## Networking

### Accessing the Windows Host from a Container

At startup, Eslinga detects the active Windows IPv4 address and writes `host-gateway-ips` into `/etc/docker/daemon.json`. Declare `host-gateway` in Compose:

```yaml
services:
  app:
    extra_hosts:
      - "host.docker.internal:host-gateway"
```

Containers can then reach Windows services via `http://host.docker.internal:<port>` (provided the host app listens on a reachable interface and Windows Firewall permits it).

### Exposing Container Ports to the LAN (Native TCP & UDP)

WSL 2 runs in its default NAT mode — Eslinga never modifies `%USERPROFILE%\.wslconfig`. Instead, `eslinga-gancho.exe` listens to Docker lifecycle events (`start`, `die`, `stop`, `destroy`) and host network address changes, reconciling forwards automatically:

```yaml
ports:
  - "0.0.0.0:8080:80"      # Exposed on the Windows LAN IPv4 address + Windows Firewall
  - "8080:80"              # Equivalent to 0.0.0.0, exposed on LAN
  - "127.0.0.1:5055:5055"  # Kept local to this PC only
```

- **Native TCP and UDP forwarding**: Unlike `netsh interface portproxy` (which only supports TCP), Eslinga uses native .NET TCP and UDP forwarders.
  - **TCP**: Forwarded from `<windows-lan-ip>:<port>` to `127.0.0.1:<port>` (via WSL's relay).
  - **UDP**: Forwarded from `<windows-lan-ip>:<port>` directly to the WSL 2 distribution's `eth0` IPv4 address (plus a local `127.0.0.1:<port>/udp` relay so `localhost` UDP traffic works on Windows too).
- **Windows Firewall**: Inbound rules are managed via the Windows Firewall COM API using the prefix `Eslinga - LAN exposure` (on the `Private` profile by default) and automatically removed when containers stop or the engine shuts down.

---

## Tested Third-Party Clients

These external clients work out of the box using the `DOCKER_HOST`, `DOCKER_TLS_VERIFY`, and `DOCKER_CERT_PATH` environment variables configured by Eslinga:

| Client | Type | Notes |
| --- | --- | --- |
| [LazyDocker](https://github.com/jesseduffield/lazydocker) | TUI | Compatible via mTLS environment variables |
| [Sidekick Docker for VS Code](https://marketplace.visualstudio.com/items?itemName=CesarAndresLopez.sidekick-docker-vscode) | VS Code GUI | Compatible via mTLS environment variables |

`docker-credential-wincred.exe` allows Docker to use Windows Credential Manager when `%USERPROFILE%\.docker\config.json` includes `"credsStore": "wincred"`.

---

## WSL Configuration

- `/etc/wsl.conf` configures `automount.root=/` inside the managed distro so Compose bind mounts (e.g. `D:\projects\app\data` → `/d/projects/app/data`) work seamlessly.
- Global WSL 2 VM limits (memory, processors, swap) belong in `%USERPROFILE%\.wslconfig`.
- After running `wsl --shutdown`, start the engine with `eslinga.exe start` (or from the Eslinga GUI/Tray) rather than launching the WSL distro directly, so `data.vhdx` is attached and mounted before `dockerd` starts.

---

## License

MIT License © 2026 Maximiliano Stranich. See [LICENSE](LICENSE).

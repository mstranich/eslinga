# User manual

Bare WSL Docker installs and manages Docker Engine in an isolated Linux environment and makes it available from Windows without Docker Desktop. This manual describes the commands, options, and limitations of the current code.

## Contents

- [Getting ready](#getting-ready)
- [Installation](#installation)
- [Everyday use](#everyday-use)
- [Automatic startup](#automatic-startup)
- [Connectivity](#connectivity)
- [Updates and backups](#updates-and-backups)
- [Configuration and files](#configuration-and-files)
- [Uninstallation](#uninstallation)
- [Troubleshooting](#troubleshooting)
- [Command reference](#command-reference)

## Getting ready

You need a Windows computer with virtualization and WSL 2 support. The default configuration downloads Alpine for the `x86_64` architecture. Installation and updates require an Internet connection.

Open PowerShell as administrator, using the Windows account that will manage the environment, and change to the project directory. Run all management commands through `bwd.ps1` from that directory. You do not need to invoke the files in `src/` directly.

Installation looks for Docker CLI, Docker Compose, and the Wincred credential helper. Missing tools are installed through Winget unless automatic installation is disabled in the configuration. Tools that are already available do not need to be installed again.

The current version is controlled from the console. Automatic startup and port monitoring use the session of the user who registers them. There is no dedicated Windows service or graphical control panel yet.

## Installation

Run:

```powershell
.\bwd.ps1 install
```

On the first installation, you are asked where to store the data disk. Press Enter to accept `<project-directory>\runtime\data.vhdx`, or enter a local path ending in `.vhdx`.

To provide the path explicitly:

```powershell
.\bwd.ps1 install -DataVhdxPath 'E:\Docker\data.vhdx'
```

This option selects the file to use; it does not move data from another location. If the file already exists, the installer does not format it. It attempts to use it with the identification and structure expected by the configuration. An arbitrary disk is not automatically compatible.

Installation prepares WSL, updates its components, sets WSL 2 as the default version, downloads and verifies the Alpine system, prepares Docker, and generates connection credentials. It also creates the data disk if necessary, configures the clients, and registers startup and network-monitoring tasks. The final check starts Docker and runs a `hello-world` container.

The environment's system and Docker data are stored separately. Docker data includes images, containers, volumes, and metadata. A newly created disk grows as needed, up to a default maximum of 256 GB; it does not reserve all that space immediately.

If a distribution with the selected name already exists but the project's local configuration is missing, installation stops instead of adopting it automatically. Check what that distribution contains before considering its removal.

### Required restart

If preparing the prerequisites requires a Windows restart, the configuration is saved and you can choose:

- `R`: restart the computer now.
- `S`: exit and continue later.

After restarting, run `install` again. Installation does not resume automatically.

### Suppressing the installer's prompts

```powershell
.\bwd.ps1 install -DataVhdxPath 'E:\Docker\data.vhdx' -NonInteractive
```

`-NonInteractive` skips the location prompt and the restart decision. If a restart is required, it reports that condition and exits with code `3010` without restarting automatically. Administrator privileges are still required. This option does not guarantee that external tools can run unattended on every computer.

### After installation

Open a new terminal so it receives the connection variables saved during installation. In that terminal, check:

```powershell
docker info
docker run --rm hello-world
docker-compose.exe version
```

Client credentials grant access to manage the engine. Do not share the private key or publish the certificate directory.

## Everyday use

### Start

```powershell
.\bwd.ps1 start
```

Startup checks that the environment exists, attaches the data disk, and verifies that the correct storage is mounted. It then configures the host address, starts the engine, and checks its availability. If `docker.exe` is available, it also checks the connection from Windows.

If the disk is unavailable or the mount is invalid, startup does not proceed to start the engine. If the engine is already running, it may be restarted to apply necessary configuration changes, such as a new host address.

When LAN exposure is enabled, startup synchronizes container access and launches the change watcher. An error after the engine has started does not mean it has been stopped again. Check the result and diagnostics.

For automated use:

```powershell
.\bwd.ps1 start -NonInteractive
```

This option suppresses normal startup log messages in the console while retaining the file log. Checks and possible failures still apply.

### Check the engine and work with containers

There is no dedicated `status` command. Use Docker clients:

```powershell
docker version
docker info
docker ps
```

For a Compose project, open a terminal in that project's directory and use `docker-compose.exe`, for example `docker-compose.exe up -d` and `docker-compose.exe down`.

Installation enables Windows path conversion for Compose. Windows drives are available inside the environment as `/c`, `/d`, and so on. For example, `D:\projects\app\data` corresponds to `/d/projects/app/data`.

Use those clients to manage containers and applications. Bare WSL Docker's startup options do not replace individual container restart policies.

### Stop

```powershell
.\bwd.ps1 stop
```

This stops the network watcher, removes managed LAN access, and requests an orderly engine shutdown. It does not delete containers or the data disk. A normal stop does not itself terminate the distribution or detach the disk.

If the engine is already stopped, the command reports that and cleans up network access when the distribution exists. If the distribution does not exist, it reports that the environment is not installed and returns without that cleanup.

To terminate the distribution immediately:

```powershell
.\bwd.ps1 stop -Force
```

This interrupts operations in progress. Use it when immediate termination is needed and you have considered the effect on your applications.

### Restart

```powershell
.\bwd.ps1 restart
.\bwd.ps1 restart -Force
```

Restart performs a stop followed by a start. `-Force` affects only the stop. If stopping fails, startup is not attempted.

## Automatic startup

Installation registers a task that starts the engine when the user who created the task signs in. The default delay is 30 seconds. This does not provide engine startup before a user session exists.

To register or re-enable automatic startup:

```powershell
.\bwd.ps1 enable
```

This also prepares the LAN-monitoring task. It does not start the engine or launch the watcher immediately.

To disable automatic startup:

```powershell
.\bwd.ps1 disable
```

This does not stop the engine, the watcher, or an operation already running. Run `stop` as well if you want to stop Docker.

Registered tasks refer to the project's location. If you need to move its files, plan the change and register the tasks again from the new location. Preserve the data files and ensure configured paths remain correct.

## Connectivity

### Local engine connection

The default connection uses `tcp://127.0.0.1:2376` with certificate authentication. Installation saves these user variables:

| Variable | Default value |
| --- | --- |
| `DOCKER_HOST` | `tcp://127.0.0.1:2376` |
| `DOCKER_TLS_VERIFY` | `1` |
| `DOCKER_CERT_PATH` | The project's client certificate directory |
| `COMPOSE_CONVERT_WINDOWS_PATHS` | `1` |

Compatible external clients can use this connection. Installation prepares Wincred but does not automatically enable `credsStore` in the Docker client configuration.

### Access a Windows application from a container

Add this to the Compose service that needs access:

```yaml
extra_hosts:
  - "host.docker.internal:host-gateway"
```

From that container, use `host.docker.internal` and the application's port, for example `http://host.docker.internal:8096`.

The Windows application must accept connections on an address reachable from the container. Listening exclusively on its own loopback is insufficient. The firewall must also permit access. The host address is determined when the engine starts.

### Publish services on the local network

Exposure depends on how you declare the container's ports. For example, inside a Compose service:

```yaml
ports:
  - "0.0.0.0:8080:80"    # Eligible for LAN exposure
  - "127.0.0.1:5055:5055" # Local access only
```

The address-free form, such as `8080:80`, is also eligible when Docker reports it as a publication on `0.0.0.0`. Another computer uses the Windows IPv4 address and published port, for example `http://192.168.1.20:8080` if that is the computer's address.

Only TCP ports reported by the engine as published on `0.0.0.0` are exposed. UDP is not forwarded, and ports published on `127.0.0.1` are deliberately kept private. Default rules permit access on the `Private` network profile.

The watcher is launched by `start` and reacts to container start and stop events. It requires `docker.exe` and the user's session. It does not independently monitor network-address changes continuously.

To synchronize once and list eligible ports:

```powershell
.\bwd.ps1 expose
```

The engine must be running and LAN exposure must be enabled. Also check `expose.log`: some synchronization errors are logged without aborting the command, so the displayed list alone does not prove that every port is reachable.

To follow events in the current console instead of relying only on the managed task:

```powershell
.\bwd.ps1 expose -Watch
```

This keeps running until interrupted; use Ctrl+C to interrupt it. Avoid duplicate watchers. The usual managed task is controlled through `start` and `stop`.

To remove managed access without stopping Docker:

```powershell
.\bwd.ps1 expose -Clear
```

This does not stop the watcher. A later change may recreate access. If you combine `-Clear` and `-Watch`, cleanup runs and the command returns without starting that watcher.

To keep LAN exposure disabled:

1. Run `stop` to stop the engine and its watcher and clean up access.
2. Set `lanExposure.enabled` to `false` in the local configuration.
3. Run `start` to use Docker again without publishing those LAN ports.

Editing configuration alone does not change an already-running watcher. If you started one manually with `-Watch`, interrupt it as well.

## Updates and backups

```powershell
.\bwd.ps1 update
```

Update prepares the engine, displays current versions, stops it to export a distribution backup, and updates the environment's packages. It then attempts to start Docker again and displays the resulting versions.

An update may interrupt your containers. It does not change the configured Alpine branch or update WSL or tools installed on Windows.

By default, backups are saved as `runtime\backups\dockerd-<date-time>.tar`. **This backs up the distribution, not the separate disk containing images, containers, and volumes.** It also does not back up Windows files used as application bind mounts. Plan separate backups for those resources.

To skip the backup:

```powershell
.\bwd.ps1 update -SkipBackup
```

If export fails, the update is canceled. The engine is not guaranteed to restart automatically after that failure. There is no automatic rollback or built-in restore command.

## Configuration and files

The local configuration is `etc\config.json`, created during installation from `etc\config.default.json`. Edit the local copy to configure your installation. Relative paths in it are resolved from `etc`, not from the terminal's current directory.

| Group or field | Purpose |
| --- | --- |
| `distributionName` | Identity of the managed distribution |
| `paths.distributionDirectory` | Location of the environment's system |
| `paths.dataVhdx` | Docker data file |
| `paths.downloads`, `paths.logs`, `paths.backups` | Downloads, logs, and backups |
| `paths.clientCertificates` | The user's connection credentials |
| `storage.maximumSizeGB` | Maximum disk size at creation; does not resize an existing disk |
| `storage.label`, `storage.mountPoint`, `storage.dockerDataRoot` | Storage identification and location inside the environment |
| `startupTask.name`, `startupTask.delaySeconds` | Startup task name and delay |
| `lanExposure.enabled` | Enable LAN exposure |
| `lanExposure.firewallProfile` | Allowed network profile; defaults to `Private` |
| `lanExposure.ruleNamePrefix`, `lanExposure.taskName` | Identification of managed rules and the watcher task |
| `windowsCli.installWithWinget` | Allow installation of missing tools |
| `windowsCli.tlsPort` | Local port for authenticated engine connections |
| `windowsCli.setEnvironmentVariables` | Save connection variables during installation |
| `tls.validityDays` | Validity used when generating certificates |
| `alpine` | Download source, architecture, channel, and system version |

Keep `schemaVersion` at the supported value `1`. The default configuration also includes `windowsCli.composeExecutable`, but the current code uses `docker-compose.exe` directly. Changing that field does not select another executable.

Changing a path does not move files. Changing the distribution name does not rename an existing distribution. Changing validity does not renew certificates that have already been generated. Storage settings must match the existing disk; do not treat them as cosmetic preferences.

Use `enable` to apply startup-delay changes. Network and connection changes require coordinating shutdown, configuration changes, and startup. Editing the file does not itself update saved client environment variables. Preserve task names and the rule prefix while those resources exist so cleanup can still identify them.

With default paths, files are organized as follows:

| Location | Contents |
| --- | --- |
| `runtime\bare-docker` | Distribution system |
| `runtime\data.vhdx` | Docker data |
| `runtime\certs\client` | `ca.pem`, `cert.pem`, `key.pem` |
| `runtime\downloads` | Installer downloads |
| `runtime\backups` | Environment exports |
| `runtime\logs\start.log` | Startup messages and errors |
| `runtime\logs\expose.log` | LAN monitoring and synchronization |

## Uninstallation

```powershell
.\bwd.ps1 uninstall
```

If the data disk exists, you are asked whether to delete it permanently:

- `N` or Enter: keep it.
- `Y`: delete it.

To request deletion without that prompt:

```powershell
.\bwd.ps1 uninstall -DeleteDockerData
```

**Deleting the disk destroys its images, containers, volumes, and metadata.**

Add `-RemoveConfiguration` to delete the local configuration as well. It can be combined with `-DeleteDockerData`.

Uninstallation removes managed tasks and LAN access, attempts to stop the engine and detach data, removes the distribution, and deletes its client certificates. It clears the user's Docker variables when `DOCKER_HOST` matches the managed connection. It also removes the Compose path-conversion variable if its value is `1`.

It does not uninstall Docker CLI, Compose, Wincred, or WSL. It does not generally delete downloads, logs, or backups. If the system directory is outside `runtime`, it does not recursively remove that residual directory, although it still requests removal of the registered distribution.

If the local configuration is missing, cleanup uses defaults. It cannot reconstruct custom paths or names by itself. Keeping the data disk does not provide a recovery wizard or automatically restore the entire installation.

## Troubleshooting

| Symptom or message | What to check or do |
| --- | --- |
| Administrator privileges required | Open PowerShell as administrator using the account that manages the environment. |
| Missing `etc\config.json` | Complete installation. For an existing installation, recover its configuration before changing identities or paths. |
| A distribution with the same name exists without local configuration | Check which installation owns it and recover that configuration. It is not adopted automatically. |
| Windows restart requested | Restart and run `install` again. Non-interactive mode reports exit code `3010`. |
| Cannot attach or verify the disk | Check that it exists, its path is available, and its configuration matches. Do not format or replace it as an attempted data-recovery step. |
| Docker responds inside the environment but the Windows connection fails | Open a new terminal and check `DOCKER_*` variables, the port, and certificate files. Read `start.log`. |
| `docker.exe` or Compose unavailable | Open a new terminal and check installation and PATH. If Winget installation is disabled, tools must already be available. |
| A service works locally but not from the LAN | Check TCP publication on `0.0.0.0`, the computer's address, network profile, and exposure setting. Run `expose` and read `expose.log`. |
| The computer's IP address changed | Run `expose` to synchronize access. The host address used by containers is updated by `start`, which may restart the engine. |
| Access reappears after `expose -Clear` | The watcher is still active. Follow the LAN-disable procedure to keep access removed. |
| Docker remains running after `disable` | This is expected. Use `stop` to stop it. |
| Backup or update failed | Read the output, keep any available backup, and check actual state with `docker info`. There is no automatic restore. |
| `hello-world` failed during installation | The engine may still be running. Check the download or execution error and test the connection with `docker info`. |

To read the default logs without changing the environment:

```powershell
Get-Content .\runtime\logs\start.log -Tail 100
Get-Content .\runtime\logs\expose.log -Tail 100
```

Use your configured locations if you changed `paths.logs`. Not every command has its own log file; keep console output as well. Program messages are currently in English.

After a global WSL shutdown, start this environment through `bwd.ps1 start` so its storage is prepared too. Opening the distribution alone does not replace that procedure.

## Command reference

Invoke every command as `.\bwd.ps1 <command> [options]`.

| Command | Supported options | Effect |
| --- | --- | --- |
| `install` | `-DataVhdxPath <path>`, `-NonInteractive` | Prepare environment, connection, tasks, and final validation |
| `start` | `-NonInteractive` | Prepare data and start/check the engine and LAN exposure |
| `stop` | `-Force` | Orderly shutdown or immediate termination |
| `restart` | `-Force` | Stop followed by start |
| `enable` | None | Register/enable automatic startup and prepare the LAN task |
| `disable` | None | Disable automatic startup without stopping the engine |
| `expose` | `-Watch`, `-Clear` | Synchronize, follow events, or remove LAN access |
| `update` | `-SkipBackup` | Update environment packages with an optional prior backup |
| `uninstall` | `-DeleteDockerData`, `-RemoveConfiguration` | Remove the environment and managed resources |

An option intended for another command is rejected. `-NonInteractive` is available only for `install` and `start`, not `uninstall`. There are no dedicated commands for status, restore, data relocation, or certificate renewal.

---
status: complete
created: 2026-11-28
priority: high
tags:
- engine
- wsl
- lifecycle
- migration
depends_on:
- 001-csharp-core-config-and-packaging
created_at: 2026-11-28T16:06:32.894442Z
updated_at: 2026-11-29T18:35:05.178868900Z
completed_at: 2026-11-29T18:35:05.178868900Z
transitions:
- status: in-progress
  at: 2026-11-29T18:27:38.169109200Z
- status: complete
  at: 2026-11-29T18:35:05.178868900Z
---
# Ciclo de vida del motor Docker en WSL 2 y mantenimiento

## Overview

Reemplazar los scripts `install.ps1`, `start.ps1`, `stop.ps1`, `restart.ps1`, `enable.ps1`, `disable.ps1`, `update.ps1` y `uninstall.ps1` por servicios tipados en `Eslinga.Core` (`eslinga.exe`), manteniendo paridad funcional completa con el comportamiento documentado en el manual de usuario y compatibilidad con instalaciones existentes (`bare-docker`, `etc/config.json`).

Construye sobre `001-csharp-core-config-and-packaging` utilizando su configuración compatible, ejecutor de procesos, logging y modelo UAC en sesión de usuario.

## Design

### Paridad de operaciones del motor

Cada flujo expone un servicio asíncrono con reporte de progreso (`IProgress<OperationProgress>`) consumible tanto por la CLI como por la interfaz visual:

1. **Instalación (`InstallService`):**
   - Verifica WSL 2 y `VirtualMachinePlatform`; habilita características faltantes e informa código de salida `3010` (o diálogo interactivo de reinicio) sin reanudar automáticamente tras reiniciar.
   - Instala herramientas Windows faltantes vía `winget` (`Docker.DockerCLI`, `Docker.DockerCompose`, `Docker.docker-credential-wincred`) si `windowsCli.installWithWinget` está activo.
   - Descarga y verifica SHA256 del rootfs de Alpine (`x86_64` por defecto), importa la distribución configurada (`bare-docker`) y rechaza adoptar una distribución preexistente con el mismo nombre si falta `etc/config.json`.
   - Configura `/etc/wsl.conf` (`automount.root=/`), paquetes Docker + Compose + OpenRC + OpenSSL, e inicializa `data.vhdx` con etiqueta y formato ext4 solo cuando no existe (preservando discos existentes).
   - Genera CA y certificados mTLS cliente/servidor directamente en C# mediante `System.Security.Cryptography` (`RSA` + `CertificateRequest` + `X509Certificate2`), sin depender de scripts externos, y configura variables de entorno de usuario (`DOCKER_HOST`, `DOCKER_TLS_VERIFY`, `DOCKER_CERT_PATH`, `COMPOSE_CONVERT_WINDOWS_PATHS`).
   - Registra las tareas programadas y valida el arranque final ejecutando `hello-world`.

2. **Inicio, parada y reinicio (`LifecycleService`):**
   - `Start`: verifica distribución, adjunta `data.vhdx` en WSL, valida que el punto de montaje y etiqueta coincidan, detecta la IPv4 activa de Windows para actualizar `host-gateway-ips` en `daemon.json`, inicia OpenRC/Docker (reiniciándolo si cambió la IP del host) y espera disponibilidad del daemon.
   - `Stop`: detiene el proxy LAN y limpia reglas gestionadas antes de solicitar parada ordenada del daemon, o ejecuta `wsl --terminate` en modo forzado (`-Force`).
   - `Restart`: ejecuta `Stop` seguido de `Start`; si falla la parada, cancela el inicio.

3. **Inicio automático sin prompt UAC (`ScheduledTaskService`):**
   - `Enable` / `Disable`: administra la tarea programada al iniciar sesión con *Run with highest privileges* y demora configurable (`startupTask.delaySeconds`), apuntando al `.exe` actual. Así, cuando arranca con Windows, la app aparece en la bandeja del sistema sin volver a mostrar diálogo UAC.
   - Cambiar la política de inicio automático no inicia ni detiene el motor en ejecución.

4. **Actualización y desinstalación (`MaintenanceService`):**
   - `Update`: muestra versiones actuales, detiene el motor, exporta respaldo `.tar` en `runtime/backups` (salvo `-SkipBackup`), actualiza paquetes Alpine/Docker y reinicia el motor. Si falla el backup, cancela la actualización.
   - `Uninstall`: limpia tareas y reglas LAN, detiene el motor, desregistra la distribución y limpia certificados y variables de usuario administradas. Conserva `data.vhdx` y `etc/config.json` por defecto, eliminándolos solo bajo confirmación explícita o flags equivalentes (`-DeleteDockerData`, `-RemoveConfiguration`).

## Plan

- [x] Implementar `WslManager` y `VhdxManager` en `Eslinga.Core` (estado de distro, import/export, attach/mount, verificación de etiqueta ext4).
- [x] Implementar `CertificateService` nativo en C# para CA, certificado servidor y certificados cliente en `runtime/certs/client`.
- [x] Portar `InstallService` con progreso por etapas, verificación SHA256 de Alpine y manejo de reinicio pendiente (`3010`).
- [x] Portar `LifecycleService` (`Start`, `Stop`, `Restart`) con cálculo de `host-gateway-ips` y validación estricta de montaje de `data.vhdx`.
- [x] Portar `ScheduledTaskService` (`Enable`, `Disable`) y `MaintenanceService` (`Update` con backup `.tar`, `Uninstall` seguro).
- [x] Escribir pruebas de integración simuladas (mocks de `ProcessRunner`) para todas las rutas de error y preservación de datos.

## Test

- [x] Los 9 comandos equivalentes a `bwd.ps1` funcionan en modo CLI manteniendo compatibilidad con instalaciones existentes de `runtime/` y `etc/config.json` *(8 comandos de ciclo de vida/mantenimiento cableados en `CliDispatcher`; `expose` mantiene salida `2` hasta completar `004-native-lan-port-proxy-and-firewall`)*.
- [x] Si `data.vhdx` no puede montarse o su etiqueta no coincide, `Start` aborta antes de iniciar `dockerd` *(validado en `LifecycleServiceTests` y `WslAndVhdxTests`)*.
- [x] `Update` cancela sin modificar la distribución si falla la exportación `.tar` de respaldo *(validado en `MaintenanceServiceTests`)*.
- [x] `Uninstall` conserva `data.vhdx` y `etc/config.json` por defecto cuando no se solicita borrarlos *(validado en `MaintenanceServiceTests`)*.
- [x] La tarea programada registrada inicia el `.exe` elevado al iniciar sesión sin prompt UAC *(XML generado con `RunLevel=HighestAvailable`, `InteractiveToken`, `LogonTrigger` y ruta actual verificado en `ScheduledTaskServiceTests`)*.

## Notes

- La limpieza de `netsh` previa puede mantenerse de forma defensiva durante `Uninstall` para usuarios que actualicen desde la versión en PowerShell.
- Los mensajes internos y logs pasan a estar unificados con soporte claro de progreso para la UI y salida concisa en CLI.
- Implementación completada en `Eslinga.Core.Engine`:
  - `WslManager`, `VhdxManager`, `CertificateService`, `HostNetworkResolver`, `EnvironmentVariableService`, `DefensiveLanExposureBridge`, `ScheduledTaskService`, `LifecycleService`, `HttpAlpineReleaseClient`, `InstallService`, `MaintenanceService` y `DockerDaemonConfig` registrado en `EslingaJsonContext`.
  - `CliDispatcher` actualizado en `Eslinga.App` para `install`, `start`, `stop`, `restart`, `enable`, `disable`, `update` y `uninstall`.
  - `dotnet test -c Release`: 85/85 pruebas pasando; `dotnet publish` win-x64 Single-File (`eslinga.exe`, ~13.0 MB) compilado sin advertencias de trimming.

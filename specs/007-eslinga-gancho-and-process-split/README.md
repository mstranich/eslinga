---
status: complete
created: 2026-11-30
priority: high
tags:
- architecture
- daemon
- ipc
- security
- packaging
created_at: 2026-11-30T21:55:52.153110400Z
updated_at: 2026-12-01T00:42:21.429228200Z
completed_at: 2026-12-01T00:42:21.429228200Z
transitions:
- status: in-progress
  at: 2026-11-30T22:21:27.871977Z
- status: complete
  at: 2026-12-01T00:42:21.429228200Z
---
# Arquitectura multi-ejecutable: Eslinga.Cli, Eslinga.Gancho y Eslinga.Gui

> **Status**: complete · **Priority**: high · **Created**: 2026-11-30

## Overview

Reorganizar el ejecutable monolítico `Eslinga.App` en tres ejecutables pequeños y especializados dentro de `Eslinga.sln` compartiendo `Eslinga.Core`:

- `eslinga.exe` (`Eslinga.Cli`): puerta de entrada única por consola con subcomandos.
- `eslinga-gancho.exe` (`Eslinga.Gancho`): daemon elevado en segundo plano (sin GUI ni terminal) encargado del proxy LAN TCP/UDP, Windows Firewall, keepalive de la distro WSL2 y broker de comandos privilegiados vía IPC.
- `eslinga-gui.exe` (`Eslinga.Gui`): interfaz gráfica Avalonia ejecutada siempre como usuario estándar (`asInvoker`), sin requerir UAC ni reinicios durante la operación normal.

Depende de `001-csharp-core-config-and-packaging`, `002-engine-lifecycle-and-maintenance`, `004-native-lan-port-proxy-and-firewall`, `005-avalonia-tray-and-flyout-shell` y `006-avalonia-workbench-gui`.

### Problema que resuelve

1. **Ahorro de recursos y arranque limpio:** separar `Exe` (CLI sin Avalonia/Skia) de `WinExe` (GUI y daemon sin `FreeConsole()` ni consola fantasma).
2. **Transparencia del keepalive y ciclo de vida:** `eslinga-marco` usa Alpine con OpenRC (sin systemd); WSL2 apaga la distro ~8 s después de cerrarse las conexiones activas. Tener `eslinga-gancho.exe` como daemon explícito mantiene vivos tanto el motor como el reenvío LAN TCP/UDP aunque se cierre la GUI.
3. **Menos fricción UAC y mejor UX:** al concentrar los privilegios de administrador en `eslinga-gancho.exe`, la GUI corre siempre sin elevar (`asInvoker`), abre URLs en el navegador de forma nativa y evita crear un cuarto componente administrativo.

## Design

### Estructura de proyectos en `Eslinga.sln`

| Proyecto | Binario | Tipo | Privilegios | Responsabilidad |
| --- | --- | --- | --- | --- |
| `Eslinga.Core` | *(biblioteca)* | ClassLib | — | Config, WSL/VHDX, Docker mTLS, proxy TCP/UDP, Firewall COM, IPC, logging. |
| `Eslinga.Gancho` | `eslinga-gancho.exe` | `WinExe` | Elevado (Tarea Programada por usuario) | Keepalive WSL2, watcher Docker, proxy LAN TCP/UDP, Firewall y servidor IPC privilegiado. |
| `Eslinga.Cli` | `eslinga.exe` | `Exe` | `asInvoker` (UAC solo en bootstrap) | Puerta de entrada CLI (`install`, `start`, `stop [--all]`, `restart`, `status`, `enable`, `disable`, `expose`, `update`, `uninstall`, `gui`). |
| `Eslinga.Gui` | `eslinga-gui.exe` | `WinExe` | `asInvoker` | Tray, flyout y workbench Avalonia; delega acciones privilegiadas a `eslinga-gancho.exe` vía IPC. |

### `eslinga-gancho.exe` (Daemon elevado y broker IPC)

- **Ejecución:** Tarea Programada elevada única (`Eslinga Gancho`) bajo la cuenta del usuario propietario de WSL2, lanzada con `--startup` y sin `ExecutionTimeLimit`.
- **Funciones en segundo plano:**
  - Mantiene activa la conexión/sesión con el motor Docker dentro de la distro para evitar el apagado por inactividad de WSL2.
  - Ejecuta `LanExposureCoordinator` (TCP + UDP + reglas Windows Firewall con prefijo `"Eslinga - LAN exposure"`) y publica el snapshot actual de puertos LAN.
- **Canal IPC seguro (Named Pipe local):**
  - ACL de Windows (`PipeSecurity`) restringida exclusivamente al SID del usuario actual y Administradores (denegando `Everyone`, otros usuarios locales y red).
  - Lista blanca estricta de comandos tipados: `status`, `start`, `stop`, `restart`, `lan-snapshot`, `lan-resync`, `lan-clear`, `toggle-lan`, `toggle-autostart`, `update`, `shutdown-gancho`.

### `eslinga.exe` (Puerta de entrada CLI)

- Todos los flujos entran por `eslinga.exe <subcomando>`.
- `eslinga gui [--tray]` ubica y lanza `eslinga-gui.exe` en el mismo directorio.
- `eslinga stop --all` detiene el motor Docker y apaga `eslinga-gancho.exe`; `eslinga stop` detiene solo el motor manteniendo el servicio activo.
- Comandos privilegiados desde terminal no elevada delegan en `eslinga-gancho.exe` o solicitan UAC una sola vez para iniciarlo (`bootstrap`), capturando errores limpiamente sin stack trace.
- `eslinga status` informa `Servicio: running (eslinga-gancho.exe, PID ..., Elevated: ...)` o `stopped`.

### `eslinga-gui.exe` (Interfaz Avalonia sin elevar)

- Corre siempre como usuario estándar (`asInvoker`); el navegador y el portapapeles operan de forma nativa.
- **Experiencia transparente al salir (`Salir` en el menú del reloj):**
  - Cerrar la ventana (`X`) sigue minimizando a la bandeja.
  - Si el motor está **detenido**, `Salir` cierra la GUI de inmediato.
  - Si el motor o `eslinga-gancho.exe` siguen **activos**, muestra un diálogo claro con tres opciones: **Solo cerrar interfaz**, **Detener motor y salir** y **Cancelar**.

### Empaquetado elegido (Opción A)

- **Carpeta portable compartida (`dist\eslinga-win-x64\` vía `scripts\publish-portable.ps1`):** `eslinga.exe`, `eslinga-gancho.exe` y `eslinga-gui.exe` comparten el runtime `.NET 10` y `Eslinga.Core.dll` en un mismo directorio (`win-x64-portable.pubxml`).
- **Valores por defecto unificados (retrocompatibles con `etc/config.json` existentes):** distro `eslinga-marco`, tarea programada `"Eslinga Gancho"`, prefijo de Firewall `"Eslinga - LAN exposure"`.

## Plan

- [x] Definir el perfil de publicación elegido (Opción A: carpeta portable compartida `dist\eslinga-win-x64\`).
- [x] Reorganizar `Eslinga.sln` en `Eslinga.Core`, `Eslinga.Gancho`, `Eslinga.Cli`, `Eslinga.Gui` y `Eslinga.Tests` (retirando `Eslinga.App` y el workaround temporal de `StartDetached` keepalive).
- [x] Implementar protocolo IPC tipado + servidor/cliente Named Pipe con `PipeSecurity` restringida al SID del usuario actual en `Eslinga.Core`.
- [x] Implementar `Eslinga.Gancho` (`eslinga-gancho.exe`): host headless, ciclo de vida del motor, `LanExposureCoordinator` (TCP/UDP + Firewall), watcher/keepalive y registro en Tarea Programada elevada única `"Eslinga Gancho"`.
- [x] Adaptar `Eslinga.Cli` (`eslinga.exe`) con bootstrap UAC a `eslinga-gancho.exe`, delegación IPC, `stop --all`, línea `Servicio:` en `status` y subcomando `gui` lanzando `eslinga-gui.exe`.
- [x] Adaptar `Eslinga.Gui` (`eslinga-gui.exe`) como `WinExe` puro (`asInvoker`) consumiendo IPC del gancho e incorporando el diálogo transparente de salida de 3 opciones.
- [x] Actualizar perfiles de publicación (`win-x64-portable.pubxml`, `scripts/publish-portable.ps1`) y suite de pruebas unitarias.

## Test

- [x] Named Pipe rechaza comandos fuera de la lista blanca (`ExitCode 403`) y configura ACL limitada al SID del usuario actual sin `Everyone`.
- [x] `eslinga.exe` responde en consola sin dependencias de Avalonia, `eslinga gui [--tray]` enruta a `eslinga-gui.exe`, y `eslinga stop --all` envía `shutdown-gancho` con `stopEngine: true`.
- [x] `eslinga-gui.exe` ejecuta `start`, `stop`, `restart`, `lan-resync` y `toggle-lan` vía `eslinga-gancho.exe` sin disparar UAC.
- [x] Validado en vivo desde CLI (`start`, `status`, `stop`, `gui`) y suite `dotnet test Eslinga.sln -c Release` (**169/169 aprobadas**, 0 errores).

## Notes

- Reemplazó el keepalive temporal con `tail -f /dev/null` del commit WIP `a67fdc0`.
- La eliminación del subcomando obsoleto `expose` y las correcciones de mapeo/apertura de puertos observadas en la GUI pasan a la spec `008`.
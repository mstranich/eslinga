---
status: complete
created: 2026-12-01
priority: high
tags:
- cli
- networking
- ui
- bugfix
created_at: 2026-12-01T00:42:40.459262100Z
updated_at: 2026-12-01T20:05:02.844685500Z
completed_at: 2026-12-01T04:07:22.460031700Z
transitions:
- status: in-progress
  at: 2026-12-01T04:00:38.095862600Z
- status: complete
  at: 2026-12-01T04:07:22.460031700Z
- status: in-progress
  at: 2026-12-01T14:04:36.254254400Z
- status: complete
  at: 2026-12-01T14:09:35.732842400Z
- status: in-progress
  at: 2026-12-01T15:22:51.172026800Z
- status: complete
  at: 2026-12-01T15:27:06.723722500Z
- status: in-progress
  at: 2026-12-01T16:31:06.049053100Z
- status: complete
  at: 2026-12-01T20:05:02.844685500Z
---

# Retirar subcomando expose y corregir mapeo y apertura de puertos en GUI

> **Status**: planned · **Priority**: high · **Created**: 2026-12-01

## Overview

Retirar el subcomando obsoleto `expose` de `eslinga.exe` (ahora automatizado por `eslinga-gancho.exe`) y corregir los bugs detectados en el mapeo, visualización y apertura de puertos en `Eslinga.Gui`.

Depende de `004-native-lan-port-proxy-and-firewall`, `006-avalonia-workbench-gui` y `007-eslinga-gancho-and-process-split`.

## Design

### 1. Retiro del subcomando `expose` en `Eslinga.Cli`

- Quitar `expose` (y sus flags `--watch` / `--clear`) de `CliParser`, `CliDispatcher` y del texto `--help`.
- `eslinga-gancho.exe` continúa ejecutando `LanExposureCoordinator` de forma automática en segundo plano (y atendiendo resincronización/limpieza desde la pestaña `2 Puertos LAN` y el toggle del flyout).

### 2. Corrección de puertos locales vs LAN en `ContainersViewModel`

- **Problema:** en `1 Contenedores -> Puertos LAN` (ej. `servarr-jackett-1` publicado como `127.0.0.1:9117->9117`), `ContainersViewModel` usa siempre `LanAddress` (`192.168.1.2:9117`) para mostrar la dirección y omite los puertos ligados a `127.0.0.1` en `Abrir en navegador`, aunque la IP LAN `192.168.1.2` no los reenvía ni acepta conexiones para `9117`.
- **Solución:**
  - Respetar el `HostIp` real que informa Docker (`inspect` y listado): si es `0.0.0.0` o `::`, usar la IP LAN (`192.168.1.2`); si es loopback (`127.0.0.1` / `localhost` / `::1`), mostrar y abrir `http://127.0.0.1:<puerto>`.
  - Incluir los puertos HTTP enlazados a loopback en el botón/menú `Abrir en navegador` del contenedor y diferenciar claramente el alcance (`Local` vs `LAN`) en la vista de detalle.

### 3. Corrección de banner de permisos y apertura de puertos TCP no-HTTP

- **Banner obsoleto en `2 Puertos LAN`:** `LanPortsViewModel` calcula `ShowReadOnlyElevationHint` sin suscribirse a cambios de `TrayFlyoutViewModel.IsGanchoConnected`. Al conectarse con `eslinga-gancho.exe`, el cartel *"La sincronización activa de reenvío y firewall requiere permisos de administrador"* no desaparecía. Se debe notificar `ShowReadOnlyElevationHint` cada vez que cambie `IsGanchoConnected` o `ShowAdminBadge`.
- **Puertos TCP no-HTTP (ej. `51413/tcp` de `servarr-transmission-1`):** al hacer clic en `Abrir`, Edge intenta HTTP sobre un puerto binario de BitTorrent (`ERR_INVALID_HTTP_RESPONSE`). Evaluar e identificar puertos no-HTTP conocidos (o separar `Copiar` por defecto cuando no corresponde `http://`) / ofrecer comportamiento claro para evitar errores engañosos en el navegador.

### 4. Reenvío UDP hacia IP `eth0` de WSL 2 y relay local `127.0.0.1:<puerto>/udp`

- **Problema:** En WSL 2 (modo NAT), `wslrelay.exe` solo reenvía tráfico TCP sobre `127.0.0.1`, no UDP. `LanExposureCoordinator` apuntaba el upstream de `UdpPortForwarder` a `127.0.0.1`, por lo que ni la IP LAN (`192.168.1.2:<puerto>/udp`) ni `127.0.0.1:<puerto>/udp` alcanzaban a `docker-proxy` dentro de WSL 2.
- **Solución:**
  - `WslManager.GetDistroIpv4AddressAsync` resuelve la IPv4 de `eth0` de la distro WSL 2 (ej. `172.25.94.81`).
  - `LanExposureCoordinator` usa esa IP de WSL 2 como `targetAddress` para `UdpPortForwarder` en la IP LAN (re-enlazando automáticamente si cambia al reiniciarse WSL 2) y levanta además un relay local `127.0.0.1:<puerto>/udp -> <ip-wsl>:<puerto>` sin crear regla de Firewall para loopback.

## Plan

- [x] Retirar el subcomando `expose` de `Eslinga.Cli` (`CliParser.cs`, `CliDispatcher.cs`) y actualizar `CliTests.cs`.
- [x] Corregir resolución de `HostIp` (`Local` vs `LAN`) y `Abrir en navegador` en `ContainersViewModel.cs` (y su vista si corresponde).
- [x] Suscribir `LanPortsViewModel` a `TrayFlyoutViewModel.PropertyChanged` para actualizar `ShowReadOnlyElevationHint` al conectarse `eslinga-gancho.exe`.
- [x] Revisar y resolver la apertura HTTP (`Abrir`) para puertos TCP no-HTTP en `TrayFlyoutViewModel`, `ContainersViewModel` y `LanPortsViewModel`.
- [x] Corregir el destino upstream UDP en `LanExposureCoordinator` hacia la IP `eth0` de WSL 2 y agregar el relay local `127.0.0.1:<puerto>/udp`.
- [x] Agregar pruebas unitarias para puertos `127.0.0.1` vs `0.0.0.0`, actualización de `ShowReadOnlyElevationHint`, rechazo de `expose` y resolución/reenvío UDP en WSL 2.

## Test

- [x] `eslinga.exe --help` ya no lista `expose` y `CliParser.Parse(["expose"])` devuelve error claro.
- [x] Un contenedor publicado en `127.0.0.1:9117` muestra `127.0.0.1:9117` en su pestaña de puertos y habilita `Abrir en navegador` apuntando a `http://127.0.0.1:9117`.
- [x] Con `eslinga-gancho.exe` conectado y GUI sin elevar, `LanPortsViewModel.ShowReadOnlyElevationHint` es `false`.
- [x] `LanExposureCoordinator` enruta `UdpPortForwarder` hacia la IPv4 `eth0` de WSL 2, abre relay local `127.0.0.1:<puerto>/udp` y re-enlaza si cambia la IP de WSL 2.
- [x] `dotnet test Eslinga.sln -c Release` pasa al 100 % sin advertencias.

## Notes

- Capturas de referencia adjuntas por el usuario el 2026-11-30: `servarr-jackett-1` (`9117`), `2 Puertos LAN` mostrando el cartel de administrador con `eslinga-gancho.exe` conectado, y `192.168.1.2:51413` devolviendo `ERR_INVALID_HTTP_RESPONSE`.
- Implementación: se agregó `PortEndpointClassifier` en `Eslinga.Core.Networking` para unificar la resolución de alcance (`Local` vs `LAN`), la deduplicación dual-stack (`0.0.0.0` / `::`) y el filtrado de puertos TCP no-HTTP/no seguros en navegador (p. ej. `51413`, DBs, SSH, puertos bloqueados por Chromium) en `TrayFlyoutViewModel`, `ContainersViewModel` y `LanPortsViewModel`.
- Seguimiento (2026-12-01): se incluyeron puertos publicados en `127.0.0.1` dentro del flyout (`TrayFlyoutViewModel`), se mostraron puertos internos `EXPOSE` sin publicar (`IsInternalOnly`, p. ej. `servarr-flaresolverr-1`) en `ContainersViewModel`, se añadió la nota de alcance en `LanPortsView`, se limitó el watcher de `GanchoHost` a eventos de ciclo de vida (`start`/`die`/`stop`/`destroy`) corrigiendo la comparación `VariantFalse` en `FirewallManager`, y se ajustó `LanScopePolicyHint` con lenguaje claro mencionando `0.0.0.0` y `127.0.0.1`.
- Corrección UDP en WSL 2 (2026-12-01): `WslManager.GetDistroIpv4AddressAsync` (parseo C# puro de `ip -4 -o addr show scope global` vía `ParseDistroIpv4Address` sin `awk` ni comillas en shell) + `LanExposureCoordinator` (`udpTargetAddressResolver` y `_activeLoopbackUdpForwarders`) cableados en `Eslinga.Gancho/Program.cs` y `AvaloniaGuiShellHost.cs`.
- Corrección de Logs en GUI (2026-12-01): `ContainersViewModel` reconecta los streams de logs/métricas automáticamente al iniciar o reiniciar un contenedor seleccionado (`reattachStreams: true` y cambios de `IsRunning`) y respeta `Limpiar` mediante `SinceUnixSeconds` (`195/195` pruebas aprobadas).

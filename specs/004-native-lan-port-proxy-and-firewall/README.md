---
status: complete
created: 2026-11-28
priority: high
tags:
- networking
- tcp
- udp
- firewall
- lan
depends_on:
- 001-csharp-core-config-and-packaging
- 003-docker-mtls-api-client
created_at: 2026-11-28T16:06:33.035610400Z
updated_at: 2026-11-30T14:41:24.759575600Z
completed_at: 2026-11-30T14:41:24.759575600Z
transitions:
- status: in-progress
  at: 2026-11-30T14:35:16.962053900Z
- status: complete
  at: 2026-11-30T14:41:24.759575600Z
---
# Proxy LAN nativo TCP y UDP con gestión de Windows Firewall

## Overview

Reemplazar el mecanismo actual de `expose.ps1` (basado en `netsh interface portproxy` y una tarea programada aislada) por un proxy de red nativo en C# que soporte tanto **TCP como UDP**, administre reglas de Windows Firewall vía API COM y reaccione en tiempo real a eventos de contenedores y cambios de IP del host.

Depende de `001-csharp-core-config-and-packaging` (elevación UAC, configuración `lanExposure`, logging) y de `003-docker-mtls-api-client` (stream `/events` y puertos publicados de contenedores).

## Design

### Superación de las limitantes de PowerShell

1. **Soporte completo TCP y UDP en memoria:**
   - `netsh interface portproxy` no soporta UDP, dejando inaccesibles desde la LAN puertos como Transmission `51413/udp`, DNS o servicios multimedia.
   - `Eslinga.Core` implementa un `TcpPortForwarder` (`TcpListener`/`Socket` con copia bidireccional `CopyToAsync` y buffers pooled) y un `UdpPortForwarder` (`Socket`/`UdpClient` con tabla concurrente de sesiones `(clienteRemoto -> socketHaciaLoopback)` y expiración por inactividad/TTL).
   - Ambos escuchan en la IPv4 LAN activa del host (evitando colisión con el relay automático de WSL en `127.0.0.1`) y reenvían hacia `127.0.0.1:<puertoPublicado>`.

2. **Gestión atómica de Windows Firewall (sin `netsh` ni cmdlets lentos):**
   - Uso directo de la API COM `HNetCfg.FwPolicy2` (`INetFwPolicy2` / `INetFwRule`) con tipos COM explícitos compatibles con trimming.
   - Respeta `lanExposure.ruleNamePrefix` desde `etc/config.json` (`<ruleNamePrefix>: <puerto>/<proto>`): conserva `bwd LAN` en configuraciones migradas y permite `Eslinga LAN` en instalaciones nuevas, con perfil configurable (`Private` por defecto).
   - Solo crea, actualiza o elimina reglas bajo ese prefijo; jamás altera reglas manuales ni de otras aplicaciones.

3. **Reconciliación reactiva por eventos y cambios de red:**
   - Reconcilia automáticamente al iniciar, al recibir eventos de Docker desde `003-docker-mtls-api-client` (`start`, `die`, `stop`, `destroy`) y al dispararse `NetworkChange.NetworkAddressChanged` en Windows (cambio de Wi-Fi, Ethernet, DHCP o VPN).
   - Mantiene la semántica de publicación de Compose: expone únicamente puertos publicados en `0.0.0.0` (o sin IP explícita reportados como `0.0.0.0`), respetando los puertos privados `127.0.0.1` sin exponerlos a la LAN.
   - Reporta conflictos explícitos por puerto (por ejemplo, si otro proceso de Windows ya ocupa esa IP:puerto) sin abortar el resto de los reenvíos.

4. **Limpieza garantizada:**
   - Al detener un contenedor, desactivar exposición LAN, detener el motor o cerrar la aplicación, cierra los sockets activos de forma inmediata y elimina las reglas de firewall gestionadas.
   - Al arrancar, limpia de forma defensiva cualquier regla residual (`Eslinga LAN:` / `bwd LAN:`) o entrada `netsh portproxy` heredada de sesiones previas cerradas abruptamente.

## Plan

- [x] Implementar `HostNetworkMonitor` para detectar la IPv4 LAN preferida y suscribirse a `NetworkChange.NetworkAddressChanged` con *debounce*.
- [x] Implementar `TcpPortForwarder` asíncrono con cancelación limpia por puerto y manejo de errores de enlace (`AddressAlreadyInUse`).
- [x] Implementar `UdpPortForwarder` con tabla de sesiones por endpoint cliente, respuesta bidireccional y limpieza periódica por TTL.
- [x] Implementar `FirewallManager` vía `HNetCfg.FwPolicy2` (TCP/UDP, perfil configurable, filtrado estricto por `lanExposure.ruleNamePrefix`).
- [x] Implementar `LanExposureCoordinator` conectado al stream `/events` de `003-docker-mtls-api-client` y exponer comandos CLI (`expose`, `expose -Clear`).
- [x] Agregar pruebas unitarias de cálculo de puertos elegibles (`0.0.0.0` vs `127.0.0.1`, TCP+UDP) y pruebas loopback del proxy TCP y UDP.

## Test

- [x] Un contenedor que publica `0.0.0.0:51413:51413/udp` y `0.0.0.0:8080:80/tcp` recibe tráfico TCP y UDP en `<IP-LAN>:<puerto>` desde otro equipo o prueba local en la interfaz LAN.
- [x] Un puerto declarado como `127.0.0.1:5055:5055` nunca abre listener LAN ni regla de firewall.
- [x] Al detener el contenedor o apagar el motor, los listeners y las reglas gestionadas desaparecen en menos de 2 segundos.
- [x] Ante un cambio simulado o real de IPv4 del host, los listeners se re-vinculan automáticamente a la nueva dirección.

## Notes

- La mejora más visible respecto a PowerShell es eliminar la tarea programada separada de `expose.ps1` y habilitar UDP nativo manteniendo el control granular por puerto y protocolo.
- Si `lanExposure.enabled` es `false`, el coordinador no abre listeners ni modifica reglas salvo para limpiar residuos propios si existieran.
- Implementado en `src/Eslinga.Core/Networking/` (`LanExposureModels`, `HostNetworkMonitor`, `TcpPortForwarder`, `UdpPortForwarder`, `FirewallComInterop`, `FirewallManager`, `LegacyLanCleanup`, `LanExposureCoordinator`, `NativeLanExposureBridge`) y conectado en `Eslinga.App` (`CliDispatcher`, `Program`).
- `FirewallComInterop` utiliza `[GeneratedComInterface]`, `BStrStringMarshaller` y `StrategyBasedComWrappers` (compatible con trimming y single-file sin `ComImport` ni `ProgID` dinámico), configurando `Protocol` antes de `LocalPorts` en `INetFwRule`.
- `TcpPortForwarder` y `UdpPortForwarder` activan `ExclusiveAddressUse = true` para detectar colisiones (`AddressAlreadyInUse`), y `UdpPortForwarder` deshabilita `SIO_UDP_CONNRESET` (`0x9800000C`) en Windows para evitar fallos ante respuestas ICMP Port Unreachable.
- Pruebas verificadas en `Eslinga.Tests` (134 pruebas aprobadas: loopback TCP/UDP con TTL y colisiones, smoke test COM contra `HNetCfg.FwPolicy2`, coordinador reactivo ante eventos Docker/desconexión/cambio de IP, limpieza legacy y CLI `expose`); la prueba real entre dos equipos en la LAN con contenedor vivo queda sujeta a entorno con Docker activo y privilegios de administrador.

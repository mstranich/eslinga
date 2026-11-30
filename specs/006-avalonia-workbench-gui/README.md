---
status: complete
created: 2026-11-28
priority: medium
tags:
- ui
- avalonia
- containers
- logs
- settings
depends_on:
- 002-engine-lifecycle-and-maintenance
- 003-docker-mtls-api-client
- 004-native-lan-port-proxy-and-firewall
- 005-avalonia-tray-and-flyout-shell
created_at: 2026-11-28T16:06:33.174636500Z
updated_at: 2026-11-30T17:39:29.830938800Z
completed_at: 2026-11-30T17:39:29.830938800Z
transitions:
- status: in-progress
  at: 2026-11-30T17:31:29.489914400Z
- status: complete
  at: 2026-11-30T17:39:29.830938800Z
---
# Ventana principal Avalonia estilo Sidekick: contenedores, puertos y mantenimiento

## Overview

Implementar la ventana principal completa de **Eslinga** en Avalonia UI con estética plana, limpia y orientada a teclado inspirada en **Sidekick Docker**, accesible desde el flyout de `005-avalonia-tray-and-flyout-shell` para operar contenedores, inspeccionar logs en vivo, controlar puertos LAN TCP/UDP, ejecutar mantenimiento del entorno WSL y editar `etc/config.json`.

Depende de `002-engine-lifecycle-and-maintenance`, `003-docker-mtls-api-client`, `004-native-lan-port-proxy-and-firewall` y `005-avalonia-tray-and-flyout-shell`.

## Design

### Estructura general estilo Sidekick

- **Barra de título y pestañas superior:** título `Eslinga`, indicador `Admin` visible **únicamente** cuando la aplicación está elevada, `1 Contenedores`, `2 Puertos LAN`, `3 Motor y Mantenimiento`, `4 Configuración`, estado del motor e IP LAN y botón de minimizar a la bandeja.
- **Barra inferior de atajos:** formato compacto (`Eslinga v0.1`, sin mencionar frameworks internos ni versiones preliminares), atajos sensibles al contexto (`S: Stop`, `r: Restart`, `p: Pause`, `b: Abrir en navegador`, `c: Copiar logs`, `/: Filtrar`) y contador en vivo (`X/Y corriendo · N puertos LAN`).
- **Redacción orientada al usuario e i18n (ES / EN):** todos los textos están localizados en Español e Inglés y evitan jerga de implementación (`C#`, `COM`, `netsh`, `Avalonia`) o referencias redundantes de migración.

### Vistas principales

1. **Pestaña `Contenedores` (maestro-detalle):**
   - Panel izquierdo agrupado en `RUNNING` y `STOPPED` con estado de salud (`healthy`, `exited`) y tiempo de ejecución; actualización reactiva vía `003-docker-mtls-api-client`.
   - Panel derecho con sub-pestañas: `Logs` (visor virtualizado monoespaciado con filas alternadas, barra de filtro, toggle `exact`, auto-scroll y `Copiar`), `Puertos LAN`, `Stats` (CPU/RAM/Red en vivo), `Env`, `Config` y `Labels`.
   - Acciones directas sobre el contenedor seleccionado (`Start`, `Stop`, `Restart`, `Pause`, `Remove` con confirmación, abrir URL en navegador des-elevado).

2. **Pestaña `Puertos LAN`:**
   - Tabla en vivo alimentada por `004-native-lan-port-proxy-and-firewall` con contenedor origen, puerto interno, puerto externo, protocolo (**TCP / UDP**), dirección de escucha LAN, regla de Windows Firewall (`<ruleNamePrefix>: ...`) y estado del reenvío.
   - Acciones globales y por fila: `Resincronizar`, `Limpiar reglas`, `Abrir en navegador` (para puertos HTTP) y `Copiar dirección LAN`.

3. **Pestaña `Motor y Mantenimiento`:**
   - Resumen de `bare-docker/ext4.vhdx` y `data.vhdx` (ruta real, tamaño actual/máximo, estado de montaje y versiones de Docker/Alpine).
   - Flujos guiados de `002-engine-lifecycle-and-maintenance` con barra de progreso y consola de salida integrada: `Instalar / Reparar`, `Actualizar Alpine y Docker` (con checkbox de backup `.tar` previo activo por defecto) y `Desinstalar` (resaltando la preservación de `data.vhdx` salvo confirmación explícita).
   - Visor integrado de archivos `start.log` y `expose.log`.

4. **Pestaña `Configuración`:**
   - Selector de idioma de la interfaz (`Automático`, `Español`, `English`) y editor visual validado sobre `etc/config.json` (rutas, tamaño máximo al crear disco, autoinicio, exposición LAN, puerto TLS, opciones Alpine) con avisos claros sobre cuándo aplicar cambios requiere reiniciar el motor.

## Plan

- [x] Construir el shell de `MainWindow` con navegación por pestañas (`1`–`4`), tema claro/oscuro, indicador condicional `Admin` y barra inferior compacta localizada (`ES`/`EN`).
- [x] Implementar la vista maestro-detalle `ContainersView` con lista `RUNNING`/`STOPPED`, sub-pestañas y visor virtualizado de `Logs` con filtro `exact` y copia.
- [x] Implementar `LanPortsView` mostrando enlaces TCP/UDP activos, estado de Firewall y acciones de resincronización/limpieza con textos claros para el usuario.
- [x] Implementar `EngineMaintenanceView` con asistentes de instalación, actualización con backup y desinstalación segura más visor de logs del sistema.
- [x] Implementar `SettingsView` con selector de idioma (`Automático` / `Español` / `English`), validación de `etc/config.json` y avisos contextuales.
- [x] Verificar liberación de recursos al cerrar la ventana principal (manteniendo la app viva en la bandeja de `005-avalonia-tray-and-flyout-shell`).

## Test

- [x] Seleccionar contenedores en `RUNNING`/`STOPPED` cambia instantáneamente los logs, métricas y puertos sin bloquear el hilo de UI.
- [x] El filtro de logs soporta búsqueda incremental y coincidencia exacta con listas largas (>10.000 líneas) manteniendo fluidez mediante virtualización.
- [x] La pestaña `Puertos LAN` refleja en vivo el alta y baja de puertos TCP y UDP al iniciar o detener contenedores.
- [x] Cambiar el idioma en `Configuración` actualiza en caliente toda la ventana y el flyout entre Español e Inglés.
- [x] Al cerrar la ventana principal con `X`, la ventana se oculta/descarga y la aplicación continúa operativa en el tray sin pérdida de estado.

## Notes

- La pestaña `Contenedores` y las vistas de imágenes/volúmenes extensas se mantienen enfocadas en la operatividad diaria (inspección, logs, control rápido y puertos), dejando operaciones complejas de build o compose a `docker-compose.exe` y clientes externos.
- Implementado en `src/Eslinga.App/UI/Workbench/` (`MainWindow`, `WorkbenchViewModel`, `ContainersView`, `LanPortsView`, `EngineMaintenanceView`, `SettingsView`, `LogBufferAndFilter`), conectado a `TrayFlyoutViewModel` / `App` y verificado con `tests/Eslinga.Tests/WorkbenchTests.cs` (149/149 pruebas pasando).

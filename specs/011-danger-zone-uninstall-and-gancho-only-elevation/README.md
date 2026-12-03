---
status: complete
created: 2026-12-03
priority: medium
created_at: 2026-12-03T15:48:49.770563400Z
updated_at: 2026-12-03T18:24:09.040362300Z
completed_at: 2026-12-03T16:09:00.317836600Z
transitions:
- status: in-progress
  at: 2026-12-03T15:48:56.719730100Z
- status: complete
  at: 2026-12-03T16:09:00.317836600Z
---
# Danger Zone de desinstalación y elevación única vía Gancho

> **Status**: planned · **Priority**: medium · **Created**: 2026-12-03


## Overview

Reemplazar la tarjeta discreta de desinstalación y la auto-elevación de `eslinga-gui.exe` por una sección **Danger Zone** al estilo GitHub en Settings (con acceso directo desde Engine), un diálogo modal de confirmación claro, limpieza completa de artefactos de runtime y elevación unificada exclusivamente a través de `eslinga-gancho.exe`.

## Design

1. **Danger Zone + acceso directo**:
   - `SettingsView` incorpora una sección **Danger Zone** (borde rojo `#EF4444`, fondo rojizo suave) con el botón **"Desinstalar Eslinga"**.
   - `EngineMaintenanceView` queda en 2 columnas (`Instalar / Reparar` y `Actualizar`) y agrega un acceso directo hacia `Settings`.
2. **Diálogo modal de desinstalación**:
   - Lista explícitamente qué se eliminará (tareas programadas, reglas LAN, distribución WSL y su carpeta, certificados cliente, logs y variables de entorno).
   - Checkboxes: eliminar `data.vhdx` (desmarcado por defecto), eliminar `backups` (desmarcado por defecto), eliminar `config.json` (marcado por defecto) y confirmación explícita para habilitar el botón rojo.
3. **Limpieza completa en `MaintenanceService.UninstallAsync`**:
   - Elimina `paths.DistributionDirectory` directamente tras `wsl --unregister` (evitando raíces de disco o directorios del sistema).
   - Elimina certificados cliente (`ca.pem`, `cert.pem`, `key.pem`) y directorio si queda vacío.
   - Limpia `paths.Logs` en modo best-effort (ignorando archivos bloqueados por procesos en curso).
   - Elimina `paths.Backups` cuando `DeleteBackups` está habilitado.
4. **Elevación única vía `eslinga-gancho.exe`**:
   - La GUI nunca se auto-eleva (`eslinga-gui.exe`). Un helper compartido (`EnsureGanchoAvailableAsync`) verifica el Named Pipe de Gancho y, si no responde, solicita UAC para iniciar `eslinga-gancho.exe`.
   - Nuevo comando `GanchoCommands.Uninstall` manejado en `GanchoHost`.
5. **Flujo post-desinstalación**:
   - Envía `GanchoCommands.Shutdown`, cierra la ventana principal, oculta el ícono de bandeja y abre `FirstRunWizardWindow` (con config preservada o defaults; si se cancela/cierra, termina la aplicación).

## Plan

- [x] Mejorar `MaintenanceService.UninstallAsync`, `OperationModels` y `GanchoIpcModels`.
- [x] Manejar `GanchoCommands.Uninstall` en `Eslinga.Gancho`.
- [x] Unificar la elevación en toda la GUI vía `EnsureGanchoAvailableAsync` y retirar auto-elevación de `eslinga-gui.exe`.
- [x] Implementar Danger Zone en `SettingsView`, acceso directo en `EngineMaintenanceView` y diálogo `UninstallConfirmationDialog`.
- [x] Conectar la transición post-desinstalación hacia `FirstRunWizardWindow`.
- [x] Agregar pruebas unitarias y ejecutar `dotnet test` + `leanspec validate`.

## Test

- [x] Pruebas unitarias de `MaintenanceService.UninstallAsync` (carpeta distro externa, logs best-effort, certs, backups opcionales).
- [x] Pruebas unitarias de elevación únicamente vía Gancho y flujo de desinstalación en GUI.
- [x] `dotnet test` completo en verde y `leanspec validate` sin errores.
## Completion Notes

- Implementado y verificado con dotnet test: 205/205 pruebas superadas, 0 fallos, 0 omitidas.

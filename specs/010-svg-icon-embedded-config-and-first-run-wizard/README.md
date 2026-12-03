---
status: complete
created: 2026-12-03
priority: medium
created_at: 2026-12-03T13:21:34.783700500Z
updated_at: 2026-12-03T13:26:08.160726900Z
completed_at: 2026-12-03T13:26:08.160726900Z
transitions:
- status: in-progress
  at: 2026-12-03T13:21:42.394810700Z
- status: complete
  at: 2026-12-03T13:26:08.160726900Z
---

# Icono SVG, configuraciÃ³n embebida en AppData y asistente de primer inicio

> **Status**: in-progress · **Priority**: medium · **Created**: 2026-12-03

## Overview

1. Extraer el icono procedural del system tray (TrayIconGenerator.cs) a un archivo SVG reutilizable (src/Eslinga.Gui/Assets/eslinga-icon.svg).
2. Incorporar config.default.json como recurso embebido dentro de src/Eslinga.Core (retirando etc/config.default.json) y establecer %LOCALAPPDATA%\Eslinga como ubicación por defecto para configuración y datos de usuario.
3. Agregar un asistente de primer inicio en la GUI (FirstRunWizardWindow + FirstRunWizardViewModel) equivalente a eslinga install, permitiendo elegir carpeta de instalación/datos e instalar desde cero o recuperar desde un backup .vhdx.

## Design

- **Icono SVG**: src/Eslinga.Gui/Assets/eslinga-icon.svg con capas separadas (#badge, #sling-mark, #status-dot) fieles a la geometría y paleta de TrayIconGenerator.
- **Configuración embebida**: src/Eslinga.Core/Configuration/config.default.json embebido como Eslinga.Core.Configuration.config.default.json. ConfigStore.LoadDefaultsObject carga primero un override externo si existe, luego el recurso embebido y finalmente EslingaConfig.CreateDefault().
- **Rutas en AppData**: PathResolver.GetDefaultAppDataDirectory() resuelve %LOCALAPPDATA%\Eslinga (con fallback a ~/.eslinga). PathResolver.FindWorkspaceBaseDirectory() prioriza %LOCALAPPDATA%\Eslinga\etc\config.json, mantiene compatibilidad con etc\config.json en el árbol del ejecutable y por defecto devuelve %LOCALAPPDATA%\Eslinga.
- **Asistente de primer inicio (3 pasos)**: cuando !config.LoadedFromUserFile, App.OnFrameworkInitializationCompleted() abre FirstRunWizardWindow: (1) carpeta base de runtime y subcarpetas opcionales por separado, (2) disco data.vhdx nuevo (tamaño máximo) o recuperación de backup .vhdx, (3) verificación de dependencias Winget/CLI y configuración de Alpine WSL 2 para Docker Engine (CE). Persiste siempre %LOCALAPPDATA%\Eslinga\etc\config.json, ejecuta InstallService.InstallAsync y, si se cancela o cierra sin configurar, cierra la aplicación limpiamente.

## Plan

- [x] Extraer icono del system tray a src/Eslinga.Gui/Assets/eslinga-icon.svg
- [x] Mover etc/config.default.json a recurso embebido en src/Eslinga.Core/Configuration/config.default.json
- [x] Actualizar ConfigStore y PathResolver para defaults embebidos y %LOCALAPPDATA%\Eslinga
- [x] Implementar FirstRunWizardViewModel y FirstRunWizardWindow integrados en App y AvaloniaGuiShellHost
- [x] Actualizar pruebas y validar suite completa

## Test

- [x] dotnet test — 204/204 pruebas aprobadas (incluyendo LoadEmbeddedDefaultConfig_SucceedsWithoutExternalDefaultFile)

## Notes

- Se eligió %LOCALAPPDATA%\Eslinga en lugar de %APPDATA% (Roaming) porque el directorio de runtime aloja data.vhdx y la distribución WSL, que son archivos locales de gran tamaño.

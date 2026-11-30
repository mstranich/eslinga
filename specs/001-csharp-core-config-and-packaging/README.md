---
status: complete
created: 2026-11-28
priority: high
tags:
- csharp
- architecture
- packaging
- core
created_at: 2026-11-28T16:06:15.933682600Z
updated_at: 2026-11-28T19:39:32.717423400Z
completed_at: 2026-11-28T19:39:32.717423400Z
transitions:
- status: in-progress
  at: 2026-11-28T19:33:23.343917400Z
- status: complete
  at: 2026-11-28T19:39:32.717423400Z
---
# Arquitectura C# (.NET 10), configuración compatible y ejecutable portable

## Overview

Migrar la base de `bare-wsl-docker` desde PowerShell (`bwd.ps1` y `src/*.ps1`) hacia **Eslinga** (`eslinga.exe`), una solución en C# sobre .NET 10 que compila en un único ejecutable portable para Windows (`win-x64`) sin requerir instalación previa de .NET Runtime en los equipos destino.

Además de preservar la compatibilidad total con instalaciones existentes (`etc/config.json` con `schemaVersion: 1` y `runtime/` incluyendo `bare-docker`, `data.vhdx` y `certs/client`), este núcleo provee la infraestructura de privilegios UAC, des-elevación de procesos de usuario, instancia única y utilidades compartidas para el resto de la aplicación.

## Design

### Estructura de solución

La solución se organiza en tres proyectos principales:

    Eslinga.Core   -> Dominio, configuración, WSL, certificados, API Docker, proxy LAN y firewall
    Eslinga.App    -> Interfaz Avalonia (bandeja + ventana principal) y despachador CLI dual
    Eslinga.Tests  -> Pruebas unitarias y de integración sin dependencias de UI

### Ejecutable portable sin .NET Runtime

- Target `net10.0-windows` con publicación `win-x64` como **Self-Contained Single-File** (`PublishSingleFile=true`, `SelfContained=true`) compatible con *trimming* y preparado para serialización sin reflexión dinámica, generando `eslinga.exe`.
- Toda serialización JSON (configuración y modelos HTTP/Docker) utiliza `System.Text.Json` con *source generators* (`JsonSerializerContext`).
- Modo dual en el mismo `eslinga.exe`: sin argumentos inicia la interfaz residente en bandeja; con subcomandos (`install`, `start`, `stop`, `restart`, `enable`, `disable`, `expose`, `update`, `uninstall`, `status`) ejecuta el flujo CLI equivalente.

### Privilegios UAC y des-elevación segura

- El manifiesto de aplicación declara `requireAdministrator` porque `wsl --mount --vhd`, las reglas de Windows Firewall y las tareas programadas exigen token elevado.
- Se ejecuta en la sesión del usuario (no como `LocalSystem`) porque las distribuciones WSL 2 pertenecen al perfil/SID del usuario activo.
- Para acciones que abren recursos interactivos (navegador web hacia un servicio publicado, explorador de archivos o terminal del usuario), `Eslinga.Core` implementa un lanzador des-elevado mediante el token del shell de escritorio (`explorer.exe` / `IShellDispatch2`) para evitar abrir aplicaciones externas con privilegios de administrador.

### Configuración compatible (`etc/config.json`)

- Mantiene compatibilidad 100% hacia atrás con `schemaVersion: 1` de `etc/config.default.json` y `etc/config.json` existentes (incluyendo `bare-docker`, `data.vhdx` y `certs/client`).
- Completa propiedades faltantes con valores predeterminados y resuelve rutas relativas tomando el directorio `etc/` como base, no el directorio de trabajo actual.
- Valida valores obligatorios y expone mensajes accionables sin sobrescribir ni migrar identidades personalizadas sin confirmación.

### Infraestructura transversal

- **Instancia única e IPC:** `Mutex` global por usuario + canal nombrado local para reenviar comandos o enfocar la ventana/flyout de la instancia residente cuando el usuario vuelve a abrir `eslinga.exe`.
- **Ejecutor de procesos:** abstracción asíncrona para `wsl.exe`, `winget.exe` y herramientas del sistema con timeout, cancelación y captura separada de stdout/stderr.
- **Logging:** escritura rotativa en `runtime/logs/` (`start.log`, `expose.log`, `app.log`) y salida estructurada hacia consola o UI.

## Plan

- [x] Crear solución .NET 10 (`Eslinga.sln`, `Eslinga.Core`, `Eslinga.App`, `Eslinga.Tests`) y perfil de publicación `win-x64` Self-Contained Single-File para `eslinga.exe`.
- [x] Implementar manifiesto UAC (`requireAdministrator`), detector de elevación y lanzador de procesos des-elevado para navegador/carpetas/terminal.
- [x] Implementar carga, validación, completado por defecto y guardado atómico de `etc/config.json` con `JsonSerializerContext`.
- [x] Implementar abstracciones de `ProcessRunner`, instancia única + IPC y sistema de logging unificado en `runtime/logs/`.
- [x] Agregar pruebas unitarias de resolución de rutas relativas, merge con `config.default.json` y validación de `schemaVersion`.

## Test

- [ ] `dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true` produce un único `.exe` funcional en una máquina o sandbox sin .NET Runtime instalado *(compilado y empaquetado como único `eslinga.exe` de ~11.1 MB con manifiesto UAC embebido; pendiente smoke-test en VM limpia sin .NET Runtime)*.
- [x] Al leer un `etc/config.json` parcial o inexistente, las rutas relativas se resuelven respecto de `etc/` y coinciden con la estructura actual de `runtime/`.
- [ ] El lanzador des-elevado abre URLs en el navegador con token estándar (no elevado) desde un proceso ejecutado con UAC *(validado con mocks en `SecurityTests`; pendiente smoke-test interactivo bajo UAC elevado)*.
- [x] `dotnet test` pasa al 100% para los casos de configuración, argumentos CLI e IPC *(52/52 pruebas pasando en Release)*.

## Notes

- Avalonia funciona de forma confiable con `SelfContained` + `PublishSingleFile`; el *trimming* agresivo se validará en conjunto con los controles elegidos para no recortar XAML/bindings necesarios.
- Si el usuario ejecuta `eslinga.exe` autenticado en el prompt UAC con una cuenta administradora distinta a su sesión de escritorio, se debe advertir que las distribuciones WSL pertenecen al perfil del usuario que ejecuta el proceso (`ElevationService.CheckDesktopSessionUserMatch`).
- Implementación completada en `Eslinga.Core`, `Eslinga.App` y `Eslinga.Tests`:
  - Configuración AOT/trim-safe (`EslingaConfig`, `EslingaJsonContext`, `CompactEslingaJsonContext`, `PathResolver`, `ConfigValidator`, `ConfigStore`) sin reflexión JSON (`JsonSerializerIsReflectionEnabledByDefault=false`).
  - Seguridad UAC (`ElevationService`, `DeElevatedProcessLauncher`, `NativeMethods` con `[LibraryImport]`).
  - Infraestructura (`ProcessRunner`, `SingleInstanceCoordinator`, `EslingaLogger`, `RotatingFileLogSink`, `ConsoleLogSink`).
  - Shell CLI dual (`ConsoleHost`, `CliParser`, `CliDispatcher` con soporte `--kebab-case` y `-PascalCase`, `PlaceholderGuiShellHost`).

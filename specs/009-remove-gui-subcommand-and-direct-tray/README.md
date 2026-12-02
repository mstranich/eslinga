---
status: complete
created: 2026-12-02
priority: medium
tags:
- cli ui ux
created_at: 2026-12-02T01:29:36.049376800Z
updated_at: 2026-12-02T01:33:29.851215400Z
completed_at: 2026-12-02T01:33:29.851215400Z
transitions:
- status: in-progress
  at: 2026-12-02T01:32:03.404909100Z
- status: complete
  at: 2026-12-02T01:33:29.851215400Z
---
# Retirar subcomando gui y soportar lanzamiento directo con --tray

> **Status**: planned · **Priority**: medium · **Created**: 2026-12-02

## Overview

Retirar el subcomando redundante `gui` de `eslinga.exe` y `eslinga-gui.exe`. Al ejecutar `eslinga.exe` sin argumentos (incluyendo doble clic desde el Explorador de Windows) se abre directamente la interfaz gráfica (`eslinga-gui.exe`), y el flag `--tray` (`-Tray`) se acepta directamente en la raíz (`eslinga.exe --tray`, opcionalmente junto a `--config <path>`).

Depende de `007-eslinga-gancho-and-process-split`.

## Design

### 1. `Eslinga.Cli/CliParser.cs`

- Eliminar `"gui"` de `SupportedCommands` y de `AllowedFlagsByCommand`.
- Cuando `args.Length == 0`, retornar `CliParseResult(CliMode.Gui, Command: null, new CliOptions())`.
- Cuando `command is null` y solo se pasaron `--tray` (`-Tray`) y/o `--config` (`-Config`) —sin flags pertenecientes a otros subcomandos CLI—, retornar `CliParseResult(CliMode.Gui, Command: null, new CliOptions { ConfigPath = configPath, Tray = tray })`.
- Rechazar con `CliMode.Error`:
  - `eslinga gui` como comando desconocido (`Unknown command 'gui'...`).
  - `--tray` (`-Tray`) combinado con cualquier subcomando CLI (por ejemplo, `eslinga start --tray`).
  - `--tray` (`-Tray`) combinado con flags de otros subcomandos (por ejemplo, `eslinga --tray --force`).
- Actualizar `GetUsageText()`:
  - Mostrar `eslinga.exe [--tray]` en `Usage` para abrir la ventana principal (o solo la bandeja con `--tray`).
  - Quitar `gui` de `Commands` y de `Command options`.
  - Documentar `--tray, -Tray` como opción de lanzamiento de la UI en la raíz.

### 2. `Eslinga.Cli/CliDispatcher.cs`

- Actualizar el mensaje fallback del caso `CliMode.Gui` (línea 97) para no mencionar `eslinga gui` (indicar que la interfaz gráfica debe lanzarse mediante `eslinga.exe` sin subcomandos o con `--tray`).

### 3. `Eslinga.Gui/Program.cs`

- Quitar el descarte especial del token `"gui"` en `TryExtractGuiStartupArgs` (líneas 30-33) para que `eslinga-gui.exe` solo acepte `--tray` / `-Tray`, `--config` / `-Config` y `--elevated-action`.

### 4. `README.md`

- Reemplazar `.\eslinga.exe gui --tray` por `.\eslinga.exe --tray`.
- Retirar la fila `gui` de la tabla de comandos.

## Plan

- [x] Retirar el subcomando `gui` de `Eslinga.Cli/CliParser.cs` y permitir lanzamiento directo con `eslinga.exe`, `eslinga.exe --tray` (`-Tray`) y `eslinga.exe --config <path>`.
- [x] Actualizar texto de ayuda (`GetUsageText`) y mensaje fallback en `Eslinga.Cli/CliDispatcher.cs`.
- [x] Eliminar el manejo del token `"gui"` en `Eslinga.Gui/Program.cs` (`TryExtractGuiStartupArgs`).
- [x] Actualizar pruebas unitarias en `tests/Eslinga.Tests/CliTests.cs`, `GanchoIpcTests.cs` y `TrayFlyoutTests.cs`.
- [x] Actualizar `README.md` para reflejar `eslinga.exe [--tray]` sin el subcomando `gui`.

## Test

- [x] `eslinga.exe` (sin argumentos / doble clic) resuelve a `CliMode.Gui` con `Tray = false` y lanza `eslinga-gui.exe`.
- [x] `eslinga.exe --tray` y `eslinga.exe -Tray` (con o sin `--config`) resuelven a `CliMode.Gui` con `Tray = true`.
- [x] `eslinga.exe gui` devuelve `CliMode.Error` (comando desconocido) y `eslinga.exe --help` no lista `gui`.
- [x] `eslinga.exe start --tray` y `eslinga.exe --tray --force` devuelven `CliMode.Error`.
- [x] `Eslinga.Gui.Program.TryExtractGuiStartupArgs(["gui"], ...)` devuelve `false` y con `["--tray"]` devuelve `true`.
- [x] `dotnet test Eslinga.sln -c Release` pasa al 100 %.

## Notes

- Propuesta surgida tras completar `007-eslinga-gancho-and-process-split`: al quedar `eslinga.exe` como lanzador unificado de CLI y UI, el subcomando `gui` resulta redundante frente al lanzamiento directo por doble clic y el flag `--tray`.
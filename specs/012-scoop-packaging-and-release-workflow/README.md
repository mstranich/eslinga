---
status: complete
created: 2026-12-03
priority: medium
created_at: 2026-12-03T18:39:51.965026600Z
updated_at: 2026-12-03T18:41:35.832414400Z
completed_at: 2026-12-03T18:41:35.832414400Z
transitions:
- status: in-progress
  at: 2026-12-03T18:39:52.033443Z
- status: complete
  at: 2026-12-03T18:41:35.832414400Z
---
# Empaquetado para Scoop y workflow de releases

> **Status**: in-progress · **Priority**: medium · **Created**: 2026-12-03

## Overview

Publicar Eslinga en Scoop (usando el mismo repositorio `mstranich/eslinga` como bucket) con releases automatizadas en GitHub Actions al empujar tags `v*`, siguiendo el mismo modelo que `mstranich/coquena`.

## Design

- **Licencia**: `MIT License` (`Copyright © 2026 Maximiliano Stranich.`) en la raíz del repositorio y copiada dentro del paquete distribuido.
- **Manifiesto Scoop (`bucket/eslinga.json`)**:
  - `bin`: `["eslinga.exe", "eslinga-gui.exe"]` (mantiene `eslinga-gancho.exe` junto a ambos sin shim en `PATH`).
  - `shortcuts`: `[["eslinga-gui.exe", "Eslinga"]]` para el Menú Inicio.
  - `notes`: informa que los datos (`config.json`, distro WSL, `data.vhdx`, certs, backups, logs) persisten en `%LOCALAPPDATA%\Eslinga`, fuera del directorio administrado por Scoop.
  - `checkver: "github"` y `autoupdate` usando `eslinga-$version-win-x64.zip` y `SHA256SUMS`.
- **Script `scripts/publish-portable.ps1`**:
  - Acepta parámetro opcional `-Version` para propagar `-p:Version=$Version`.
  - Limpia `*.pdb` del directorio de salida y copia `LICENSE`.
- **Workflow `.github/workflows/release.yml`**:
  - Dispara en push de tags `v*`.
  - `tests` (`windows-latest`): compila y ejecuta `dotnet test Eslinga.sln -c Release --no-build`.
  - `package` (`windows-latest`): ejecuta `scripts/publish-portable.ps1 -OutputDir out -Version $version`, smoke test `eslinga.exe --help` y empaqueta `eslinga-$version-win-x64.zip`.
  - `release` (`ubuntu-latest`): genera `SHA256SUMS` y publica la GitHub Release con `gh release create` (prerelease si la versión contiene `-`).
  - `scoop` (`ubuntu-latest`, solo estables): actualiza `bucket/eslinga.json` en `main` con versión, URL y hash SHA-256 reales.

## Plan

- [x] Crear spec en LeanSpec y marcar `in-progress`
- [x] Crear `LICENSE` (MIT)
- [x] Actualizar `scripts/publish-portable.ps1`
- [x] Crear `bucket/eslinga.json`
- [x] Crear `.github/workflows/release.yml`
- [x] Actualizar `README.md` con instrucciones de Scoop y licencia
- [x] Validar empaquetado local, JSON y tests
- [x] Publicar primer release con tag `v0.1.0`

## Test

- [x] `Get-Content bucket\eslinga.json -Raw | ConvertFrom-Json` valida JSON sin errores
- [x] `.\scripts\publish-portable.ps1 -Version 0.1.0` genera bundle con `LICENSE` y sin `*.pdb`, y `eslinga.exe --help` retorna 0
- [x] `dotnet test Eslinga.sln -c Release` pasa al 100% (205/205)

## Notes

- Tag inicial: `v0.1.0` (en línea con `Directory.Build.props`).

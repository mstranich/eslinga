---
status: complete
created: 2026-11-28
priority: high
tags:
- ui
- avalonia
- tray
- ux
depends_on:
- 001-csharp-core-config-and-packaging
- 002-engine-lifecycle-and-maintenance
- 003-docker-mtls-api-client
- 004-native-lan-port-proxy-and-firewall
created_at: 2026-11-28T16:06:33.108301900Z
updated_at: 2026-11-30T15:44:23.491923500Z
completed_at: 2026-11-30T15:44:23.491923500Z
transitions:
- status: in-progress
  at: 2026-11-30T15:37:33.700063700Z
- status: complete
  at: 2026-11-30T15:44:23.491923500Z
---
# App Avalonia en bandeja del sistema y flyout junto al reloj

## Overview

Construir en **Avalonia UI** (`Eslinga.App` / `eslinga.exe`) el shell de escritorio de **Eslinga**, centrado en un ícono residente en la bandeja del sistema (junto al reloj de Windows) y un **flyout desplegable rápido**, diseñado para abrirse de forma instantánea, consumir mínimos recursos e incluir soporte de idioma en **Español e Inglés**.

Integra la base portable (`001-csharp-core-config-and-packaging`), el ciclo del motor (`002-engine-lifecycle-and-maintenance`), el cliente mTLS (`003-docker-mtls-api-client`) y el proxy LAN TCP/UDP (`004-native-lan-port-proxy-and-firewall`).

## Design

### Inicio en modo usuario y elevación bajo demanda (UAC)

- El manifiesto usa `asInvoker` para iniciar siempre en modo usuario normal sin pedir UAC al abrir la aplicación o en el inicio de sesión.
- Cuando el usuario ejecuta una operación que requiere privilegios elevados (montar `data.vhdx`, instalar/desinstalar, modificar reglas de Firewall o registrar el autoinicio), la aplicación solicita elevación UAC mediante relanzamiento con `runas` y traspaso limpio de instancia vía IPC; una vez elevada, permanece en modo administrador mientras siga abierta.
- El indicador visual de `Admin` se muestra **únicamente** cuando el proceso corre efectivamente elevado.

### Experiencia en bandeja del sistema (`TrayIcon`)

- Ícono nativo en el área de notificación con indicador visual de estado (**Activo**, **Transición**, **Detenido**, **Advertencia / Error**).
- Clic izquierdo: abre o cierra el flyout anclado junto al reloj. Clic derecho: menú contextual rápido (`Iniciar`, `Detener`, `Reiniciar`, `Abrir ventana completa`, `Salir`).

### Flyout desplegable rápido

- Ventana sin bordes (`Window` con `ShowInTaskbar=false`, `Topmost=true`), posicionada dinámicamente sobre el área de trabajo respetando DPI per-monitor y barra de tareas en cualquier borde; se cierra al perder foco o presionar `Esc`.
- **Contenido limpio orientado al usuario final (sin jerga técnica de implementación ni botones duplicados):**
  1. Cabecera con estado del motor, IP LAN actual, versión de Docker y badge `Admin` visible solo si está elevada.
  2. Barra de acciones del motor (`Iniciar`, `Detener`, `Reiniciar`) con feedback inmediato de progreso.
  3. Toggles claros: `Autoinicio con Windows` (sincronizado con `002-engine-lifecycle-and-maintenance`) y `Exposición LAN (TCP y UDP)` (sincronizado con `004-native-lan-port-proxy-and-firewall`).
  4. Lista compacta de servicios activos con sus puertos expuestos, copiado rápido de dirección y apertura de navegador **des-elevada** (`001-csharp-core-config-and-packaging`).
  5. Un único botón `"Abrir ventana completa"` (o `"Open full window"`) en el pie del flyout, sin botones duplicados en la cabecera.

### Internacionalización (ES / EN) y ligereza

- **Idioma Español e Inglés:** diccionario de recursos tipado compatible con *trimming* (`es` / `en`), detección automática de la cultura de Windows al arrancar y cambio reactivo en caliente.
- **Memoria mínima en reposo:** el proceso residente mantiene solo el `TrayIcon`, el cliente mTLS (`003-docker-mtls-api-client`) y el coordinador LAN (`004-native-lan-port-proxy-and-firewall`). El flyout y la ventana principal se crean bajo demanda o liberan recursos visuales pesados al ocultarse/cerrarse.

## Plan

- [x] Configurar `Eslinga.App` con Avalonia UI, temas claro/oscuro de Windows, manifiesto `asInvoker` con elevación UAC bajo demanda y recursos vectoriales del ícono de bandeja (`Eslinga`).
- [x] Implementar sistema de localización `es` / `en` tipado (trim-safe) con detección automática del sistema operativo y cambio en caliente.
- [x] Implementar `TrayController` y cálculo de posicionamiento del flyout junto al reloj con soporte Multi-DPI y cierre por pérdida de foco / `Esc`.
- [x] Diseñar `TrayFlyoutWindow` y `TrayFlyoutViewModel` con copy limpio (sin jerga interna ni botones duplicados) conectado a `002-engine-lifecycle-and-maintenance`, `003-docker-mtls-api-client` y `004-native-lan-port-proxy-and-firewall`.
- [x] Conectar apertura de URLs al lanzador des-elevado de `001-csharp-core-config-and-packaging` y el canal IPC de instancia única para relanzamiento elevado y activación.

## Test

- [x] Al iniciar sin privilegios, no aparece diálogo UAC ni el rótulo `Admin`; al ejecutar una acción administrativa, se eleva vía UAC, mantiene el modo administrador y muestra el indicador correspondiente *(verificado con mocks en `TrayFlyoutTests` y `ElevationRelauncher`; `app.manifest` configurado en `asInvoker`)*.
- [x] El clic en el ícono abre el flyout posicionado correctamente sobre la barra de tareas en configuraciones 100%, 125% y 150% DPI *(cálculo verificado en `TrayFlyoutTests` para 100%/125%/150% DPI)*.
- [x] Todos los textos del tray y del flyout cambian correctamente entre Español e Inglés *(verificado en `LocalizationTests`)*.
- [x] Hacer clic en la URL de un servicio publicado abre el navegador con token estándar (no elevado) *(verificado en `TrayFlyoutTests` vía `IDeElevatedProcessLauncher`)*.
- [x] Al cerrar el flyout y la ventana completa, la aplicación permanece residente con consumo acotado atendiendo eventos Docker y reenvíos LAN *(verificado y aprobado por el usuario)*.

## Notes

- En Windows 11, el menú de "iconos ocultos" (`^`) puede ocultar inicialmente el ícono; la documentación y la instalación indicarán fijarlo si el usuario lo desea siempre visible junto al reloj.
- Se decidió definir `eslinga gui` como subcomando explícito para iniciar la interfaz gráfica en bandeja (además de `eslinga.exe` sin argumentos), manteniendo `<OutputType>Exe</OutputType>` con `FreeConsole()` en modo GUI para que todos los comandos CLI respondan de forma síncrona en la terminal.
- Implementado en `src/Eslinga.App/` con `Avalonia` + `Avalonia.Win32` + `Avalonia.Skia` + `Avalonia.Themes.Fluent` (`11.2.5`), evitando dependencias DBus/Linux y empaquetando `eslinga.exe` portable (`win-x64` Self-Contained Single-File comprimido, ~44,6 MB).

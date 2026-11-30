---
status: planned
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
updated_at: 2026-11-28T16:06:33.108301900Z
---

# App Avalonia en bandeja del sistema y flyout junto al reloj

## Overview

Construir en **Avalonia UI** (`Eslinga.App` / `eslinga.exe`) el shell de escritorio de **Eslinga**, centrado en un ícono residente en la bandeja del sistema (junto al reloj de Windows) y un **flyout desplegable rápido**, diseñado para abrirse de forma instantánea y consumir mínimos recursos mientras corre en segundo plano con permisos UAC.

Integra la base portable (`001-csharp-core-config-and-packaging`), el ciclo del motor (`002-engine-lifecycle-and-maintenance`), el cliente mTLS (`003-docker-mtls-api-client`) y el proxy LAN TCP/UDP (`004-native-lan-port-proxy-and-firewall`).

## Design

### Experiencia en bandeja del sistema (`TrayIcon`)

- Ícono nativo de Avalonia en el área de notificación con indicador visual de estado:
  - **Activo** (motor saludable y mTLS conectado)
  - **Transición** (iniciando, deteniendo o actualizando)
  - **Detenido** (WSL/Docker apagado)
  - **Advertencia / Error** (fallo de montaje `data.vhdx`, conflicto de puerto LAN o error de daemon)
- Clic izquierdo: abre o cierra el flyout anclado junto al reloj. Clic derecho: menú contextual nativo rápido (`Iniciar motor`, `Detener motor`, `Reiniciar`, `Abrir ventana completa`, `Salir`).

### Flyout desplegable rápido

- Ventana sin bordes (`Window` con `ShowInTaskbar=false`, `Topmost=true`), posicionada dinámicamente sobre el área de trabajo respetando DPI per-monitor y barra de tareas en cualquier borde; se cierra automáticamente al perder foco o presionar `Esc`.
- **Contenido compacto y accionable:**
  1. Cabecera con estado del motor, badge `Admin (UAC)`, IP LAN actual y versión de Docker.
  2. Barra de acciones del motor (`Iniciar`, `Detener`, `Reiniciar`) con feedback inmediato de progreso.
  3. Toggles rápidos: `Autoinicio al iniciar sesión` (sincronizado con `002-engine-lifecycle-and-maintenance`) y `Exposición LAN TCP+UDP` (sincronizado con `004-native-lan-port-proxy-and-firewall`).
  4. Lista compacta de contenedores activos con sus puertos LAN expuestos (incluyendo UDP), acción de copiar URL LAN y abrir servicio en el navegador de forma **des-elevada** (`001-csharp-core-config-and-packaging`).
  5. Botón prominente para abrir la ventana completa de trabajo.

### Ligereza, estética y rendimiento

- **Estética plana estilo Sidekick:** tipografía nítida, bordes finos de 1px, alto contraste y soporte automático para tema oscuro y claro de Windows (`RequestedThemeVariant`).
- **Memoria mínima en reposo:** el proceso residente mantiene solo el `TrayIcon`, el cliente mTLS (`003-docker-mtls-api-client`) y el coordinador LAN (`004-native-lan-port-proxy-and-firewall`). El flyout y la ventana principal se crean bajo demanda o liberan recursos visuales pesados al ocultarse/cerrarse.
- **Notificaciones no intrusivas:** alertas breves ante cambios de IP LAN, conflictos de puerto o finalización de operaciones largas.

## Plan

- [ ] Configurar `Eslinga.App` con Avalonia UI, soporte de temas claro/oscuro de Windows y recursos vectoriales del ícono de bandeja por estado (`Eslinga`).
- [ ] Implementar `TrayController` y cálculo de posicionamiento del flyout junto al reloj con soporte Multi-DPI y cierre por pérdida de foco / `Esc`.
- [ ] Diseñar `TrayFlyoutWindow` y `TrayFlyoutViewModel` conectados al estado del motor (`002-engine-lifecycle-and-maintenance`), contenedores (`003-docker-mtls-api-client`) y puertos (`004-native-lan-port-proxy-and-firewall`).
- [ ] Conectar apertura de URLs de servicios al lanzador des-elevado de `001-csharp-core-config-and-packaging` y portapapeles para copiar direcciones LAN.
- [ ] Conectar el canal IPC de instancia única para desplegar el flyout o enfocar la ventana si se vuelve a lanzar el `.exe`.

## Test

- [ ] El ícono aparece en la bandeja del sistema al iniciar desde la tarea programada de autoinicio sin mostrar diálogo UAC.
- [ ] El clic en el ícono abre el flyout posicionado correctamente sobre la barra de tareas en configuraciones 100%, 125% y 150% DPI.
- [ ] Hacer clic en la URL de un servicio publicado abre el navegador con token estándar (no elevado).
- [ ] Al cerrar el flyout y la ventana completa, la aplicación permanece residente con un consumo de memoria acotado y sigue atendiendo eventos Docker y reenvíos LAN.

## Notes

- En Windows 11, el menú de "iconos ocultos" (`^`) puede ocultar inicialmente el ícono; la documentación y la instalación indicarán fijarlo si el usuario lo desea siempre visible junto al reloj.

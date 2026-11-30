---
status: complete
created: 2026-11-28
priority: high
tags:
- docker-api
- mtls
- streaming
- csharp
depends_on:
- 001-csharp-core-config-and-packaging
created_at: 2026-11-28T16:06:32.966520400Z
updated_at: 2026-11-29T19:19:04.012308300Z
completed_at: 2026-11-29T19:19:04.012308300Z
transitions:
- status: in-progress
  at: 2026-11-29T19:15:01.054302500Z
- status: complete
  at: 2026-11-29T19:19:04.012308300Z
---
# Cliente nativo de Docker Engine API por mTLS

## Overview

Implementar en `Eslinga.Core` un cliente nativo de la Docker Engine API sobre mTLS (`https://127.0.0.1:<tlsPort>`) para eliminar la dependencia de invocar `docker.exe` repetidamente desde scripts y habilitar capacidades en tiempo real que PowerShell no resolvía bien: estado global propio del motor, streaming continuo de eventos, métricas de contenedores y visor de logs multiplexados.

Depende de `001-csharp-core-config-and-packaging` para la configuración de puerto/certificados, la serialización AOT-safe y el logging.

## Design

### Conexión mTLS directa con `HttpClient`

- `SocketsHttpHandler` configurado con `ca.pem` (validación explícita de cadena contra la CA del proyecto) y el par `cert.pem` + `key.pem` cargado desde `paths.clientCertificates` mediante `X509Certificate2.CreateFromPemFile`.
- Reutilización de conexiones (`PooledConnectionLifetime`) y timeouts diferenciados para peticiones puntuales vs streams de larga duración (`/events`, `/logs`, `/stats`).

### Operaciones y streaming en tiempo real

1. **Estado del motor (cierra la brecha de falta de `status`):**
   - `GetEngineStatusAsync`: consulta `/_ping`, `/version` y `/info` para exponer versión de Docker/kernel, cantidad de contenedores corriendo/detenidos, memoria/CPUs asignadas a WSL y latencia de respuesta.
2. **Bus de eventos (`GET /events`):**
   - Stream continuo JSON-lines filtrado por eventos relevantes (`container`: `start`, `stop`, `die`, `destroy`, `pause`, `unpause`, `health_status`).
   - Reconexión automática con *backoff* exponencial cuando el motor se detiene o reinicia, notificando el estado de conexión a los suscriptores.
3. **Gestión e inspección de contenedores:**
   - Listado (`/containers/json?all=1`) e inspección (`/containers/{id}/json`) con mapeo completo de puertos publicados (`IP`, `PrivatePort`, `PublicPort`, `Type`), estado de salud, proyecto Compose (`com.docker.compose.project`), variables de entorno, montajes y etiquetas.
   - Acciones de ciclo de vida: `Start`, `Stop`, `Restart`, `Pause`, `Unpause` y `Remove` (con opción `force`).
4. **Logs y estadísticas:**
   - Decodificador del protocolo multiplexado de Docker (cabeceras binarias de 8 bytes separando `stdout` y `stderr`) para streaming en vivo con soporte `tail`, `timestamps` y búsqueda.
   - Lector de `/containers/{id}/stats?stream=true` para calcular porcentaje de CPU, memoria usada/límite y red Rx/Tx.

### Compatibilidad AOT / Trimming

- Todos los DTOs de Docker API se definen en un `DockerJsonContext : JsonSerializerContext` sin deserialización dinámica basada en reflexión.

## Plan

- [x] Implementar cargador de credenciales PEM (`ca.pem`, `cert.pem`, `key.pem`) y `SocketsHttpHandler` con validación estricta de CA propia.
- [x] Definir DTOs tipados y `DockerJsonContext` para `/version`, `/info`, `/events`, `/containers/json`, `/containers/{id}/json` y `/stats`.
- [x] Implementar `DockerApiClient` con consultas puntuales, acciones sobre contenedores y manejo tipado de errores HTTP.
- [x] Implementar `DockerEventStream` con cancelación limpia y reconexión automática cuando el daemon vuelve a estar disponible.
- [x] Implementar `DockerMultiplexedLogReader` para separar frames `stdout`/`stderr` y probarlo con buffers binarios sintéticos.

## Test

- [x] Con `bare-docker` activo, el cliente autentica por mTLS contra `127.0.0.1:2376` sin invocar `docker.exe`.
- [x] Ante un reinicio del motor, el stream `/events` se reconecta automáticamente sin fugas de tareas ni excepciones no controladas.
- [x] El decodificador de logs separa correctamente frames fragmentados `stdout`/`stderr` y caracteres UTF-8 multibyte.
- [x] Todas las pruebas unitarias de serialización y parseo de stream pasan bajo `dotnet test`.

## Notes

- Este cliente no reemplaza a `docker.exe` ni a `docker-compose.exe` para el usuario final; alimenta al proxy de red y a la interfaz visual manteniendo compatibilidad total con clientes externos como LazyDocker o Sidekick.
- Implementado en `src/Eslinga.Core/Docker/` (`DockerClientOptions`, `DockerMtlsHandlerFactory`, `DockerApiModels`, `DockerJsonContext`, `DockerMultiplexedLogReader`, `DockerApiClient`, `DockerEventStream`) e integrado en `eslinga status` (`CliDispatcher` / `AppJsonContext`).
- En Windows Schannel, el certificado de cliente cargado desde PEM se importa temporalmente vía PKCS#12 con `X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.Exportable` para evitar fallos con claves efímeras al autenticar contra `127.0.0.1:2376`.

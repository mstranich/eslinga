# Diseño funcional

Describe el comportamiento observable de la aplicación a partir del [manual de usuario](../user-guide/README.md) y contrastado con el código. No prescribe módulos internos, contratos de comunicación, clases de código ni una interfaz futura. «Entorno» es el sistema aislado del motor; «datos» son las imágenes, contenedores, volúmenes y metadatos conservados por separado.

| Diagrama | Pregunta que resuelve |
| --- | --- |
| [Casos de uso](01-casos-de-uso.puml) | ¿Qué administra la aplicación y qué se hace mediante clientes externos? |
| [Límite funcional](02-componentes.puml) | ¿Qué responsabilidades pertenecen al administrador, a la aplicación y al motor? |
| [Ámbitos y recursos](03-despliegue.puml) | ¿Dónde están los datos, qué se respalda y qué conexiones existen? |
| [Instalación](04-actividad-instalacion.puml) | ¿Qué decisiones se toman ante datos existentes, requisitos pendientes o reinicio? |
| [Ciclo del motor](05-actividad-ciclo-motor.puml) | ¿Cuándo se conserva, reinicia o rechaza el inicio del motor? ¿Qué hace cada parada? |
| [Red local](07-secuencia-red.puml) | ¿Qué eventos cambian accesos y qué diferencia hay entre sincronizar, seguir y limpiar? |
| [Mantenimiento](08-actividad-mantenimiento.puml) | ¿Qué puede interrumpir la actualización y qué conserva o borra la desinstalación? |
| [Conceptos](09-clases-conceptuales.puml) | ¿Qué recursos persistentes y relaciones necesita reconocer el administrador? |
| [Inicio automático](10-actividad-autoinicio.puml) | ¿Qué cambia la política y qué permanece en ejecución? |

Cada comportamiento tiene una representación principal: las actividades describen decisiones; la secuencia de red describe un escenario temporal específico. No se repite el inicio como una secuencia entre supuestos módulos internos. Las recomendaciones de diagnóstico y los recorridos de clientes externos permanecen en el manual.

## Reglas que no requieren un flujo

| Tema | Comportamiento o límite |
| --- | --- |
| Configuración local | Los valores faltantes se completan con predeterminados; se exige una versión admitida. Esto no recupera identidades personalizadas perdidas. |
| Rutas relativas | Se resuelven desde la ubicación de configuración. Cambiar una ruta o identidad no mueve ni renombra recursos. |
| Capacidad y credenciales | La capacidad se utiliza al crear almacenamiento; la vigencia al generar credenciales. Editarlas no redimensiona ni renueva recursos existentes. |
| Aplicación de cambios | La demora exige volver a registrar el inicio automático. Editar la configuración no actualiza conexiones persistidas ni seguimientos que ya se ejecutan. Conservar identificadores de recursos hasta limpiarlos. |
| Conexión de clientes | Destino y credenciales se preparan para el usuario. Una sesión nueva recibe los valores persistidos. Preparar la herramienta de credenciales no activa su uso para registros de imágenes. |
| Datos compartidos | Los montajes se declaran en el proyecto del usuario. Su traducción de rutas permite acceder a archivos del anfitrión; no los incorpora al respaldo del entorno. |
| Acceso al anfitrión | El contenedor debe declarar la asociación del nombre del anfitrión. La aplicación destino debe escuchar en una dirección alcanzable y tener acceso de red permitido. La dirección se determina al iniciar el motor. |
| Diagnóstico | Inicio y seguimiento de red disponen de registros; otras operaciones ofrecen salida de consola. No existe historial estructurado de operaciones ni consulta global propia de estado. |
| Resultado de una operación | Un fallo posterior al inicio puede dejar el motor activo. Sincronizar y listar puertos elegibles no garantiza que todos sean accesibles. No hay recuperación automática. |
| Alcance | No hay funciones propias para restaurar, trasladar datos, redimensionar discos existentes o renovar automáticamente credenciales. Los clientes administran contenedores y sus políticas de reinicio. |

Los nombres concretos de comandos, parámetros, mensajes, ubicaciones y requisitos de plataforma se consultan en el manual. La documentación funcional conserva decisiones y restricciones observadas sin fijar la tecnología de la migración.

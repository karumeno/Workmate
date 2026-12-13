[简体中文](README.md) · [English](README.en.md) · **Español**

# Workmate | Una IA que detecta tareas y adelanta el trabajo

La IA puede redactar un recordatorio en segundos. Pero ¿quién se da cuenta el jueves por la tarde de que aún falta una oferta que debe llegar el viernes?

**Creemos que, en el futuro, la IA detectará las tareas pendientes y empezará a prepararlas sin esperar a que alguien se lo pida.** Al sentarte a trabajar, tendrás a mano los correos pertinentes, los documentos de respaldo y un primer borrador. Tú decidirás qué hacer y qué enviar.

Por eso estamos desarrollando Workmate, un espacio de trabajo local para gestionar el correo en Windows. Las tareas que más fácilmente se nos pasan por alto son, a menudo, las que ni siquiera se nos ocurre encargar a un asistente de IA.

## Imagina que abres Workmate el jueves por la tarde

El lunes pediste a tres proveedores que enviaran sus ofertas antes del mediodía del viernes. Uno abrió un hilo nuevo. Otro adjuntó un documento escaneado. El tercero contestó con una sola palabra, «Recibido».

Este ejemplo ficticio ilustra el resumen que queremos que Workmate te prepare.

> **Ofertas para el viernes a mediodía · Dos gestiones pendientes**
>
> | Proveedor | Qué indican los correos y adjuntos | Próximo paso sugerido |
> | --- | --- | --- |
> | A | La oferta incluye transporte, carga y descarga. | Incorporarla al cuadro comparativo. |
> | B | Una nota al pie del documento escaneado indica que la carga y la descarga se cobran aparte. | Pedir esos importes antes de comparar los totales. |
> | C | Confirmó la recepción el martes. En los correos posteriores aún no aparece la oferta. | Enviar hoy un recordatorio para que tenga tiempo de responder. |
>
> **Para tu revisión** — un cuadro comparativo, un borrador para pedir aclaraciones a B y otro para recordar el plazo a C.

Los tres proveedores han respondido. Solo uno ha dado un precio completo. Esa diferencia importa a la hora de elegir. Puedes volver a los mensajes y documentos originales, comprobar los importes y decidir si conviene ampliar el plazo o negociar otras condiciones.

## De L2 a L3: ¿quién detecta la próxima tarea?

Inspirándonos en los niveles de conducción autónoma, proponemos cinco niveles de automatización del trabajo de oficina. La diferencia está en quién detecta la tarea, quién la prepara y quién decide.

| Nivel | Forma de trabajo | Ejemplo con las ofertas |
| --- | --- | --- |
| L1 | Asistencia informativa | Pides a la IA que te explique una condición de la oferta. |
| L2 | Asistencia en tareas | Reúnes las ofertas y pides a la IA que las compare y redacte recordatorios. |
| **L3** | **Automatización condicional** | **La IA hace el seguimiento de tu solicitud, detecta los datos que faltan y prepara la comparativa y los borradores para que los apruebes.** |
| L4 | Automatización avanzada | La IA envía recordatorios rutinarios dentro de los límites que has autorizado y te consulta las excepciones. |
| L5 | Automatización completa | La IA identifica la necesidad, toma decisiones y realiza el trabajo de principio a fin. |

**Workmate se centra en el paso de L2 a L3.** Tú indicas qué proyectos tienes a tu cargo, qué compromisos quieres seguir y en qué situaciones necesitas un aviso. Un correo nuevo, un plazo que se acerca o una petición sin respuesta pueden poner en marcha la preparación del trabajo. Las personas se encargan de enviar los mensajes, dar las aprobaciones y entregar los documentos finales.

## ¿Por qué empezar por el correo?

La solicitud del lunes puede estar en la carpeta de enviados, el cambio del miércoles en una respuesta y las condiciones definitivas en la última página de un adjunto. Al reunir esas piezas, la IA dispone del contexto necesario para identificar qué ha cambiado y a quién le toca actuar.

- **Quien lleva el asunto** puede empezar el día con una lista breve de decisiones pendientes. Al preparar el informe semanal, tiene a mano la solicitud original, los compromisos y las pruebas de entrega.
- **Quien dirige el equipo** puede detectar a tiempo dónde se ha atascado un proyecto y consultar los documentos que tiene autorización para ver.
- **El equipo** puede convertir lo aprendido en una pauta reutilizable. «Comprobar si el precio incluye la carga y la descarga» también le servirá a la siguiente persona que gestione una oferta.

## Qué puedes hacer hoy con Workmate

1. **Recuperar el contexto.** Sincroniza un buzón o importa correos locales. Consulta las conversaciones por tema e hilo de respuestas. Instala el reconocimiento óptico de caracteres (OCR) para buscar texto en documentos escaneados.
2. **Programar la revisión del correo.** Autoriza a un asistente de IA y programa revisiones periódicas para detectar tareas, reuniones y plazos. Selecciona **为我追踪** (Hacer seguimiento) en un correo para que el asistente compruebe los avances en las próximas revisiones.
3. **Encargar un documento.** Selecciona **AI处理** (Procesar con IA) y escribe, por ejemplo, «Compara las ofertas, señala los gastos que faltan y redacta un correo para cada proveedor». Workmate encarga la tarea a WorkBuddy. En **AI 工作清单** (Lista de tareas de IA) puedes consultar el progreso, revisar el resultado y descargar los archivos.

La revisión periódica requiere un asistente autorizado y una programación. Hoy tú solicitas cada comparativa o borrador. Nuestro objetivo es que el asistente los prepare automáticamente cuando se cumplan las condiciones que hayas definido.

## Primeros pasos

En Windows x64, con el SDK de .NET 8 instalado, ejecuta este comando en PowerShell desde la carpeta raíz del repositorio.

```powershell
dotnet run --project src/Workmate.App -- --data-root "$env:LOCALAPPDATA\WorkmateDemo" --port 9393
```

Abre el [espacio de trabajo local](http://127.0.0.1:9393/) e importa un correo de prueba. La [guía de compilación](SOURCE_PACKAGE_README.md) y las [instrucciones de configuración](docs/首次设置与任务中心.md), en chino, explican cómo instalar los componentes opcionales y configurar el buzón.

## Datos y licencia

Workmate guarda los correos y adjuntos en la carpeta local que elijas. La sincronización opcional en la nube transmite paquetes cifrados. Un asistente externo autorizado puede procesar el contenido que recibe a través de sus herramientas. Revisa sus permisos antes de darle acceso a documentos de trabajo.

El código propio de Workmate se distribuye bajo la [licencia MIT](LICENSE). Los componentes de terceros conservan sus respectivas licencias.

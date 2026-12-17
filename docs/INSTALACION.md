# Instalación y componentes

## Estado de 3.53.0

No hay un instalador ni un portable 3.53.0 publicado en GitHub. El portable verificado durante la auditoría es una entrega local y no se adjuntó a esta integración. La etiqueta `v3.24.0` corresponde a una versión anterior; no la uses como sustituto de 3.53.0.

Para probar el código, clona este repositorio y sigue los pasos de compilación de la raíz. Se necesita Windows x64, PowerShell y el SDK de .NET 10.0.404 fijado en `global.json`. Las pruebas locales confirmaron que el portable de auditoría incluye .NET 10.0.15 en cliente, puente MCP y MgtLive; esto no constituye un paquete público descargable.

## Requisitos para una futura publicación

- Validar la publicación en un Windows limpio, incluidos los prerrequisitos nativos y la instalación completa.
- Completar la regresión MCP heredada, incluida la cancelación, y resolver la disponibilidad del paquete runtime.
- Probar en Ryzen 7320U, Ryzen 5300U y hardware híbrido.
- Resolver o documentar una decisión de aceptación para la limitación crítica de exportación PRPROJ con grupos de vínculo superpuestos.
- Adjuntar artefactos, manifiestos, sumas y fuentes de terceros verificadas según [publicación](PUBLICACION.md).

Prometheus requiere permisos de escritura para el proyecto, recursos y cachés. No sobrescribas proyectos ni elimines sus carpetas de assets para actualizar. Conserva una copia de los proyectos antes de abrirlos con una versión nueva.

No hay cookies, sesiones web ni cuentas preconfiguradas. Las cookies son opcionales y se configuran en Ajustes → Descargas web. Los vídeos restringidos pueden requerir una cuenta autorizada; no se ofrece una autenticación universal del navegador.

[Alcance y limitaciones](LIMITACIONES.md)

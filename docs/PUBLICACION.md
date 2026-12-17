# Estado de publicación de Prometheus 3.53.0

La integración de código 3.53.0 en `main` no es una publicación estable ni binaria. No se creó una etiqueta `v3.53.0`, no se publicó un release y no se adjuntó ningún instalador, portable, archivo ZIP o dependencia. El único paquete verificado de esta versión pertenece a la auditoría local; no hay una URL pública de descarga.

La rama `release/3.31.0`, la etiqueta `v3.31.0` y los releases existentes se conservan sin cambios. No descargues el instalador 3.24.0 esperando que contenga código 3.53.0.

Antes de una futura publicación binaria:

1. Resolver el bloqueo crítico de exportación PRPROJ con clips incluidos en varios grupos de vínculo, o documentar una decisión de aceptación y el impacto para los usuarios.
2. Corregir y ejecutar completamente la prueba MCP heredada, incluidas rutas FFmpeg/FFprobe, preparación de marcas, exportación y cancelación.
3. Probar en Windows limpio y en Ryzen 7320U, Ryzen 5300U y hardware híbrido.
4. Preparar y verificar los artefactos, sus fuentes de terceros, manifiestos y sumas; probar la descarga completa desde un entorno limpio.
5. Actualizar `docs/release-readiness.json` con la evidencia de esa publicación. La publicación automatizada debe permanecer deshabilitada mientras `public_binary_release_ready` sea `false`.

El código y los archivos de licencia permanecen en el repositorio. La inclusión de fuentes y avisos en una futura distribución debe seguir [procedencia y fuentes](FUENTES_TERCEROS.md), el [manifiesto de componentes](../tools/Installer/RuntimeLock.json) y el inventario [de licencias](../licenses/TERCEROS.md).

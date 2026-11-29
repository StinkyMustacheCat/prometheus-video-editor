# Publicación de Prometheus 3.24.0

La rama `release/3.24.0` y las etiquetas `v3.24.0` y `runtime-v3.24.0` apuntan al mismo commit. La compilación se distribuye como preliminar. La prueba de esta versión en 7320U, 5300U y equipos híbridos continúa pendiente.

1. Publica primero [los componentes de instalación](https://github.com/StinkyMustacheCat/prometheus-video-editor/releases/tag/runtime-v3.24.0). Adjunta los paquetes `.tar.gz` fijados en el inventario del instalador, los dos ZIP de fuentes de terceros, su manifiesto y sus sumas. yt-dlp se descarga directamente de su proveedor en GitHub.
2. Verifica tamaños y SHA-256 remotos y prueba el instalador completo en una ubicación limpia. Publica después [Prometheus 3.24.0](https://github.com/StinkyMustacheCat/prometheus-video-editor/releases/tag/v3.24.0) con `Prometheus-3.24.0-Setup.exe`, su manifiesto y sus sumas.

El código de Prometheus y el del instalador quedan en el repositorio. El EXE incluye también una copia comprimida del árbol del commit. Los avisos se instalan junto al producto y las fuentes correspondientes de terceros se ofrecen junto a las dependencias. [Procedencia y fuentes](FUENTES_TERCEROS.md) · [Manifiesto de componentes](../tools/Installer/RuntimeLock.json)

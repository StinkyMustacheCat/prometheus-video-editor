# Prometheus 3.53.0

Editor de vídeo no lineal para Windows, con cliente Avalonia, composición Direct3D 11, gráficos MGT en vivo y automatización local mediante MCP.

**Estado:** línea de desarrollo integrada para revisión; no es una declaración de estabilidad ni una publicación binaria. La exportación PRPROJ tiene una limitación crítica conocida cuando un clip pertenece a varios grupos de vínculo. [Alcance y limitaciones](docs/LIMITACIONES.md) · [Estado de publicación](docs/PUBLICACION.md)

El nombre histórico `Prometheus.V2.sln` se conserva para compilar las fuentes. La versión del código es 3.53.0.

## Funciones

- Edición multipista de vídeo, audio, imágenes y textos; vínculos, grupos, velocidad y fotogramas clave.
- Subtítulos con transcripción Whisper y estilos animados MGT; máscaras de forma y SAM 2.1.
- Seguimiento SAM y transcripción Whisper con progreso y cancelación en una ventana propia.
- Composiciones MGT HTML/CSS/JavaScript en vivo con CEF y texturas compartidas Direct3D 11.
- Descarga web con yt-dlp, calidad configurable y cookies de navegador opcionales.
- Exportación H.264/HEVC en MP4, ProRes 422/4444 en MOV y audio WAV; el uso de GPU depende del códec y el hardware.
- MCP local para consultar y editar el montaje, analizar medios e intercambiar XML/PRPROJ con Premiere.
- Ajustes de almacenamiento para revisar uso de disco, limpiar cachés reconocidas y pausar el prerender automático.

## Uso

No hay un binario 3.53.0 publicado en GitHub. No descargues el instalador 3.24.0 esperando que contenga esta versión. Consulta [instalación](docs/INSTALACION.md) para compilar desde el código y [MCP](docs/MCP.md) para la automatización local.

La auditoría local del portable 3.53.0 verificó extracción y hashes, 661 pruebas .NET, 3 pruebas Python y seis flujos funcionales, incluido un proyecto sintético en Premiere Pro 2024. No completó el ensayo MCP heredado ni pruebas en Windows limpio, Ryzen 7320U/5300U o equipos híbridos. Estos resultados no certifican estabilidad general. [Detalle y límites](docs/LIMITACIONES.md)

## Compilación y pruebas

Con el SDK .NET 10.0.404 requerido y PowerShell, ejecuta `./Build.ps1`. El SDK se fija en `global.json` y los paquetes NuGet mediante `packages.lock.json`. Para incluir multimedia e IA se indican sus carpetas a `-ToolsDirectory` y `-RuntimeDirectory`; consulta [publicación](docs/PUBLICACION.md) antes de redistribuir. `./Test.ps1` ejecuta las pruebas unitarias sin abrir ni cerrar la ventana del editor.

La prueba de ProRes por Vulkan figura en [Pendientes](docs/PENDIENTES.md).

## Licencias

Prometheus: **GPL-3.0-or-later**, Copyright (C) 2026 Nicolas & Prometheus Contributors. Sin garantía. [Texto completo](LICENSE).

Cada dependencia mantiene su licencia. No se aplica la GPL de Prometheus a todos los archivos del paquete. [Inventario y avisos](licenses/TERCEROS.md), [inventario detallado](licenses/components.json) y [fuentes de terceros](docs/FUENTES_TERCEROS.md).

FFmpeg utiliza una compilación GPLv3 o posterior. El ejecutable combinado de yt-dlp incluye componentes bajo GPLv3 o posterior aunque el proyecto yt-dlp use Unlicense. SAM 2.1 usa Apache-2.0; las fuentes Inter conservan OFL-1.1. Las bibliotecas NVIDIA tienen sus propios términos.

El uso de descargas, modelos y medios requiere los permisos correspondientes sobre ese contenido. Las cookies personales, proyectos de prueba y credenciales no forman parte de la entrega.

Repositorio: https://github.com/StinkyMustacheCat/prometheus-video-editor

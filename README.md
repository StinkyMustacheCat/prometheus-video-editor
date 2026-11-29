# Prometheus 3.24.1

Editor de vídeo no lineal para Windows, con cliente Avalonia, composición Direct3D 11, gráficos MGT en vivo y automatización local mediante MCP.

El nombre histórico `Prometheus.V2.sln` se conserva para compilar las fuentes. La versión del programa es 3.24.1.

## Funciones

- Edición multipista de vídeo, audio, imágenes y textos; vínculos, grupos, velocidad y fotogramas clave.
- Subtítulos con transcripción Whisper y estilos animados MGT; máscaras de forma y SAM 2.1.
- Seguimiento SAM y transcripción Whisper con progreso y cancelación en una ventana propia. La edición se pausa hasta que termine el cálculo o la cancelación.
- Composiciones MGT HTML/CSS/JavaScript en vivo con CEF y texturas compartidas Direct3D 11; doce transiciones GPU incluidas.
- Descarga web con yt-dlp, calidad configurable y cookies de navegador opcionales.
- Exportación H.264/HEVC en MP4, ProRes 422/4444 en MOV y audio WAV. ProRes y algunas tareas de decodificación usan CPU; no se promete un flujo enteramente en GPU.
- MCP local con consulta del montaje, edición evaluada antes de aplicarse, análisis y exportación.
- Guardado, recuperación de sesión, historial del proyecto y avisos de tareas que requieren atención.

## Uso

El instalador disponible sigue siendo `Prometheus-3.24.0-Setup.exe`; esta actualización de código 3.24.1 no incluye un binario nuevo. El instalador incluye el editor con .NET 10.0.15 y descarga de GitHub SAM, Whisper y yt-dlp. El código de la versión queda comprimido dentro de la instalación. [Instalación](docs/INSTALACION.md) · [MCP](docs/MCP.md) · [Alcance](docs/LIMITACIONES.md)

Esta entrega reúne la base NVIDIA 3.19.10 y la adaptación AMD APU 3.21.2. En **Ajustes → Procesamiento** se muestra el hardware y se elige el motor de cada función. Automático conserva CUDA en NVIDIA, selecciona DirectML para SAM en Radeon y utiliza Whisper CPU INT8 en equipos sin CUDA. En Radeon, el seguimiento combina el codificador de imagen en GPU y la propagación temporal de SAM en CPU; no es un seguimiento completamente acelerado. H.264 y HEVC utilizan el adaptador del compositor, mediante Media Foundation/NVENC en NVIDIA o AMF en AMD, con respaldo CPU en modo automático. Una elección manual que falla se informa al usuario.

La edición 3.24.0 se validó en Ryzen 9 3900 / RTX 3060. La versión 3.24.1 actualiza las pruebas de humo MCP; no cambia esa validación física. Los Ryzen 7320U y 5300U y los equipos híbridos requieren una prueba física. [Procesamiento y comprobaciones](docs/PROCESAMIENTO_3_22.md)

Para guardar un informe del adaptador Direct3D 11, ejecuta `Prometheus.Client.exe --graphics-diagnostics diagnostico.json`. En **Ajustes → Procesamiento → Probar rendimiento**, puedes medir el compositor y aplicar una recomendación de calidad y refresco. La calidad y el refresco se guardan como preferencias del monitor, independientes de la resolución de exportación.

## Compilación

Con el SDK de .NET 10.0.404 y PowerShell, ejecuta `./Build.ps1`. El SDK se fija en `global.json` y los paquetes NuGet mediante `packages.lock.json`. Para incluir multimedia e IA se indican sus carpetas a `-ToolsDirectory` y `-RuntimeDirectory`; las fuentes correspondientes se publican junto con los binarios, según [publicación](docs/PUBLICACION.md). `./Test.ps1` ejecuta las pruebas sin abrir ni cerrar la ventana del editor.

La prueba de ProRes por Vulkan figura en [Pendientes](docs/PENDIENTES.md).

## Licencias

Prometheus: **GPL-3.0-or-later**, Copyright (C) 2026 Nicolas & Prometheus Contributors. Sin garantía. [Texto completo](LICENSE).

Cada dependencia mantiene su licencia. No se aplica la GPL de Prometheus a todos los archivos del paquete. [Inventario y avisos](licenses/TERCEROS.md), [inventario detallado](licenses/components.json) y [fuentes de terceros](docs/FUENTES_TERCEROS.md).

FFmpeg utiliza una compilación GPLv3 o posterior. El ejecutable combinado de yt-dlp incluye componentes bajo GPLv3 o posterior aunque el proyecto yt-dlp use Unlicense. SAM 2.1 usa Apache-2.0; las fuentes Inter conservan OFL-1.1. Las bibliotecas NVIDIA tienen sus propios términos.

El uso de descargas, modelos y medios requiere los permisos correspondientes sobre ese contenido. Las cookies personales, proyectos de prueba y credenciales no forman parte de la entrega.

Repositorio: https://github.com/StinkyMustacheCat/prometheus-video-editor

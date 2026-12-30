# Fuentes y procedencia de terceros en Prometheus 4

Los ZIP `Prometheus-3.24.0-ThirdPartySources-01.zip` y `Prometheus-3.24.0-ThirdPartySources-02.zip` acompañan esta entrega. Se conserva su nombre y se verifica su SHA-256 contra el registro histórico de publicación. La comparación del inventario de la versión 4 con el portable 3.24.0 de referencia encuentra los mismos binarios de terceros del runtime; los 15 cambios del runtime corresponden a 12 transiciones MGT y 3 scripts del propio proyecto. Se incluye código de Prometheus 4 y sus recetas de compilación.

| Componente distribuido | Procedencia incluida |
| --- | --- |
| FFmpeg y ffprobe 9.1, Rubber Band 4.0.0 | Compilación propia identificada como `9.1-prometheus-3.19.9`. Se conservan las fuentes, los parches, las recetas y los paquetes de fuentes MSYS2. |
| PyAV 18.1.0 y sus DLL | Wheel oficial contrastado con las fuentes de PyAV, FFmpeg 8.1.2, la receta del proveedor y las bibliotecas de esa compilación. PyAV usa BSD-3-Clause para su código. Las fuentes de sus dependencias multimedia se suministran por separado. |
| Ejecutable Windows yt-dlp 2026.11.23 | SHA-256 oficial, código del mismo lanzamiento, receta PyInstaller fijada, fuentes de PyInstaller y dependencias identificadas. El ejecutable combinado se distribuye conforme a GPLv3 o posterior. |
| curl_cffi dentro de yt-dlp | El binario y su DLL coinciden con el wheel 0.17.0. La DLL coincide con libcurl-impersonate 2.3.1 del proveedor. Se conserva su fuente y la receta. La compilación Windows usa WinIDN. |
| CUDA 12.6 y cuDNN 9.10.2.21 | DLL confrontadas con los redistribuibles oficiales y avisos originales de NVIDIA. Sus términos se conservan en `licenses/vendors/NVIDIA-components/`. |
| CEF, CefSharp y Chromium | Fuentes de CEF, revisión de Chromium y de su FFmpeg, y los avisos del Chromium que acompaña a MgtLive. |
| SAM 2.1 y Whisper small | Archivos del modelo verificados contra revisiones fijadas. Se conservan el código de SAM utilizado, sus avisos y la tarjeta del modelo Whisper. |
| ONNX Runtime, DirectML, WebGPU y PyTorch CPU | Versiones, avisos nativos y metadatos de los paquetes aislados en `licenses/processing-components.json` y el runtime. |
| .NET 10.0.15 y NuGet | Avisos y metadatos en `licenses/dotnet/`, `licenses/nuget/` y `licenses/components.json`. Los avisos del instalador también están en `tools/Installer/Licenses/`. |

Los registros históricos de FFmpeg, PyAV y NVIDIA se conservan en `Base-3.19.9/` dentro de las fuentes de terceros. La evidencia de yt-dlp 2026.11.23 se incluye en `yt-dlp-2026.11.23/`. Los materiales de terceros conservan sus titulares, avisos y condiciones.

Los componentes incorporados a través de bibliotecas auxiliares mantuvieron su correspondencia mediante hashes de binarios o de sus secciones ejecutables. La validación comprueba precedencia y contenido. Una reconstrucción byte por byte de cada biblioteca nativa queda fuera de este registro.

[Licencias de terceros](../licenses/TERCEROS.md) · [Licencia GPLv3](https://www.gnu.org/licenses/gpl-3.0.en.html) · [Publicación](PUBLICACION.md)

## Referencias de distribución

Consulta el texto GPL incluido y las instrucciones de procedencia de [FFmpeg](https://ffmpeg.org/legal.html). El informe de auditoría de licencias de esta entrega identifica los inventarios y las verificaciones realizadas.

### Correspondencia comprobada en la auditoría

Los ZIP conservan los nombres históricos para que sus huellas registradas y las referencias de procedencia sigan siendo identificables. Se verificaron CRC y SHA-256 de ambos ZIP, 747 referencias de medios de fuente del SBOM con sus hashes y la igualdad de los binarios de terceros con el manifiesto 3.24.0 de referencia. Los detalles y huellas por archivo están en CONTINUIDAD-FUENTES.json. Los 15 archivos runtime modificados pertenecen al propio proyecto.

Node.js 24.22.1 se incorpora como ejecutable oficial independiente. Los avisos completos y las huellas de ejecutable y fuentes están en `licenses/node/24.22.1/`. El archivo `Node-v24.22.1-Fuentes.tar.xz` acompaña la nueva revisión; las fuentes históricas de los componentes previos mantienen su correspondencia original.

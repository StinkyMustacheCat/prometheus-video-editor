# Auditoría de documentación y licencias de Prometheus 4

Versión 4.0.0, licencia de Prometheus GPL-3.0-or-later. Se mantienen los textos de licencia, titulares y avisos originales del software de terceros. El inventario histórico se actualiza para identificar el producto y sus componentes actuales, conservando su versión de origen.

- Se contrastaron los 50 paquetes NuGet resueltos con los 58 registros del inventario y los 116 paquetes Python del runtime Whisper. Todas las versiones verificadas estaban registradas y no faltaron referencias a avisos.
- Se comprobaron los 34 paquetes de los entornos aislados DirectML, WebGPU y PyTorch CPU contra sus metadatos SHA-256. Los registros se agregaron al SBOM CycloneDX, que contiene 1.089 componentes y dependencias de construcción.
- La comparación de los manifiestos del runtime 3.24.0 y la versión previa de Prometheus 4 abarcó 49.003 archivos de cada versión. Los únicos 15 cambios son 12 transiciones MGT y 3 scripts de Prometheus. El ejecutable yt-dlp coincide con la referencia. Se conservan los binarios y las fuentes de terceros correspondientes a esa base.
- Los archivos `Prometheus-3.24.0-ThirdPartySources-01.zip` y `Prometheus-3.24.0-ThirdPartySources-02.zip` se copiaron del archivo histórico tras comprobar sus SHA-256 y se comprobaron las copias. Se corrigieron las rutas del SBOM para que sus 747 referencias correspondan a nombres reales dentro de los ZIP.
- El prerrequisito Microsoft Visual C++ Redistributable x64 se verificó contra el SHA-256 de procedencia y su firma Authenticode Microsoft. Se incluye el instalador original.

Los informes técnicos y textos de licencia históricos acreditan las versiones indicadas en cada documento. Esta revisión comprueba la continuidad de archivos e inventarios; cualquier condición de redistribución aplicable se conserva en sus textos originales. Los archivos de fuentes y sus manifiestos acompañan los binarios en la carpeta de publicación.

Referencias: [Licencias de FFmpeg](https://ffmpeg.org/legal.html), [GPLv3](https://www.gnu.org/licenses/gpl-3.0.en.html), [GitHub Releases](https://docs.github.com/en/repositories/releasing-projects-on-github/about-releases).

## Revisión de auditoría final

Se identificaron 18 campos nulos y dos valores UNKNOWN del inventario principal, además de cinco campos nulos del inventario de procesamiento. Los 25 registros se resolvieron con avisos de la versión instalada y metadatos contrastados. Para primePy 1.3, tokenizers 0.22.2 y setuptools 78.1.0 se contrastaron además las referencias oficiales de versión. El caso Optuna conserva la expresión MIT AND BSD-3-Clause AND SunPro y sus avisos de SciPy y fdlibm. El SBOM contiene las mismas decisiones y referencias. El detalle individual de evidencias se conserva en LICENCIAS-RESUELTAS.json.

Los dos ZIP de fuentes con denominación 3.24.0 se conservan sin cambio de nombre para mantener la trazabilidad. Se verificaron íntegramente mediante SHA-256 y CRC de cada archivo, y las 747 referencias de fuentes del SBOM coincidieron además por SHA-256 con los miembros de estos ZIP. El informe CONTINUIDAD-FUENTES.json compara los manifiestos: 49.003 archivos runtime, 15 cambios propios, ningún ejecutable o biblioteca nativa de terceros cambiado.

Referencias de corroboración: [primePy 1.3](https://pypi.org/project/primePy/1.3/), [tokenizers v0.22.2](https://github.com/huggingface/tokenizers/blob/v0.22.2/LICENSE), [setuptools 78.1.0](https://pypi.org/project/setuptools/78.1.0/), [SPDX SunPro](https://spdx.org/licenses/SunPro.html).

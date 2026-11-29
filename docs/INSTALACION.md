# Instalación y componentes

1. Descarga y ejecuta `Prometheus-3.24.0-Setup.exe` desde la [versión de GitHub](https://github.com/StinkyMustacheCat/prometheus-video-editor/releases/tag/v3.24.0). Elige la carpeta de instalación.
2. Mantén la conexión durante la descarga de SAM, Whisper y yt-dlp. Las versiones y sumas de esos componentes están fijadas en el instalador. Si la conexión falla, puedes volver a intentar en la misma ubicación para reutilizar las descargas verificadas.
3. Abre Prometheus desde el menú Inicio. La carpeta `CodigoFuente` de la instalación conserva el código comprimido y su commit. Los modelos de SAM y Whisper se usan localmente después de instalar.
4. Consulta **Ajustes → Procesamiento** para comprobar los adaptadores y la ruta de cada función. Mantén actualizado el controlador del fabricante correspondiente. No se instala un controlador desde este paquete.
5. En un Windows recién instalado, CEF y algunas bibliotecas de IA pueden necesitar Microsoft Visual C++ Redistributable x64. Se incluye el instalador original firmado en `Prerequisitos/vc_redist.x64.exe`; ejecútalo si falta ese componente. Durante la preparación no se instaló ni modificó el runtime del sistema.

Se necesita espacio para el programa extraído, las descargas durante la instalación y las cachés de trabajo. El instalador comprueba el espacio antes de comenzar y quita sus descargas temporales cuando termina correctamente.

El programa incluye .NET 10.0.15 y requiere los servicios gráficos y multimedia de Windows. La carpeta debe permitir escritura. Algunas cachés y recursos se guardan en `Prometheus` en la raíz del disco de la aplicación. Los ajustes de interfaz se guardan en los datos locales del usuario. [Alcance y limitaciones](LIMITACIONES.md)

No sobrescribas tu proyecto ni elimines sus carpetas de assets para actualizar. Conserva una copia de los proyectos antes de abrirlos con una versión nueva.

No hay cookies, sesiones web ni cuentas preconfiguradas. Las cookies son opcionales y se configuran en Ajustes → Descargas web. Los vídeos restringidos pueden requerir una cuenta autorizada; no se ofrece una autenticación universal del navegador.

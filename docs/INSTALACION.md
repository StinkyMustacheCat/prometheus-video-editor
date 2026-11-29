# Instalación y componentes

1. Descarga los archivos `Prometheus-3.24.0-Windows-x64-*.zip` y extrae todas las partes en la misma ubicación. Los archivos completan la carpeta `Prometheus-3.24.0`. El código para compilar y las fuentes de terceros están disponibles como descargas separadas.
2. Abre `Prometheus.Client.exe`. Los componentes `MgtLive`, `McpBridge`, las herramientas multimedia y `Runtime` deben conservar sus rutas relativas.
3. Para Whisper y SAM, deben existir `Runtime/whisper/python/python.exe`, `Runtime/whisper/model/model.bin`, `Runtime/sam2/repo` y `Runtime/sam2/sam2.1_hiera_small.pt`.
4. Consulta **Ajustes → Procesamiento** para comprobar los adaptadores y la ruta de cada función. Mantén actualizado el controlador del fabricante correspondiente. No se instala un controlador desde este paquete.
5. En un Windows recién instalado, CEF y algunas bibliotecas de IA pueden necesitar Microsoft Visual C++ Redistributable x64. Se incluye el instalador original firmado en `Prerequisitos/vc_redist.x64.exe`; ejecútalo si falta ese componente. Durante la preparación no se instaló ni modificó el runtime del sistema.

Se necesita espacio para los ZIP, el programa extraído y las cachés de trabajo. El manifiesto indica los tamaños exactos. Los modelos incluidos se cargan localmente en el primer uso.

El programa incluye .NET 10.0.15 y requiere los servicios gráficos y multimedia de Windows. La carpeta debe permitir escritura. Algunas cachés y recursos se guardan en `Prometheus` en la raíz del disco de la aplicación. Los ajustes de interfaz se guardan en los datos locales del usuario. [Alcance y limitaciones](LIMITACIONES.md)

No sobrescribas tu proyecto ni elimines sus carpetas de assets para actualizar. Conserva una copia de los proyectos antes de abrirlos con una versión nueva.

No hay cookies, sesiones web ni cuentas preconfiguradas. Las cookies son opcionales y se configuran en Ajustes → Descargas web. Los vídeos restringidos pueden requerir una cuenta autorizada; no se ofrece una autenticación universal del navegador.

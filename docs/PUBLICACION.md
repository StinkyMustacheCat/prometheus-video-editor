# Publicación de Prometheus 4.1.0

**Canal:** prerelease 4.1.0 para Windows x64. Verifica GitHub Actions para el commit de entrega y comprueba los archivos definitivos antes de publicarlos. Las pruebas físicas pendientes se registran por separado.

`Package-Release.py` crea un ZIP del portable base y ZIP independientes para los componentes de IA, además del código fuente y los archivos de fuentes que estén presentes. Cada ZIP queda por debajo de 1.950.000.000 bytes, el límite conservador para los assets de GitHub Releases. Extrae todos los ZIP del portable en la misma carpeta versionada; los ZIP de componentes de IA no son partes de un único archivo. [Documentación de GitHub](https://docs.github.com/en/repositories/releasing-projects-on-github/about-releases)

Para fuentes de terceros históricas que deban conservar su nombre descargable, coloca los archivos originales en `ExternalAssets` dentro del staging. `Package-Release.py` los copia sin renombrar, comprueba el límite de tamaño y los incluye en `SHA256SUMS.txt`; las carpetas de fuentes vacías no generan ZIP.

Publica únicamente los ZIP y archivos adicionales listados en `SHA256SUMS.txt`. Comprueba nuevamente las sumas de los archivos descargados. Conserva los nombres históricos de las fuentes externas; el ZIP completo para compartir, si se genera, es independiente de los assets de GitHub.

El instalador WinForms de 3.24.0 tiene un procedimiento histórico y un conjunto fijado de dependencias. La entrega actual es el portable de Prometheus 4. La matriz de hardware indica las pruebas físicas realizadas en cada revisión. [Fuentes y procedencia](FUENTES_TERCEROS.md) · [Licencias](../licenses/TERCEROS.md) · [Alcance](LIMITACIONES.md)

Los resultados de la versión 4.0.0 son históricos. Usa el informe del candidato 4.1.0 para consultar las pruebas y limitaciones de esta revisión.

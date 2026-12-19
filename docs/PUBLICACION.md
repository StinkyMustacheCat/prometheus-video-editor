# Publicación de Prometheus 4 (4.0.0)

El conjunto de entrega contiene un ZIP64 portable dividido por bytes en partes numeradas, su manifiesto y la herramienta de reconstrucción. Todas las partes pertenecen al mismo archivo. Cada parte tiene un máximo de 1.950.000.000 bytes, por debajo del límite de 2 GiB de GitHub Releases. [Documentación de GitHub](https://docs.github.com/en/repositories/releasing-projects-on-github/about-releases)

Publica el conjunto completo de la carpeta `Publicar`, con las partes del portable, el script de reconstrucción, las sumas, el archivo de código de Prometheus 4 y los ZIP de fuentes de terceros. Conserva los nombres de las partes y de las fuentes históricas. Añade el informe de validación y las notas de versión de la entrega. Después de cargar los archivos, comprueba nuevamente las sumas descargadas y reconstruye el ZIP desde una carpeta limpia.

El instalador WinForms de 3.24.0 tiene un procedimiento histórico y un conjunto fijado de dependencias. La entrega actual es el portable de Prometheus 4. La matriz de hardware indica las pruebas físicas realizadas en cada revisión. [Fuentes y procedencia](FUENTES_TERCEROS.md) · [Licencias](../licenses/TERCEROS.md) · [Alcance](LIMITACIONES.md)

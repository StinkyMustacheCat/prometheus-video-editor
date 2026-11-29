# Publicación de Prometheus 3.24.0

La entrega apunta a la rama `release/3.24.0` y la etiqueta `v3.24.0`. Usa el commit indicado en `SOURCE-COMMIT.txt` de la carpeta consolidada. Publica como versión preliminar hasta comprobar esta compilación en las APU y en equipos híbridos.

## Archivos de GitHub Release

- `Prometheus-3.24.0-Windows-x64-*.zip` contiene el portable y sus runtimes. Extrae todas las partes en la misma ubicación.
- `Prometheus-3.24.0-Source.zip` contiene el código del editor y el repositorio NuGet para compilar sin red con el SDK 10.0.404.
- `Prometheus-3.24.0-ThirdPartySources-*.zip` contiene las fuentes, recetas y avisos de los componentes de terceros.
- Adjunta también `SHA256SUMS.txt` y los manifiestos de la entrega. Indica junto a los binarios dónde se descargan sus fuentes correspondientes.

Cada archivo debe estar por debajo de 2 GiB. El manifiesto indica tamaños y hashes. [Límites de GitHub Release](https://docs.github.com/en/repositories/releasing-projects-on-github/about-releases#storage-and-bandwidth-quotas)

La rama y la etiqueta contienen el código. Los ejecutables, modelos y paquetes NuGet se adjuntan a la Release. [Inventario de terceros](../licenses/TERCEROS.md) · [Fuentes de terceros](FUENTES_TERCEROS.md)

# Instalación y uso de Prometheus 4

1. Descarga todas las partes numeradas `Prometheus-4.1.0-Portable.zip.001`, `.002` y sucesivas, junto con `Reconstruir-Portable.ps1` y el manifiesto de partes. Mantén los archivos en una misma carpeta.
2. Ejecuta `Reconstruir-Portable.ps1` con PowerShell. El script comprueba el tamaño y SHA-256 de cada parte, reconstruye un ZIP único, verifica su huella y extrae la carpeta `Prometheus-4.1.0`. Si recibiste el ZIP completo, extráelo directamente.
3. Ejecuta `Abrir Prometheus 4.cmd` en la raíz extraída. La primera ejecución puede tardar mientras inicializa componentes locales. También puedes usar `Prometheus.Client.exe`.
4. Si Windows requiere Visual C++ Redistributable x64, usa `Prerequisitos/vc_redist.x64.exe`, incluido con su firma original de Microsoft. La instalación de ese prerrequisito es opcional según el equipo.
5. Consulta Ajustes → Procesamiento y prueba el monitor con los medios reales del proyecto. Los runtimes y modelos están incluidos para las funciones locales. Las descargas web requieren conexión y permisos sobre el contenido.

El paquete es autocontenido respecto a .NET 10.0.15 y requiere Windows x64, servicios multimedia y soporte Direct3D 11. Se recomienda una unidad SSD con al menos 30 GB libres si conservas a la vez las partes, el ZIP reconstruido y el portable extraído. El editor necesita espacio adicional para sus cachés y medios de trabajo.

El lanzador utiliza un perfil propio dentro de la carpeta extraída. Para actualizar, conserva una copia de proyectos y medios antes de abrirlos con Prometheus 4. La entrega contiene el código y los avisos mediante los archivos de fuentes publicados junto al portable. [Guía](GUIA_PROMETHEUS_4.md) · [Licencias](../licenses/TERCEROS.md) · [MCP](MCP.md)

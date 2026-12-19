# Guía de Prometheus 4

## Primer proyecto

Abre el editor mediante `Abrir Prometheus 4.cmd`, crea un proyecto y guarda el archivo `.pthproj` en una carpeta de trabajo. Importa vídeo, audio e imágenes; organízalos en la línea de tiempo. Conserva los archivos originales y las carpetas de recursos del proyecto. Los ajustes del montaje controlan dimensiones, frecuencia y aspecto de la exportación.

## Reproducción y procesamiento

En el monitor puedes seleccionar calidad Baja, Media, Alta, Dinámica o Automática. La calidad de previsualización afecta al monitor; la captura exacta y la exportación conservan las dimensiones solicitadas. Ajustes → Procesamiento permite consultar el adaptador efectivo y el motor de cada función. En NVIDIA dedicada elegible y AMD UMA elegible se activa el perfil de optimización correspondiente. Una fuente pesada puede recurrir a decodificación alternativa. En H.264 4K60 extremo, los ensayos recuperaron vídeo después del salto y registraron una demora de aproximadamente 1,5–2 segundos hasta la primera composición.

## Edición y análisis

Usa pistas para separar vídeo y audio, vínculo para mantener sincronía, cápsulas para composiciones anidadas y MGT para gráficos vivos. SAM permite crear máscaras y seguir objetos; Whisper genera transcripciones y subtítulos. Los modelos locales están incluidos. Espera a que el análisis termine o cancélalo desde su progreso antes de continuar. Guarda y comprueba el resultado.

## Exportación y recuperación

Elige el rango, formato y codificador en la ventana de exportación. H.264 y HEVC tienen alternativas GPU/CPU; ProRes 4444 conserva alfa cuando corresponde. Las exportaciones recuperables guardan puntos de continuación; utiliza la cola para comprobar estado y reintentar. La aplicación conserva su historial y recuperación, y puede intercambiar XML y PRPROJ. Revisa las advertencias en la aplicación receptora.

Para tareas automatizadas consulta [MCP](MCP.md). Para uso de códecs, modelos y dependencias consulta [Licencias](../licenses/TERCEROS.md) y [Alcance](LIMITACIONES.md). Los informes O1–O6 de la entrega contienen los resultados de hardware y las evidencias de las pruebas.

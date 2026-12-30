# Cambios

## 4.1.0 — Prerelease

- Raíz portable propia y arranque independiente de la carpeta de trabajo.
- Guardado de enlaces sin consultas automáticas, cola de descargas y espera persistente para YouTube.
- La descarga solicitada por MCP se completa antes de evaluar su colocación.
- El corte por tramos separa los grupos de edición. Los huecos en subtítulos usan el rizo y protegen su vínculo con el audio.
- La franja de preprocesado se oculta cuando no hay imagen. El modo automático prepara tramos pesados y Enter conserva el control manual.
- La cola utiliza una sola descarga activa. Las pruebas de red de esta versión se realizaron contra un servidor controlado.

## 4.0.0 — Prometheus 4

- Reproducción: se evita repetir búsquedas de MediaEngine mientras la anterior sigue pendiente. En el perfil NVIDIA, el lector de respaldo recupera las fuentes de alta frecuencia que dejan de entregar imágenes tras una búsqueda.
- Composición y memoria: se selecciona automáticamente el conjunto de optimizaciones de reutilización, presupuesto y liberación de recursos verificado en una GPU NVIDIA dedicada con memoria y CPU suficientes. Se conserva el perfil AMD UMA y los ajustes explícitos.
- Se han validado los codificadores H.264 y HEVC en el hardware NVIDIA, la recuperación de exportaciones y SAM/Whisper con CUDA en el equipo de referencia.

## 3.53.0

- Ajustes incluye Almacenamiento y limpieza. Muestra tamaños del proyecto, medios externos, recursos, cachés y espacio libre por unidad.
- Puedes limpiar cachés reconocidas y temporales abandonados, además de pausar el prerender automático para evitar que vuelva a ocupar el espacio recién liberado.

## 3.52.0

- MCP puede inspeccionar XML y PRPROJ con secuencias, anidados recomendados, advertencias y medios faltantes. También puede importar la selección y exportar uno o varios montajes con las opciones del editor.
- Las entregas a Premiere por MCP se ejecutan en segundo plano. El puente informa los fallos con su causa y la ruta de salida.

## 3.51.0

- El menú contextual de un montaje permite copiarlo como medio anidado a otro montaje o a uno nuevo. La cápsula reutiliza los medios del proyecto, conserva sus cortes y se puede editar de forma independiente.

## 3.50.0

- La entrega a Premiere permite conservar disolvencias compatibles, usar cortes o renderizar las transiciones. Puede combinar disolvencias editables con otras transiciones renderizadas.
- Los MGT se pueden entregar como ProRes 4444 con transparencia en XML y PRPROJ. Al exportar XML se escribe un archivo por montaje y se pueden incluir subtítulos SRT y una copia de los medios de origen.

## 3.49.0

- El PRPROJ conserva velocidad constante hacia delante y el recorte de origen, incluso para clips vinculados dentro de cápsulas.
- Las curvas temporales Bézier compatibles conservan sus manijas. La exportación aproxima con claves lineales las curvas que Premiere no puede representar con un solo control temporal.

## 3.48.0

- El proyecto nativo de Premiere intercambia posición, escala, rotación, opacidad, anclaje fijo y volumen fijo. Los fotogramas clave lineales de movimiento y opacidad siguen editables.

## 3.47.0

- El XML muestrea las curvas temporales de posición, escala uniforme, rotación y opacidad en fotogramas clave editables para Premiere.
- El XML original de Prometheus conserva las manijas para recuperarlas al reimportarlo. Si Premiere devuelve un XML sin las manijas se importan sus claves disponibles.
- Los recortes que caen entre fotogramas retimados se ajustan para Premiere con un aviso. El XML original de Prometheus conserva el recorte preciso para reimportarlo.

## 3.46.0

- El XML de Premiere conserva la velocidad constante hacia delante, el recorte de origen y el vínculo de audio al importar y exportar.

## 3.45.0

- Al exportar un PRPROJ puedes elegir varios montajes y abrirlos como secuencias del mismo proyecto de Premiere con sus medios compartidos.
- Las cápsulas se exportan como secuencias hijas editables. El video y audio vinculados comparten una secuencia hija y cada aparición mantiene su contenido y recorte.

## 3.44.0

- «Exportar a otro editor…» puede crear un proyecto nativo de Premiere Pro 24 (.prproj) con el montaje activo, sus pistas, cortes, recortes, vínculos de audio estéreo y marcadores.
- El proyecto enlaza los medios locales. El XML sigue disponible para intercambiar parámetros editables, exportar subtítulos en SRT y preparar medios renderizados.

## 3.43.0

- La exportación XML para Premiere admite cápsulas anidadas como secuencias hijas editables. Cada aparición se exporta con su propio contenido y conserva el recorte y el vínculo de audio.
- Puedes renderizar las cápsulas para conservar su apariencia. Prometheus guarda los pares vinculados en MOV ProRes 4444 con alfa y el audio independiente en WAV, junto al XML.

## 3.42.0

- Los anidados de Premiere se importan como cápsulas editables desde PRPROJ y XML. Cada aparición tiene sus propios recortes, pistas y clips internos.
- El selector muestra en qué secuencias se usa cada hija. Puedes abrirla también como un montaje independiente.

## 3.41.0

- Al importar un PRPROJ o un XML de Premiere puedes elegir una, varias o todas sus secuencias. Cada una se abre como un montaje del mismo proyecto, con una bandeja de medios compartida.

## 3.40.0

- Proyecto agrupa «Importar de otro editor…» y «Exportar a otro editor…». La importación acepta XML de intercambio y proyectos nativos de Premiere Pro 24.
- El XML intercambia posición, escala uniforme, rotación, opacidad, anclaje fijo y volumen fijo. Los fotogramas clave lineales de movimiento y opacidad se mantienen editables. Los ajustes que requieren revisión se indican al convertir.

## 3.39.0

- Lectura directa de proyectos .prproj de Premiere Pro 24, con selección de secuencia, cortes, pistas, audio vinculado, marcadores y reenlace de medios.

## 3.38.0

- El XML de intercambio puede llevar cápsulas MGT como medios ProRes con transparencia y transiciones de video o audio como tramos renderizados. Se incluyen en una carpeta junto al XML.

## 3.37.0

- Exportación de la secuencia activa a XML de intercambio para Premiere con medios, cortes, pistas, marcas y audio vinculado. Los subtítulos activos se pueden acompañar con un archivo SRT.

## 3.36.0

- La cápsula de audio permite silenciar y recuperar cada salida de forma independiente, separar el par en pistas o añadir un canal de origen en mono.

## 3.35.0

- Los pares estéreo de Premiere se importan como una cápsula cuando comparten cortes y vínculo. La asignación de los canales se conserva en la previsualización y la exportación.
- Los controles de medio permiten elegir el origen de cada canal de salida de la cápsula.

- Proyecto permite importar un montaje desde el XML de intercambio de Premiere. Conserva cortes, pistas, vínculos de audio y video y marcadores del montaje, con reenlace de los medios movidos.

## 3.34.0

- MCP permite cargar o reemplazar una imagen de un clip MGT con `mgt.set_image`. La evaluación comprueba el archivo y la aplicación lo copia a los recursos del proyecto.

## 3.33.0

- Básicos permite cargar, reemplazar y restablecer imágenes PNG, JPEG y WebP en los parámetros de un clip MGT. La imagen se guarda en los recursos del proyecto y conserva la animación de la plantilla.

## 3.32.1

- El selector de títulos y plantillas MGT muestra cada nombre en su familia tipográfica. También está disponible en los controles de subtítulos MGT.
- `mgt.set_parameter` permite cambiar un parámetro `font` del clip y recuperar el valor de la plantilla.

## 3.32.0

- MCP ofrece `mgt_guide` para consultar en una sola llamada las reglas de creación MGT, los temas del encargo y los límites del motor elegido. La guía está disponible con el editor cerrado.

## 3.31.0

- Ajustes de prerenderización ofrece ProRes 4444 en MOV con canal alfa para el prerender manual y en reposo. H.264 sigue siendo el formato predeterminado.
- La exportación MOV ProRes 4444 reutiliza los tramos compatibles sin volver a codificar el vídeo ni perder la transparencia.

## 3.30.0

- El prerender H.264 en reposo se puede desactivar desde sus ajustes. La espera base es de cinco segundos y aumenta con las ediciones seguidas. La edición, reproducción, exportación y análisis tienen prioridad.
- El prerender automático y el manual procesan primero los tramos rojos y luego los amarillos punteados. El automático cubre el montaje activo. Enter usa el rango marcado, la selección o el montaje completo.

## 3.29.0

- Enter en la línea de tiempo prerenderiza los tramos pesados del rango o selección. La franja superior muestra los tramos pesados en rojo o verde y los sencillos en amarillo punteado o continuo.
- La exportación MP4 H.264 reutiliza tramos compatibles ya verificados. Ajustes de prerenderización permite elegir resolución, codificador, bitrate y límite de disco.

## 3.28.1

- El navegador horizontal de la línea de tiempo vuelve a situarse debajo de las pistas.

## 3.28.0

- La cola de exportación conserva los trabajos y la revisión del montaje entre sesiones. Se puede preparar desde el diálogo de exportación o por MCP e iniciar cuando convenga.
- Si un trabajo falla, la lista sigue con los siguientes. Los errores quedan pendientes de revisión y los clientes MCP conectados reciben un aviso por fallo.

## 3.27.0

- El imán alinea el inicio o el final de un B-roll al soltarlo desde Medios, con una guía sobre el corte o cabezal de referencia.
- Los medios web se pueden reservar, mover y recortar mientras se descargan. La conexión mantiene la posición y el tramo que el material permite.
- El navegador del montaje está debajo de la regla de tiempo.
- La previsualización ofrece un modo Presentación a pantalla completa con reproducción, barra de posición y salida por Esc.

## 3.26.0

- La herramienta Texto permite escribir y editar en la previsualización. Un doble clic en un título de la línea de tiempo con la herramienta activa abre su texto directamente.
- Controles de medio ofrece una lista de fuentes instaladas con búsqueda y muestras en cada tipografía.
- Los colores sólidos se crean en la bandeja de medios y se pueden colocar, recortar, editar y exportar desde el montaje.

## 3.25.0

- Las disolvencias pueden repetir los fotogramas de borde cuando no hay suficiente material de origen. La transición se señala en la línea de tiempo y el corte mantiene su posición.
- Las minipistas de video admiten transiciones internas. Los cortes conservan sus transiciones al anidar y desanidar, y las transiciones internas también se componen con las del montaje principal.

## 3.24.2

- Al rodar un corte de video, los cortes de audio vinculados y alineados se mueven juntos. La previsualización y el cambio comparten los límites de origen, transiciones y pistas bloqueadas.

## 3.24.1

- Hacer clic en la regla devuelve el foco a la línea de tiempo para avanzar o retroceder con las flechas.
- El tirador de Roll Edit resalta el corte y comparte una sola zona de dibujo y detección del puntero.
- Velocidad/Duración sigue disponible para el clip señalado y sus medios vinculados. El menú de transición permite elegir el lado del corte.
- Copiar fotograma ofrece una imagen al portapapeles de Windows. El nombre sugerido al guardar incluye proyecto, montaje y código de tiempo.

## 3.24.0 | .NET 10 LTS

- El editor, MCP y MgtLive se publican como aplicaciones autónomas Windows x64 con .NET 10.0.15. El SDK de compilación se fija en 10.0.404.
- Se actualizan los archivos de dependencias, el flujo de compilación y el inventario de licencias.
- La comprobación del portable valida los tres ejecutables y contempla los runtimes de SAM y Whisper incluidos en la edición unificada.
- Las transiciones MGT conservan un margen de inicialización al componer el primer fotograma y recuperan el límite habitual en los siguientes.

## 3.23.8 | Prueba de rendimiento del monitor

- **Ajustes → Procesamiento → Probar rendimiento…** mide la composición sobre la GPU del equipo con varias capas, transparencia y un efecto. Recomienda calidad y refresco de la previsualización, con una aplicación explícita y opción de cancelar.

## 3.23.7 | Optimización de la previsualización para APU

- Las esperas de Direct3D se ejecutan fuera del hilo de interfaz. El monitor recupera la textura tras un fallo y prioriza la posición más reciente al saltar, pausar o cambiar de montaje.
- La calidad Automática ajusta el lector de MOV con alfa y el compositor por separado. Dinámica y los modos manuales siguen disponibles.
- Si el monitor en calidad Alta activa su reducción por carga, los lectores de MOV con alfa más pesados también pueden reducir temporalmente la transferencia de píxeles.
- El presupuesto de memoria limita lectores inactivos, preparación de capas y texturas reutilizables. Los fotogramas activos tienen prioridad.
- El menú del medio local y MCP permiten generar proxies cancelables para ProRes y QuickTime Animation con alfa. Automática puede usarlos durante la reproducción. Al pausar, capturar o exportar, se utiliza el original.

## 3.23.6 | MOV con alfa

- El monitor y la exportación leen los tiempos reales de los fotogramas de ProRes 4444 y QuickTime Animation con transparencia.
- El lector usa un canal local con un búfer mayor para entregar BGRA y prepara el alfa del fotograma que se va a dibujar. La composición permanece en Direct3D.
- El monitor puede reutilizar un lector de alfa entre cortes y saltos. La resolución elegida en el monitor sigue siendo independiente de la exportación.
- En reproducción, los ProRes de mayor carga pueden reducir su cadencia para sostener el avance. Al pausar se muestra el fotograma exacto.

## 3.23.5 | Descargas web y sesiones

- Las descargas de YouTube comienzan con los ajustes elegidos y pueden probar hasta dos variantes compatibles con el error. El permiso para usar otro perfil se aplica a un solo enlace.
- La cola comparte los límites de solicitudes entre descargas y consultas. Una verificación de YouTube se completa desde el navegador antes de reanudar.
- Descargas web detecta perfiles compatibles, incluidos Opera y Opera GX, y permite probar el acceso a un enlace.
- El portable incluye yt-dlp 2026.11.23 con el inventario de origen y los avisos del proveedor.

## 3.23.4 | Previsualización dinámica

- Dinámica adapta la resolución del compositor del monitor tras detectar carga sostenida y recupera detalle gradualmente cuando hay margen.
- Los lectores y las escenas MGT siguen abiertos durante los cambios. Al pausar, el monitor vuelve a la resolución del lienzo.
- La calidad elegida y el refresco se guardan como preferencias locales. El diagnóstico de reproducción registra los tamaños efectivos de composición.

## 3.23.3 | Imágenes de Google Docs y del navegador

- Ctrl+V importa las imágenes rasterizadas incrustadas en el HTML del portapapeles, registra el medio y lo coloca en el cabezal.
- Al pegar o arrastrar, los datos locales de la imagen tienen prioridad sobre un enlace web alternativo.
- Una referencia exclusiva del navegador muestra un aviso específico cuando su imagen no está disponible para importar.

## 3.23.2 | Reproducción en proyectos densos

- 3.23.0 incorpora medición opcional de latencia de audio y cadencia de composición mediante el ámbito MCP `playback`.
- 3.23.1 prepara la mezcla compatible por tramos mientras mantiene un solo reloj de audio. Las mezclas con efectos de audio o cambios de velocidad conservan el procesamiento continuo.
- 3.23.2 da prioridad a las capas visibles y reutiliza lectores compatibles y trabajadores MGT con un límite fijo. Las distintas instancias MGT abren documentos independientes dentro del trabajador.

## 3.22.3 — Seguimiento y transcripción cancelables

- Seguimiento SAM y Whisper comparten una ventana de progreso que pausa el transporte, bloquea la edición y permite cancelar la tarea activa. Los trabajos iniciados mediante MCP utilizan la misma ventana y respetan su cancelación.
- El seguimiento muestra la carga del modelo y los fotogramas procesados. Whisper distingue la preparación del audio, el inicio del modelo y la transcripción. Si se cancela, se conservan los resultados que ya estaban aplicados.
- Un clic en una zona neutra devuelve el control de Espacio al transporte después de escribir en un campo, sin seleccionar la línea de tiempo.

## 3.22.2 — ajustes de procesamiento y entrega unificada

- Ajustes → Procesamiento: inventario ligero de CPU, RAM y adaptadores; selección por función, preferencias manuales, restauración automática y diagnóstico exportable.
- Selección efectiva y último motor utilizado visibles en ajustes y mediante MCP `get_state` con `scope: processing`. Las preferencias no modifican el proyecto ni su historial de deshacer.
- Procesos separados para cambiar de proveedor de IA, restauración del fotograma SAM preparado y fallos manuales explícitos. Respaldo automático comprobado al iniciar cada motor.
- Se conserva el codificador de los segmentos al reanudar una exportación recuperable.

## 3.22.1 — detección y selección de hardware

- Identidad DXGI del adaptador, controlador, memoria dedicada, RAM y arquitectura UMA. La RAM compartida no se suma como memoria adicional ni identifica por sí sola una APU.
- CUDA, DirectML y WebGPU reciben el dispositivo elegido; el compositor mantiene su adaptador efectivo para compartir texturas con CEF.
- Las rutas NVIDIA y AMD se resuelven por función. No se seleccionan por marca del procesador ni por el orden del primer adaptador.

## 3.22.0 — integración de las ramas NVIDIA y AMD APU

- Se integra la adaptación AMD APU 3.21.2 sobre la base 3.19.10, conservando la corrección de órdenes de audio extensas de Windows.
- AMF para exportación H.264/HEVC; SAM ONNX DirectML/WebGPU, PyTorch CPU temporal y Whisper CPU INT8, junto al runtime CUDA original.
- Runtimes ONNX y PyTorch CPU/CUDA aislados. Se mantienen los formatos de proyectos, máscaras y MGT.
- La evidencia de la rama AMD anterior se conserva como antecedente; la validación de la integración en cada equipo se registra por separado.

## 3.19.10 — reproducción y exportación de montajes con muchos cortes

- Las mezclas de audio extensas se entregan a FFmpeg mediante un archivo temporal, evitando el error 206 de Windows al superar el tamaño máximo de la orden de inicio.
- La corrección cubre reproducción, exportación de audio y mezcla para exportación de vídeo, sin cambiar cortes, efectos ni niveles.
- Limpieza del archivo de mezcla al terminar, detener, cancelar o fallar el proceso. Comprobación explícita de rutas que todavía excedan el límite.
- Regresión con muchos cortes, equivalencia de PCM/WAV y comprobación sobre el proyecto real que provocaba el bloqueo.

## 3.19.9 — entrega completa

- FFmpeg 9.1 compilado desde fuentes incluidas, con Rubber Band 4.0.0 para conservar el cambio de tono.
- Motor multimedia y sus DLL aislados en `Runtime/ffmpeg`, con resolución relativa y overrides explícitos conservados.
- Fuentes originales de bibliotecas, parches, recetas, dependencias Rust, registros e inventarios de procedencia incluidos.
- Paquetes de fuentes de terceros divididos por tamaño para adjuntarlos a una release.


## 3.19.8 — Preparación de distribución

- Documentación del cliente actual, compilación y pruebas reproducibles con versiones de dependencias fijadas.
- Distribución autónoma para Windows x64, inventario y textos de licencia de dependencias.
- Acceso a la licencia, avisos y estado de publicación desde Ajustes → Acerca de Prometheus y licencias.
- IA localizada junto al ejecutable, sin búsqueda implícita de una instalación WinForms anterior en el disco.
- Configuración MCP generada para la ruta donde se extrae el portable.
- Separación de fuentes públicas, binarios, IA y fuentes de terceros; sumas de comprobación de los archivos de entrega.

Esta versión conserva la base funcional 3.19.7. No incorpora una migración de framework ni anuncia nuevos sistemas operativos o GPUs compatibles.

## 3.19.3–3.19.7

Paquete previo de estabilización tras auditoría: recuperación y procesos externos, coherencia de la edición, automatización MCP y gestión de errores/reintentos de formas de onda. Los resultados de pruebas de la entrega actual se documentan por separado; los ensayos automáticos no sustituyen la revisión manual de un proyecto real.

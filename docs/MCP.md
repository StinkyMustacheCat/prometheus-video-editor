# Conexión MCP local

Prometheus actúa como servidor de edición mientras está abierto y el botón MCP muestra el estado activo. `McpBridge/Prometheus.McpBridge.exe` convierte el transporte estándar de entrada/salida del cliente MCP al canal local del editor. No necesita un puerto público ni una cuenta externa.

Ejecuta `Configure-Mcp.ps1` desde la carpeta del portable para generar los ejemplos con la ruta real. El script no modifica la configuración de ninguna aplicación. Copia el bloque correspondiente al cliente que utilices y recarga su conexión MCP. No uses una ruta de otra máquina.

El puente y el editor deben ejecutarse con el mismo usuario de Windows. Si Windows deniega el canal, comprueba primero que no se esté ejecutando uno como administrador y otro como usuario normal. La restricción de usuario del canal se conserva.

El puente anuncia el esquema de las herramientas con `tools/list`. El editor devuelve las capacidades y parámetros de edición con `get_catalog`. La cobertura incluye `get_state`, `inspect_clip`, `get_catalog`, `evaluate_changelist`, `apply_changelist`, `editor_action`, `editor_history`, `capture_frame`, `project_file`, `media_analysis`, `export_sequence`, `premiere_interchange`, `mgt_guide`, `media_relink`, `link_shelf`, `web_media` y `editor_runtime`.

Consulta `get_catalog` para conocer las operaciones y parámetros exactos de la versión. La edición usa evaluación previa y aplicación del plan; valida el resultado antes de guardar o exportar. La herramienta de estado permite limitar el contexto por rango, según su esquema. Las transcripciones, medios, rutas y capturas pueden contener información privada: compártelos solo con el cliente elegido.

El nombre histórico del servidor en el protocolo es `prometheus-v3-2`; la versión se lee del ensamblado. No es el número de versión de la aplicación. El esquema actual de proyectos sigue siendo `2.0.0`; tampoco equivale a la versión del producto.

En Prometheus 4, `get_state` con `scope: "processing"` devuelve hardware, selección por función, perfil de optimización y último motor comprobado sin cargar modelos. Comparte los datos de Ajustes → Procesamiento. El puente presenta las 17 herramientas enumeradas anteriormente.

Desde 3.22.3, `media_analysis` abre la ventana de progreso para `whisper` y `sam_track`. Solo se admite uno de estos análisis a la vez. Prometheus pausa el transporte y bloquea las órdenes de edición durante el análisis. El usuario puede cancelarlo en la ventana y MCP puede consultar su `job_id` o cancelar con `operation: "cancel"`. Espera un estado final antes de editar o iniciar otro análisis. Las consultas de estado, catálogo e inspección siguen disponibles.

## Arranque y recuperación

El servidor abre el canal local antes de ofrecer la recuperación. `get_state` incluye `startup`. Con `project_file` se puede consultar la lista de proyectos recientes mediante `recent`, las copias mediante `recoveries` y las opciones del aviso visible mediante `recovery_status`.

- `dismiss_recovery` cierra el aviso y conserva las copias. Pasa el `request_id` de `recovery_status` para cerrar el aviso exacto. Cuando `startup_pending` sea falso, usa `recover` con la ruta de una copia o `open` con la ruta de un proyecto. El permiso `discard_unsaved` sigue siendo necesario si el proyecto activo tiene cambios.
- `offline_status` devuelve el `request_id` de la apertura pendiente y los medios que está revisando el cuadro. Pasa ese ID a `continue_offline` o `cancel_offline`. Después, `get_state` confirma qué proyecto quedó abierto. El flujo `project_file/open` por ruta conserva su apertura directa y devuelve los faltantes en `offline_assets`.
- `clear_recent` borra entradas de la lista de recientes. Los proyectos y respaldos se conservan.
- Para una instancia de pruebas con `PROMETHEUS_RECOVERY_ROOT` propio, `PROMETHEUS_RECOVERY_INCLUDE_LEGACY=0` limita la búsqueda al directorio aislado.

## Medios, edición y procesamiento

- `media_relink` consulta faltantes con `missing`. `evaluate` recibe `folder` o `asset_id` con `file_path`. Con un archivo ancla se puede pedir `include_neighbors`. `apply` exige el `plan_id` de la revisión y admite limitar el lote a los `asset_ids` aprobados. Aplica un solo paso de Undo y comprueba que el proyecto y los archivos evaluados sigan vigentes.
- `web_media` consulta estado, variantes, rutas y tamaños. `resolve` permite elegir calidad. `retry` repite la descarga y `cancel` la interrumpe por `asset_id`. `link_shelf` agrega, actualiza los datos, reordena, devuelve a pendientes, retira y envía referencias por ID a Medios o al montaje.
- `get_state/gaps` lista huecos por pista. `gap.close_all` devuelve cuántos huecos comunes cerró y los intervalos bloqueados con sus motivos. `clip.ripple_delete` opera sobre una selección entera. `gap.set_trim_scope` ajusta el cierre tras recortes. `evaluate_changelist` y `apply_changelist` devuelven `results` en el orden del lote.
- El catálogo incluye transferencias de selección entre montajes, movimiento de contenido entre pistas, recorte por área, corte de selección, etiquetas, sólidos, reservas, canales de audio, ganancia maestra, minipistas, máscaras vectoriales y sus fotogramas clave, subtítulos y transcripciones. `mgt.import_transition` incorpora a la biblioteca las definiciones permitidas por la configuración local.
- `editor_action` permite consultar y cambiar calidad, refresco, velocidad y bucle, además de seleccionar varios clips. `capture_frame` compone el fotograma aunque el monitor esté oculto. Admite PNG, JPEG y fondo opaco o transparente según el formato.
- `editor_runtime` consulta barras de prerender, tramos pendientes, cobertura visual y el trabajo actual o más reciente. Consulta el resultado de un trabajo con su `job_id`. Puede iniciar por alcance, detener y ajustar formato, encoder, tamaño, bitrate, límite, intervalo de espera y pausa por almacenamiento. `storage_inventory` devuelve un `plan_id`. `storage_clean` exige ese ID y categorías de caché regenerable revisadas. Devuelve archivos y bytes retirados.
- `editor_runtime/processing_settings` ajusta los hilos y los motores compatibles. `processing_test` ejecuta la prueba gráfica o consulta la capacidad y última ejecución de otra función. `processing_diagnostics` devuelve el diagnóstico y puede escribirlo como JSON. `transcript_export` devuelve Wordline y admite exportarlo a TXT.
- `editor_history/list` da el historial del proyecto, de lo más reciente a lo más antiguo, con revisión y origen. `editor_history/notifications` consulta los avisos del editor. `media_analysis/list` incluye trabajos MCP y análisis de la interfaz. Durante un análisis se puede consultar su ID con `status` o pedir cancelación con ese ID. `export_sequence/list` muestra las exportaciones directas de interfaz en `inline_jobs`, consultables o cancelables con `status` y `cancel`. La cola persistente conserva su flujo de reintento.

## Liberar y recuperar descargas web

En Prometheus 4, `editor_runtime/web_storage_review` revisa las descargas del proyecto guardado. Devuelve `plan_id`, `eligible_bytes`, rutas, tamaño, `entry_id` y estado de cada archivo. La revisión se comparte conceptualmente con Almacenamiento → Descargas web y se pagina con `offset` y `limit`. Consultar el estado no elimina archivos.

- `eligible` permite incluir el archivo en `web_storage_release`. Indica `plan_id` y los `entry_ids` revisados. Si hay ediciones pendientes, el proyecto se guarda antes de eliminar los archivos. Los medios importados, externos o vinculados a otro proyecto o trabajo se protegen.
- `unverified` identifica una descarga antigua. `web_storage_verify` compara el origen con el archivo local. Los enlaces directos se verifican mientras se reciben, sin ocupar otra copia en disco. El verificador de otros servicios requiere espacio para una descarga temporal. Solo se habilita la limpieza después de verificar los bytes. Vuelve a pedir la revisión tras verificar.
- `released` permite usar `web_storage_restore` con `plan_id` y `entry_ids`. También puedes recuperar un medio liberado con `web_media/resolve`. Si el origen entrega bytes distintos, el resultado es `source_changed` y el clip sigue apuntando a la referencia liberada. `media_relink` permite localizar y validar manualmente otra fuente.
- Cada lote devuelve `job_id`. Usa `web_storage_status` y `web_storage_cancel` con ese ID. Vuelve a pedir la revisión después del trabajo. Los resultados incluyen el estado por archivo y los bytes retirados.
- La liberación conserva la referencia del proyecto. El comprobante situado junto a la descarga guarda su estado y huella. Mantén juntos el proyecto y su carpeta de datos al hacer copias.

## Pulidos de edición de 4.0 beta

- `media.import_local` reutiliza la referencia del mismo archivo local o MGT, incluidas las rutas relativas al proyecto y las URI de archivo en proyectos existentes. La ruta completa distingue archivos con nombres iguales. Los clips nuevos conservan sus propios tiempos y vínculos.
- `media.import_local` acepta `adapt_canvas: true` para copiar las dimensiones de presentación y los fps del primer vídeo si el montaje aún admite la decisión inicial. Si se omite, conserva el lienzo sin abrir un diálogo de interfaz. `sequence.match_source` toma un `asset_id` y ajusta explícitamente dimensiones y fps, con Undo. `get_state` con `scope: "project"` muestra dimensiones, fps, rotación de presentación y portadas adjuntas de los flujos.
- En un efecto `prometheus.image.crop`, usa `effect.set_parameter` con `parameter_id: "center"` y `number: 1` para centrar el contenido o `number: 0` para conservar su posición. Funciona con recortes ya existentes. `inspect_clip` devuelve el ajuste en los parámetros del efecto.
- La entrada numérica del inspector utiliza las mismas operaciones de transformación, efectos, texto, audio y MGT que los controles deslizantes. Para transformaciones expresadas como porcentajes en la interfaz, MCP usa el valor normalizado. Por ejemplo, 75 % se envía como `0.75`.
- `editor_runtime/prerender_start` y Enter abren el mismo cuadro de progreso. Mientras esté activo, se bloquean las ediciones del editor y las mutaciones MCP. `editor_runtime/prerender_status` devuelve `editing_locked` y el total de tramos del trabajo cuando se conoce. `get_state` incluye `prerender_editing_locked`. `prerender_stop` solicita la cancelación y el bloqueo se libera al concluir el trabajo.

## Requisito para funciones nuevas

Cada función que cambie un proyecto o ejecute un flujo de trabajo del editor debe publicar una acción MCP ejecutable o un resultado estructurado consultable con la herramienta que inicia ese flujo. Usa la lógica compartida con la interfaz y conserva las protecciones de revisión, bloqueos, Undo y confirmaciones que correspondan.

Un trabajo en segundo plano debe exponer identidad, alcance, estado final y error. Si el usuario puede cancelarlo en la interfaz, MCP debe poder cancelarlo con la misma identidad. Actualiza el esquema del puente y el catálogo o la documentación en el mismo cambio. Comprueba la ejecución y la lectura posterior a través del puente con proyectos y medios sintéticos. Las preferencias que solo cambian la presentación, las credenciales y los diálogos nativos conservan su tratamiento local.

## Guía MGT

Antes de crear una animación MGT, consulta `mgt_guide` con los temas del encargo. Para un título que acompaña una foto, usa `{"topics":["text","images"]}`. La misma respuesta reúne el contrato común, el ejemplo y los temas seleccionados. La guía funciona con el editor cerrado.

El destino predeterminado es `prometheus_live`. Usa `mgt_standalone` para proyectos del editor MGT completo. Cada destino devuelve sus reglas de tiempo y compatibilidad. Al solicitar un tema fuera del subconjunto en vivo, la respuesta indica cómo trasladarlo al montaje.

Para cambiar un parámetro `font` de un clip MGT, evalúa y aplica `mgt.set_parameter` con `clip_id`, `parameter_id` y el nombre de la familia en `value`. El valor `null` recupera la fuente de la plantilla. La escena debe usar ese parámetro en su render.

Para cargar o reemplazar un parámetro `image`, usa `mgt.set_image` con `clip_id`, `parameter_id` y `resource_path` absoluto a un PNG, JPEG o WebP estático. `evaluate_changelist` valida el archivo y `apply_changelist` guarda una copia en la carpeta de recursos del proyecto. Si el archivo cambia entre ambas llamadas, vuelve a evaluar. `mgt.set_parameter` con `value: null` recupera el valor de la plantilla, y una clave incluida en `mgt_parameters[].options` selecciona una imagen de la plantilla.

Las guías integradas se basan en los prompts que utiliza MGT 1.9.0 y en los contratos de MgtLive, subtítulos y transiciones GPU del editor. Para comprobar una animación en Prometheus, importa el `.mgt.json` con el flujo de evaluación y aplicación, y captura fotogramas interiores con `capture_frame`.

## Ventana compacta de exportación

El lector de la ventana usa el compositor de exportación a resolución reducida. Su barra muestra el intervalo, y los tiradores o «Entrada aquí» y «Salida aquí» ajustan solo el trabajo actual. El menú de rango conserva «Montaje completo» y «Marcas del montaje». Al seleccionar un destino con tramos recuperables, el lector utiliza la revisión guardada y sus marcas de exportación. La reproducción del lector termina en la salida del rango.

- En `export_sequence`, `preflight`, `prepare` y `start` mantienen `range: "all"` y `range: "marked"`. Con `range: "custom"` indica `start_seconds` y `end_seconds`. Los tramos recuperables mantienen sus propios ajustes al reanudar. `allow_offline` conserva la duración del montaje y las advertencias del rango.
- `preview` guarda un fotograma PNG bajo demanda en `frame_path` absoluta. Usa `at_seconds` dentro del rango. Si apuntas `output_path` al MP4 que se puede reanudar, el lector usa su instantánea guardada. El resultado devuelve el tiempo del fotograma, el rango y la revisión.
- `prepare`, `start` y `resume` aceptan `open_folder`, `play_when_done` y `review_cleanup`. Las casillas y los argumentos están desactivados de forma predeterminada. `open_folder` selecciona el archivo en el Explorador. `play_when_done` lo abre con el reproductor asociado en Windows. `status` y `list` informan los resultados en `after_export`.
- `reveal_output` y `play_output` ejecutan esas acciones por `job_id` tras una exportación de vídeo o audio terminada. `review_cleanup` con `job_id` devuelve el mismo plan que la revisión de descargas de 3.58 y requiere tener abierto el proyecto de esa salida. La casilla de la interfaz abre la pestaña Descargas web. La liberación sigue siendo una confirmación separada mediante la revisión de Almacenamiento o `editor_runtime/web_storage_release`.

## Cola de exportación

- Llama a `export_sequence` con `operation: "prepare"`, `output_path` absoluto y, cuando se haya consultado el montaje, `expected_revision`. Puedes fijar el formato y el rango. El resultado `prepared` significa que el trabajo quedó guardado.
- `list` consulta la cola. `run_queue` inicia los preparados y los que quedaron en espera. La cola exporta de uno en uno y pasa al siguiente si alguno falla. Cada trabajo usa la revisión capturada al prepararlo y las rutas de sus medios.
- `status`, `cancel`, `retry` y `remove` usan `job_id`. Al reabrir el editor, el trabajo que se estaba ejecutando aparece como `interrupted`. Un MP4 recuperable puede continuar desde los tramos guardados. Usa `retry` para ese trabajo y `run_queue` para continuar con el resto.
- Durante una sesión MCP inicializada, el puente envía un mensaje `notifications/message` de nivel `error` por cada fallo pendiente. El aviso incluye `event_id` y `job_id`. El puente envía el aviso por su cuenta. El cliente decide cómo mostrarlo o si activa un agente.
- `failures` devuelve la causa de los avisos pendientes y `ack_failure` con `event_id` los marca como revisados. Puedes consultarlos al reconectar. Los trabajos completados y los cancelados se consultan desde la cola.

## Intercambio con Premiere

Usa `premiere_interchange` con rutas absolutas:

- `inspect` recibe `file_path` (.xml o .prproj) y lista los índices, los montajes que usan cada secuencia hija, la selección recomendada, las advertencias de conversión y los medios faltantes. Si indicas `sequence_indexes`, las advertencias se calculan para esa selección.
- `import` abre las secuencias de `sequence_indexes` como montajes de un proyecto Prometheus nuevo. Al omitir los índices, usa las secuencias principales recomendadas. Devuelve avisos y medios pendientes de reenlace. Usa `project_file` para guardar el proyecto resultante. Los cambios sin guardar requieren `discard_unsaved: true`.
- `export` recibe `output_path` (.xml o .prproj) y `sequence_ids` obtenidos con `get_state` en `scope: "project"`. Puedes enviar `expected_project_id` y `expected_revision` para asegurar la selección. Las opciones de entrega son `transitions` (mantener y renderizar, mantener, cortes o renderizar), `nested` (editable o renderizado), `render_mgt`, `collect_media` y `subtitles` (SRT en XML). Para reemplazar el archivo principal se requiere `overwrite: true`.
- `export` devuelve un `job_id`. Usa ese ID con `status` para ver el resultado, incluidas las rutas entregadas y las advertencias, o con `cancel` para detener el trabajo. La entrega sigue en el editor si el cliente MCP se desconecta.
- Si falla una entrega, el puente emite `notifications/message` con el registrador `prometheus.premiere`, el identificador del aviso, la ruta y la causa. El cliente decide si muestra el evento o despierta a un agente. Puedes recuperar los fallos pendientes con `export_sequence` → `failures` y confirmarlos con `ack_failure`.

## Proxy con alfa

Para generar un proxy con alfa en segundo plano, inicia `media_analysis` con `kind: "alpha_proxy"` y el `clip_id` o `asset_id` de un MOV original local. Las operaciones `status` y `cancel` usan el `job_id`. El resultado informa las dimensiones y el número de fotogramas. El proxy vive en la caché local y se utiliza únicamente al reproducir con calidad Automática.

## Seguimiento SAM por MCP en AMD APU

Guarda el proyecto antes de iniciar `media_analysis` con `kind: "sam_track"`. Una capa SAM con semilla puede seguirse con su `mask_id`. Para corregir un fotograma, usa `kind: "sam_seed"` con el mismo `mask_id`, un `at_seconds` en la línea de tiempo y los puntos corregidos. Luego solicita `kind: "sam_track"` con `repair: true` en ese fotograma. La reparación requiere un seguimiento previo que cubra el clip. El resultado informa el número de fotogramas y el proveedor del codificador.

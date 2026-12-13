# Conexión MCP local

Prometheus actúa como servidor de edición mientras está abierto y el botón MCP muestra el estado activo. `McpBridge/Prometheus.McpBridge.exe` convierte el transporte estándar de entrada/salida del cliente MCP al canal local del editor. No necesita un puerto público ni una cuenta externa.

Ejecuta `Configure-Mcp.ps1` desde la carpeta del portable para generar los ejemplos con la ruta real. El script no modifica la configuración de ninguna aplicación. Copia el bloque correspondiente al cliente que utilices y recarga su conexión MCP. No uses una ruta de otra máquina.

El puente y el editor deben ejecutarse con el mismo usuario de Windows. Si Windows deniega el canal, comprueba primero que no se esté ejecutando uno como administrador y otro como usuario normal. La restricción de usuario del canal se conserva.

Herramientas expuestas: `get_state`, `inspect_clip`, `get_catalog`, `evaluate_changelist`, `apply_changelist`, `editor_action`, `editor_history`, `capture_frame`, `project_file`, `media_analysis`, `export_sequence`, `premiere_interchange` y `mgt_guide`.

Consulta `get_catalog` para conocer las operaciones y parámetros exactos de la versión. La edición usa evaluación previa y aplicación del plan; valida el resultado antes de guardar o exportar. La herramienta de estado permite limitar el contexto por rango, según su esquema. Las transcripciones, medios, rutas y capturas pueden contener información privada: compártelos solo con el cliente elegido.

El nombre histórico del servidor en el protocolo es `prometheus-v3-2`; la versión se lee del ensamblado. No es el número de versión de la aplicación. El esquema actual de proyectos sigue siendo `2.0.0`; tampoco equivale a la versión del producto.

En 3.22.2, `get_state` con `scope: "processing"` devuelve hardware, selección por función y último motor comprobado, sin cargar modelos. Comparte los datos de Ajustes → Procesamiento y conserva las once herramientas existentes.

Desde 3.22.3, `media_analysis` abre la ventana de progreso para `whisper` y `sam_track`. Solo se admite uno de estos análisis a la vez. Prometheus pausa el transporte y bloquea las órdenes de edición durante el análisis. El usuario puede cancelarlo en la ventana y MCP puede consultar su `job_id` o cancelar con `operation: "cancel"`. Espera un estado final antes de editar o iniciar otro análisis. Las consultas de estado, catálogo e inspección siguen disponibles.

## Guía MGT

Antes de crear una animación MGT, consulta `mgt_guide` con los temas del encargo. Para un título que acompaña una foto, usa `{"topics":["text","images"]}`. La misma respuesta reúne el contrato común, el ejemplo y los temas seleccionados. La guía funciona con el editor cerrado.

El destino predeterminado es `prometheus_live`. Usa `mgt_standalone` para proyectos del editor MGT completo. Cada destino devuelve sus reglas de tiempo y compatibilidad. Al solicitar un tema fuera del subconjunto en vivo, la respuesta indica cómo trasladarlo al montaje.

Para cambiar un parámetro `font` de un clip MGT, evalúa y aplica `mgt.set_parameter` con `clip_id`, `parameter_id` y el nombre de la familia en `value`. El valor `null` recupera la fuente de la plantilla. La escena debe usar ese parámetro en su render.

Para cargar o reemplazar un parámetro `image`, usa `mgt.set_image` con `clip_id`, `parameter_id` y `resource_path` absoluto a un PNG, JPEG o WebP estático. `evaluate_changelist` valida el archivo y `apply_changelist` guarda una copia en la carpeta de recursos del proyecto. Si el archivo cambia entre ambas llamadas, vuelve a evaluar. `mgt.set_parameter` con `value: null` recupera el valor de la plantilla, y una clave incluida en `mgt_parameters[].options` selecciona una imagen de la plantilla.

Las guías integradas se basan en los prompts que utiliza MGT 1.9.0 y en los contratos de MgtLive, subtítulos y transiciones GPU del editor. Para comprobar una animación en Prometheus, importa el `.mgt.json` con el flujo de evaluación y aplicación, y captura fotogramas interiores con `capture_frame`.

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

Para generar un proxy con alfa en segundo plano, inicia `media_analysis` con `kind: "alpha_proxy"` y el `clip_id` de un MOV original local. Las operaciones `status` y `cancel` usan el `job_id`. El resultado informa las dimensiones y el número de fotogramas. El proxy vive en la caché local y se utiliza únicamente al reproducir con calidad Automática.

## Seguimiento SAM por MCP en AMD APU

Guarda el proyecto antes de iniciar `media_analysis` con `kind: "sam_track"`. Una capa SAM con semilla puede seguirse con su `mask_id`. Para corregir un fotograma, usa `kind: "sam_seed"` con el mismo `mask_id`, un `at_seconds` en la línea de tiempo y los puntos corregidos. Luego solicita `kind: "sam_track"` con `repair: true` en ese fotograma. La reparación requiere un seguimiento previo que cubra el clip. El resultado informa el número de fotogramas y el proveedor del codificador.

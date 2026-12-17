### Flujo de composición en Prometheus

Guarda el JSON como `.mgt.json`. Usa `evaluate_changelist` para comprobar un lote `media.import_local` con `resource_path` absoluto. Para colocarlo en la misma operación, incluye `track_id` y `at_seconds`. Aplica el plan con `apply_changelist` según la revisión del proyecto. Comprueba el gráfico en el monitor con `capture_frame` en instantes interiores de entrada, lectura y salida. MgtLive usa el tiempo de fuente del clip, incluido el recorte y la velocidad.

Si el clip declara un parámetro `font`, usa `mgt.set_parameter` con `clip_id`, `parameter_id` y un nombre de fuente instalada en `value`. `null` restaura el valor de la composición. El render de la escena debe utilizar el parámetro para cambiar la familia visual.

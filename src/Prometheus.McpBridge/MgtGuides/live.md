### Flujo de composición en Prometheus

Guarda el JSON como `.mgt.json`. Usa `evaluate_changelist` para comprobar un lote `media.import_local` con `resource_path` absoluto. Para colocarlo en la misma operación, incluye `track_id` y `at_seconds`. Aplica el plan con `apply_changelist` según la revisión del proyecto. Comprueba el gráfico en el monitor con `capture_frame` en instantes interiores de entrada, lectura y salida. MgtLive usa el tiempo de fuente del clip, incluido el recorte y la velocidad.

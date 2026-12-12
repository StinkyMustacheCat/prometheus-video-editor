## Plantilla para la pista de subtítulos de Prometheus

Entrega una composición v3 en `.wmgt.json` o `.mgt.json`. Declara `kind: "composition"`, `name`, `parameters`, `html`, `css`, `render` y `subtitles: {"version":1,"kind":"template","timing":"word","tail":0.18,"cues":[]}`. El montaje aporta los cues y sus palabras. El JSON de plantilla admite hasta 4 MiB.

Aquí `ctx.time`, `ctx.fps` y `ctx.duration` pertenecen al montaje. Consulta `ctx.subtitles.at(ctx.time)`. Calcula la entrada, el énfasis y la salida respecto de `start` y `end` del cue en segundos. Para usar la cola visual, pide `at(ctx.time, ctx.subtitles.tail)`. Verifica legibilidad en los saltos y en montajes con diferente FPS.

Para aplicar la plantilla a toda la pista, usa `subtitle.load_animation` con `resource_path` o `subtitle.set_animation` con `template_json` en un plan de cambios. Los controles de pista se editan con `subtitle.set_animation_parameter`.

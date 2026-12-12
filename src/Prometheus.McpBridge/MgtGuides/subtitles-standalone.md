## Subtítulos en MGT completo

Crea una composición v3 con `name`, `parameters`, `html`, `css`, `render` y `subtitles` de versión 1. Usa `kind:"template"` y `cues:[]` en una plantilla o `kind:"composition"` con cues reales en una escena. Un cue contiene `start`, `end`, `text` y opcionalmente `words` con tiempos y texto. Los tiempos están en segundos. `timing` admite `cue`, `word` o `estimated`; `tail` va de 0 a 5 s. Trabaja con `ctx.subtitles.at(ctx.time)` y usa tiempos relativos al cue al animar.

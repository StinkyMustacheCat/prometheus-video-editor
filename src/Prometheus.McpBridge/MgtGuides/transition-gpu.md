## Transición GPU para Prometheus

El documento declara `kind:"transition"`, `contractVersion:1`, `renderProfile:"gpu-canvas2d-v1"`, un `id` estable, parámetros y los campos HTML/CSS/render del contrato GPU. `ctx.inputA` y `ctx.inputB` representan el plano saliente y el entrante. Dibújalos en Canvas 2D con `drawImage`; al primer cuadro presenta A y al último B. Usa las operaciones Canvas admitidas por el contrato. `ctx.progress` cubre los extremos, `ctx.fps` es el del montaje y la duración aplicada se expresa en fotogramas dentro de `duration.min/max`.

Guarda un diseño nuevo como JSON e impórtalo desde Transiciones en Prometheus. Por MCP, consulta `get_catalog` con `kind:"transitions"` y usa `transition.apply` para aplicar diseños registrados. La prueba de aceptación es el corte real con los dos planos, incluida la exportación.

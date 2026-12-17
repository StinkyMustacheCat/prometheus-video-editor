## Contrato de composición

Entrega un archivo `.mgt.json` con `kind: "composition"`, `version`, `name`, `parameters`, `html`, `css` y `render`. Los tres últimos son cadenas JSON. `render` contiene el cuerpo síncrono que recibe `ctx`. Usa v2 para composición 2D y v3 para incorporar imágenes estáticas. `recommended` puede definir `duration` en segundos y `aspect` como `horizontal`, `vertical`, `square` o `classic`.

Con `ctx.root` selecciona tus nodos. `ctx.width` y `ctx.height` son dimensiones de diseño. Cada fotograma debe poder reconstruirse a partir de `ctx.params`, `ctx.time` o `ctx.progress`. Una composición normal usa un reloj interno de 60 FPS. `progress` llega a 1 en el último fotograma. Usa `ctx.random(i)` si necesitas variaciones repetibles. Escribe las transformaciones, la opacidad y el recorte de cada fotograma sin depender de llamadas anteriores, temporizadores o red.

Declara controles con `id`, `label`, `type` y `default`. Usa IDs únicos. Los tipos comunes son `text`, `number`, `color`, `boolean`, `select` y `font`. En números, declara `min`, `max` y `step`. Para un gráfico superpuesto, deja transparente el fondo del lienzo.

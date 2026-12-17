## Títulos y texto animado

Diseña la jerarquía y el ritmo según el encargo. Prevé una entrada legible, un tramo de lectura y una salida si el montaje la necesita. Para variar el lenguaje visual puedes revelar palabras con una máscara, desplazar líneas en tiempos escalonados o animar un acento gráfico con otro ritmo. Coloca el texto editable mediante `textContent` y usa una fuente instalada. `recommended.duration` fija la duración sugerida. El movimiento lo produce el cálculo que haces con el reloj.

Ejemplo mínimo de entrada y salida. Puedes cambiar la composición y las curvas según el diseño:

```json
{
  "kind": "composition",
  "version": 2,
  "name": "Rótulo",
  "recommended": {"duration": 3, "aspect": "horizontal"},
  "parameters": [{"id":"title","label":"Título","type":"text","default":"Explora"}],
  "html": "<div id='r'><span></span></div>",
  "css": "#r{position:absolute;left:10%;top:65%;overflow:hidden;color:#fff;font:700 96px Arial}#r span{display:block}",
  "render": "const n=ctx.root.querySelector('#r span'); const clamp=x=>Math.max(0,Math.min(1,x)); const enter=1-Math.pow(1-clamp(ctx.progress/0.24),3); const leave=clamp((ctx.progress-0.80)/0.20); n.textContent=ctx.params.title; n.style.transform='translateY('+((1-enter-leave)*110)+'%)'; n.style.opacity=String(1-leave);"
}
```

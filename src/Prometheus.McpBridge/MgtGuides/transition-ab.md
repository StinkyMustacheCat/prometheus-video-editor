## Transición A/B por Chromium en MGT completo

Declara `kind:"transition"`, `contractVersion:1`, `id`, parámetros y los campos HTML/CSS/render. En esta variante, el anfitrión entrega imágenes A/B al motor; `ctx.inputA` y `ctx.inputB` están listas para Canvas. Mantén el primer y último cuadro coherentes con el corte y reconstruye cada cuadro desde `ctx.progress`. Verifica el contrato A/B con el anfitrión que lo implemente.

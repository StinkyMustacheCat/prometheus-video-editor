## Movimiento 2D

Usa hijos de `ctx.root` con HTML/CSS, SVG inline o Canvas 2D. Calcula las posiciones a partir de las dimensiones del lienzo. Para un desplazamiento con entrada suave, acota el progreso local a 0…1 y remapéalo con `1 - (1 - p) ** 3`. Usa ventanas de tiempo distintas para elementos secundarios y deja espacio para leer los elementos principales.

En Canvas ajusta el tamaño al lienzo, limpia el cuadro y redibuja los elementos en orden. Para partículas reproducibles usa índices fijos con `ctx.random(i)`. Prueba también un salto hacia atrás para detectar dependencias del cuadro anterior.

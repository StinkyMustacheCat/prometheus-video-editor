## Imágenes estáticas

Usa v3. Declara el parámetro `{"id":"photo","label":"Imagen","type":"image","default":"photoA"}`. La clave `photoA` identifica un objeto en `resources` con `name`, `mime`, `width`, `height` y `data`. `data` es el base64 puro de los bytes de un archivo real. Haz que una herramienta lea e incruste esos bytes, y conserva el alfa de un PNG. Para una plantilla pendiente de cargar, usa `default:""` y `resources:{ }`.

Con HTML usa `<img data-mgt-image="photo" alt="">`. El atributo identifica el parámetro. Conserva el nodo y anima su contenedor con encuadre por `object-fit`, recorte, escala o desplazamiento. En Canvas, `ctx.image(ctx.params.photo)` devuelve el recurso o null. Usa su `element` en `drawImage`.

En Prometheus 3.33.0, Básicos permite cargar o reemplazar una imagen PNG, JPEG o WebP estática en ese parámetro. La imagen pertenece al clip y se guarda con los recursos del proyecto. Restablecer recupera el valor declarado por la plantilla.

El generador MGT admite raster PNG, JPEG y WebP estático y SVG estático validado. Como límites de empaquetado, usa hasta 8 imágenes, 10 MB por raster, 4096 px por lado, 16 MP por imagen, 32 MP raster acumulados y 25 MB entre recursos. El archivo JSON completo, incluido el base64, debe caber en 36 MB. Anima una imagen real y comprueba que se vea en varios instantes interiores.

# Red local del paquete sin conexión

Este módulo pertenece a la aplicación de escritorio abierta con un paquete de examen local. No usa el backend de admisión ni aparece en el modo conectado.

## Flujo

- Un administrador inicia el listener TCP local en el puerto `47841`.
- Los nodos anuncian el paquete, proceso, usuario y laptop por difusión UDP en el puerto `47842`.
- La identidad del grupo se deriva de la clave común del padrón para que distintas cuentas de operador del mismo paquete puedan encontrarse aunque cada una tenga su propio identificador de resultados.
- Los clientes detectan un administrador y se vinculan desde el panel; pueden elegir un nodo o pedir conexión automática.
- Los conteos del equipo se actualizan cada 10 segundos. Un administrador puede marcar su nodo central y compartir sus reportes agregados con ese administrador.
- Se mide el tiempo de respuesta de cada servidor detectado. La señal y el adaptador se consultan localmente en cada laptop y viajan con su reporte.
- El servidor guarda los reportes cifrados en el perfil local de Windows. Las entradas se reemplazan por identificador de equipo, por lo que reenviar un reporte no lo duplica.

## Datos compartidos

Se envían el usuario local, nombre del equipo, proceso, adaptador/señal Wi-Fi y conteos de ingresos por puerta, verificaciones biométricas y reintentos duplicados en esa laptop. No se envían DNI, fotos, capturas, plantillas biométricas ni incidencias. Por eso el reporte no puede detectar si un mismo DNI fue registrado en dos laptops distintas.

## Red requerida

La app comparte datos sobre una LAN ya establecida. Para que el descubrimiento automático funcione, los equipos deben estar en la misma subred y Windows debe permitir tráfico privado en UDP `47842` y TCP `47841`. Si la difusión UDP está bloqueada, se puede conectar por dirección IP.

Este módulo no fuerza ni configura la asociación Wi-Fi ni inicia el hotspot de Windows. El adaptador y el controlador determinan si el equipo puede ofrecer un hotspot y cuántos clientes admite. La conexión desde el panel vincula la aplicación con un administrador que ya es alcanzable en la LAN; no migra automáticamente la laptop a otra red Wi-Fi. Los servidores en redes aisladas no pueden centralizar datos hasta que exista un enlace entre sus LAN.

# Inicio en Windows

Abra `Iniciar.cmd` para compilar el proyecto de escritorio en Release con el
SDK de .NET e iniciar la aplicación. El lector Futronic requiere el runtime
de .NET Desktop de 32 bits. Se admite .NET Desktop 8 o una versión posterior.

La ventana de inicio de sesión se comprobó en este equipo con .NET Desktop 10
de 32 bits. El registro, la captura con lector y la sincronización todavía
requieren validación; abrir la ventana no comprueba esas operaciones.

## Importación de huellas

Seleccione la carpeta `fingers` de un único proceso o etapa y mantenga marcado
**Omitir ya importados** para reanudar una carga incompleta. No se limita el
número de postulantes a 50. La carga masiva con sesión de administrador está
separada del límite de solicitudes normales y trabaja por lotes con concurrencia
controlada. El servidor valida el rol real y la institución; una API key o un
rol declarado por el cliente no habilitan este modo. Si otro límite devuelve
HTTP 429, el cliente espera y reintenta respetando `Retry-After`; se puede detener durante esa espera.
El resumen distingue huellas subidas, existentes, fallidas y pendientes, y el
detalle conserva todas las entradas. Las carpetas de fotografías se excluyen.
Si hay capturas con el mismo DNI y mano en varias subcarpetas, se solicita
seleccionar la etapa correspondiente en lugar de reemplazarlas silenciosamente.

## Inicio del servidor

Abra `Iniciar-Servidor.cmd` para iniciar MySQL de Laragon, Redis y la API Python.
El inicio prepara las tablas y verifica una extracción y comparación con SourceAFIS
antes de abrir la API en `http://127.0.0.1:8080/docs`. Mantenga esa ventana abierta.
Si MySQL no puede iniciarse por permisos, inícielo desde Laragon y repita.
Después abra `Iniciar.cmd` para usar el escritorio C#.

El cliente espera la API en `http://127.0.0.1:8080`. Para habilitarla:

1. Inicie MySQL en Laragon y revise `DATABASE_URL` en `biometric-api/.env`.
2. Desde `biometric-api`, ejecute `powershell -ExecutionPolicy Bypass -File .\Preparar-MySQL.ps1`.
   Crea un entorno con Python de Laragon (o Python 3.12), instala dependencias,
   crea la base, ejecuta las migraciones y vincula la clave del escritorio.
3. Configure Redis y los JAR de SourceAFIS en `.env`. Conserve `SECRET_KEY`
   si utiliza datos cifrados anteriores.
4. Ejecute `powershell -ExecutionPolicy Bypass -File .\Iniciar-API.ps1`.

El servidor usa MySQL 8.0.13 o posterior. Los datos históricos de PostgreSQL
requieren una migración aparte.

Para compilar en un equipo nuevo, el SDK debe poder restaurar las dependencias
desde NuGet o desde un origen local.

## Archivos para publicar

Si se copia el proyecto manualmente, use las exclusiones de ambos `.gitignore`.
El archivo `biometric-api/.env.example` sirve de plantilla para configurar el
servidor. Los datos de `biometric-api/storage`, el archivo `registro.txt` y la
configuración real de `biometric-api/.env` se gestionan fuera del código fuente.
El cliente requiere las dos DLL de Futronic que están junto al proyecto C#.

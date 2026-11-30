# Opticloud ✦

App **gratuita y de código abierto** para Windows 11 que vive en la bandeja del sistema y hace tres cosas:

- **Seguridad**: vigila persistencia, procesos raros, red y Defender, y avisa en español.
- **Orden**: propone dónde va cada archivo (Escritorio, Descargas, por disco) y los encuentra al instante (Ctrl+Alt+F).
- **Espacio**: muestra lo que sobra o no se usa, para que **tú** decidas qué se borra.

**Regla número uno: Opticloud solo propone.** No mueve, borra ni cambia nada sin tu clic. Todo queda en un historial con "Deshacer", y lo que se "borra" va primero a una cuarentena de 30 días. Es 100 % local: sin telemetría.

> 🧪 **Es un experimento personal que quiero compartir.** Lo hice para mi propia PC y lo uso a diario, pero no es un producto terminado. Úsalo bajo tu propio criterio y con respaldo de tus archivos importantes.

## Descargar y probar

1. Descarga **`OpticloudSetup.exe`** desde [Releases](../../releases).
2. Ábrelo: te saluda por tu nombre, se instala para tu usuario (sin admin) y te pregunta si quieres que arranque con Windows.
3. Windows mostrará **"Windows protegió su PC"** porque el instalador no está firmado (un certificado de firma cuesta dinero). Pulsa *Más información* > *Ejecutar de todas formas*.
4. La primera vez, revisa **Ajustes**: las carpetas por defecto son las de mi PC (por ejemplo `D:\Universidad`, `E:\` para música). Lo que no exista en la tuya se ignora.

Para desinstalarlo: **Configuración > Aplicaciones > Opticloud**. Te pregunta si quieres conservar tu historial y la cuarentena.

## ⭐ Si te sirve

Se agradece una **estrella** en el repo. Y si usas el código para crear algo todavía mejor, ¡genial! Esa es la idea.

## Licencia y arte de terceros

El **código** es [MIT](LICENSE): puedes usarlo, modificarlo y redistribuirlo libremente manteniendo el aviso de licencia.

Las **imágenes** (el ícono y las ilustraciones de la interfaz, en `assets/`) **no son mías**: son arte de terceros que pertenece a sus autores y están aquí solo como parte de este experimento, sin fines comerciales. **No están cubiertas por la licencia MIT.** Si reutilizas el proyecto, cámbialas por arte propio o con una licencia que lo permita. Si eres autor de alguna y quieres que la quite, abre un *issue* y la retiro.

El diseño del proyecto está en [docs/DISENO_FASE1.md](docs/DISENO_FASE1.md).

## Estructura

```
src/Opticloud.Core     índice, búsqueda, lector .rpp, análisis REAPER, espacio, reglas (simulación), zonas protegidas
src/Opticloud.Agent    prototipo del agente: bandeja + atajo global + buscador + vigilante de archivos
src/Opticloud.Cli      herramienta de desarrollo (solo lectura) para validar contra la PC real
tests/Opticloud.Tests  pruebas automáticas; solo usan archivos falsos en _sandbox\
tools/                 scripts de medición
docs/                  informe de la Fase 0 y diseño de la Fase 1
config.ejemplo.toml    configuración comentada
```

## Instalación (para tu usuario, sin admin)

```powershell
.\tools\instalar-usuario.ps1 -Atajo 'Ctrl+Alt+F' -ArranqueAutomatico
```

Instala en `%LOCALAPPDATA%\Programs\Opticloud` y guarda los datos en `%LOCALAPPDATA%\Opticloud`. El arranque automático es una tarea programada de tu usuario que arranca 90 s después de iniciar sesión; se desactiva en Ajustes.

## Requisitos

- Windows 11 x64
- .NET 10 SDK (`winget install Microsoft.DotNet.SDK.10`)

Para generar el instalador: `.\tools\crear-instalador.ps1` → `dist\OpticloudSetup.exe`.

Recomendado: desactivar la telemetría de la CLI de .NET definiendo la variable de entorno `DOTNET_CLI_TELEMETRY_OPTOUT=1`.

## Comandos

```powershell
dotnet test tests\Opticloud.Tests
dotnet run --project src\Opticloud.Cli -- rpp "E:\ruta\proyecto.rpp"
dotnet run --project src\Opticloud.Cli -- reaper E:\ D:\
dotnet run --project src\Opticloud.Cli -- space
```

Ninguno de los comandos de la CLI modifica tus archivos. `index` y `search` escriben solo la base de datos que les indiques; usa una ruta dentro de `_sandbox\`.

## Reglas especiales de REAPER

- Una carpeta que contiene un `.rpp` es una unidad: se mueve completa o no se toca.
- Cualquier archivo que use **cualquier** `.rpp` queda fijado y nunca se mueve suelto.
- Un proyecto con audios fuera de su carpeta es **frágil**. Opticloud no lo toca y te recomienda consolidarlo desde REAPER con *File > Save project as* y la opción *Copy all media into project directory*.
- Opticloud nunca edita un `.rpp`. Con REAPER abierto, no analiza nada de música.

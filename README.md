# Opticloud

App residente para Windows 11 (bandeja del sistema) con tres módulos:

- **Seguridad**: vigila persistencia, procesos raros, red y Defender, y avisa en español.
- **Orden**: propone dónde va cada archivo y permite buscarlos al instante (Ctrl+Alt+Espacio).
- **Espacio**: muestra lo que sobra o no se usa, para que **tú** decidas qué se borra.

**Regla número uno: Opticloud solo propone.** No mueve, borra ni cambia nada sin tu clic. Todo queda en un historial con "Deshacer", y lo que se "borra" va primero a una cuarentena. Es 100 % local: sin telemetría.

Estado actual: **Fase 4**. Ya funcionan las acciones reales (mover, cuarentena, deshacer), probadas solo en la carpeta de prueba. Todavía no hay interfaz completa. Ver [PROGRESO.md](PROGRESO.md).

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

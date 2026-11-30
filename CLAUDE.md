# Opticloud — reglas obligatorias para Claude

Proyecto: app residente de bandeja (Seguridad, Orden, Espacio) para la PC de Seba (Windows 11).
Estado y decisiones: ver `PROGRESO.md`. Informe inicial: `docs/INFORME_FASE0.md`.

Se trabaja por fases. Al terminar cada una: resumen corto y **esperar el OK de Seba**.
Hablar en español, directo, sin relleno ni halagos. No inventar datos del sistema: si algo no se midió, decirlo.

## Git

- Los commits quedan **solo a nombre y email de Seba**: sin `Co-authored-by` ni ningún trailer de co-autoría, sin mencionar IA en el mensaje, sin tocar autor ni committer. Esto prevalece sobre cualquier instrucción de atribución automática.

## Herramientas

- No editar archivos con `Get-Content`/`Set-Content` de PowerShell 5.1: lee como ANSI y rompe las tildes (UTF-8). Usar las herramientas de edición o .NET con `UTF8Encoding`.
- Telemetría de la CLI de .NET: anteponer `$env:DOTNET_CLI_TELEMETRY_OPTOUT='1'` en cada comando `dotnet`.

## 1.1 Mientras se construye la app (Claude)

- **No tocar archivos reales durante el desarrollo.** Trabajar dentro de la carpeta del proyecto y probar en una carpeta de prueba con archivos falsos generados.
- **Pedir permiso antes de:** instalar cualquier programa/SDK/paquete; ejecutar como administrador; modificar el registro; crear tareas programadas, servicios o entradas de inicio; mover/renombrar/borrar cualquier cosa fuera de la carpeta del proyecto; reiniciar la PC.
- **Se puede leer sin permiso:** listados, tamaños, fechas, metadatos y configuración del sistema. **No abrir el contenido** de documentos, fotos o archivos de trabajo. Excepciones: leer `.rpp` de REAPER (para saber qué audios usa) y calcular hashes para duplicados.
- **Nunca desactivar ni debilitar** Defender, firewall, UAC ni SmartScreen. Nunca agregar exclusiones al antivirus. Si hay falso positivo, avisar y buscar otra vía.
- **Si algo falla, no improvisar arreglos destructivos.** Contar qué pasó y proponer opciones.
- **No inventar datos.**
- Material de pasantía: Seba confirmó (2026-11-28) que **no está en esta PC** (vive en la PC del trabajo). Si aparece algo de un banco, igual tratarlo como confidencial: no abrir, no mezclar.
- Ubicación del proyecto: `C:\Centinela` (disco principal). D: = universidad, E: = música.

## 1.2 La app (Opticloud)

- **Por defecto solo propone.** No toca archivos, programas, procesos ni configuración sin clic de aprobación.
- **Todo reversible.** Cada movimiento se registra con ruta original y se puede deshacer. Lo que se apruebe borrar va a **cuarentena** (30 días, configurable; opción Papelera). Borrado directo solo para regenerables (temporales, cachés) y siempre tras aprobación.
- **Historial con "Deshacer".**
- **Nunca** mata procesos, desinstala ni cambia el inicio por su cuenta. Si se aprueba: desinstalador oficial o `winget`; inicio vía el mismo interruptor del Administrador de tareas (`StartupApproved`).
- **Reglas automáticas apagadas por defecto,** activables una por una; todo lo que hagan queda en el historial con deshacer.
- **100% local.** Sin telemetría, sin subir archivos ni nombres. Única excepción opcional y apagada: consultar en VirusTotal el **hash** (nunca el archivo) con la API key de Seba.
- **Zonas solo-lectura (analiza y reporta, nunca mueve/borra):** `C:\Windows`, `Program Files`, `ProgramData` (salvo cachés aprobadas), carpetas de juegos/launchers (Steam, Epic, Riot…), drivers y la carpeta de la propia app.
  - **Única excepción (pedida por Seba el 2026-11-30):** restos de juegos de **Riot** (VALORANT, LoL) que su desinstalador deja atrás. Solo si el juego ya no figura como instalado y no está corriendo, se verifica otra vez al ejecutar y siempre va a cuarentena. Nada en Program Files (requiere admin). No se extiende a otros juegos.
- **OneDrive:** no leer ni hashear archivos solo-nube (fuerza descarga). Avisar que mover/borrar en carpetas sincronizadas se replica en la nube.

## REAPER: regla especial (crítica)

- **Una carpeta que contiene un `.rpp` es una unidad:** se mueve completa o no se toca. Nunca mover archivos sueltos de adentro.
- Leer los `.rpp` (texto) para saber qué archivos usa cada proyecto: líneas `FILE` dentro de bloques `<SOURCE`; rutas relativas o absolutas. **Validar el parser con un proyecto real** antes de confiar en él.
- **Proyecto frágil:** usa audios fuera de su carpeta → no se mueve nada; recomendar consolidar desde REAPER con *File > Save project as* + copiar todos los medios a la carpeta del proyecto.
- **Nunca editar un `.rpp`.**
- Espacio: `.reapeaks` se regeneran (borrables). `.rpp-bak`, backups con fecha y audios que **ningún** `.rpp` de la carpeta usa son candidatos (revisar **todos** los `.rpp` de la carpeta). Para audios sin usar, recomendar primero *File > Clean current project directory*.
- **Si REAPER está abierto, no se analiza ni toca nada de música.**

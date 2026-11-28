# Fase 1 — Diseño de Opticloud

Estado: **propuesta, pendiente de aprobación**. Nada de esto está programado.
Las cifras de rendimiento marcadas *(est.)* son estimaciones; se miden de verdad en la Fase 2 (prototipo) y la Fase 6.

---

## 1. Stack

### Comparación (máx. 3 opciones)

| | **C# / .NET 10 LTS** | Rust | Python 3.15 |
|---|---|---|---|
| RAM del agente en reposo *(est.)* | 30–50 MB (WinForms mínimo + SQLite) | 5–15 MB | 35–60 MB (intérprete + pywin32) |
| CPU en reposo | ~0% si es por eventos | ~0% | ~0% pero el GIL y los hilos de polling cuestan algo más |
| APIs de Windows | Nativas o P/Invoke: registro, WMI, WinVerifyTrust, contadores, toasts, bandeja, named pipes con ACL | `windows-rs`, completas pero de bajo nivel | pywin32/ctypes, funciona pero frágil |
| Falsos positivos del AV al empaquetar | Bajos (ejecutables .NET normales) | Bajos | **Altos** (PyInstaller y Nuitka se marcan a menudo) |
| Mantenimiento para ti | Medio: sintaxis cercana a Java y Python, buen tooling en VS Code | **Difícil**: ownership y lifetimes, curva fuerte | Fácil |
| Interfaz | WPF con tema Fluent oscuro nativo (.NET 9+) | Débil (egui/Tauri) | Débil (Qt pesa 80 MB o más) |

**Recomendación: C# con .NET 10 LTS** (soportado hasta nov-2028). Rust gana en RAM, pero los dos cumplen el objetivo de <60 MB, y Rust te costaría mucho mantenerlo. Python queda descartado por los falsos positivos del antivirus y por la RAM.

**Riesgo honesto con .NET:** cumplir <60 MB es *probable pero no seguro* si el agente carga WinForms para la bandeja y el buscador. Por eso el primer entregable de la Fase 2 es un **prototipo medido** (bandeja + atajo + SQLite + vigilante). Si pasa de 60 MB, tengo dos planes B: bandeja y buscador por Win32 puro con NativeAOT (~15–25 MB *(est.)*), o subir el objetivo con tu OK.

"RAM del agente" = *conjunto de trabajo privado* (la columna "Memoria" del Administrador de tareas). No se harán trucos tipo `EmptyWorkingSet` para maquillar la cifra.

### Herramientas a instalar (con tu permiso, en su momento)

| Qué | Cuándo | Cómo |
|---|---|---|
| .NET 10 SDK (10.0.404 en winget, de Microsoft) | Inicio de la Fase 2 | `winget install Microsoft.DotNet.SDK.10` |
| Inno Setup (instalador) | Fase 5 | winget, o lo discutimos |

Paquetes NuGet previstos, todos de Microsoft o muy establecidos: `Microsoft.Data.Sqlite`, `System.IO.Hashing` (XxHash3/XxHash128), `Microsoft.Windows.CsWin32` (generador de P/Invoke), `Tomlyn` (config TOML) y `CommunityToolkit.WinUI.Notifications` (toasts). Los tests usan xUnit.

---

## 2. Arquitectura

```
┌─────────────── Opticloud.Agent.exe (usuario normal, siempre residente) ───────────────┐
│ Bandeja (verde/amarillo/rojo) · Atajo global · Buscador mini (popup)                    │
│ Planificador: modo silencio · detector de inactividad · cola de trabajo pesado        │
│ Vigilantes por eventos: FileSystemWatcher (carpetas), RegNotifyChangeKeyValue (Run…), │
│   hosts, Internet Settings                                                             │
│ Sondeos baratos: procesos (3 s), puertos (60 s), Defender (30 min), GPU/CPU (10 s)     │
│ Núcleo: Índice SQLite · Motor de reglas (simulación) · Ejecutor con diario · Cuarentena│
│ Servidor IPC: named pipe, solo el SID del usuario actual (sin puertos de red)          │
└────────────┬──────────────────────────────────────────────────────┬───────────────────┘
             │ pipe                                                 │ ShellExecute "runas" (UAC)
┌────────────▼───────────────┐                         ┌────────────▼────────────────────┐
│ Opticloud.UI.exe (WPF)      │                         │ Opticloud.Elevated.exe          │
│ Se abre al pedirla, el      │                         │ Proceso de un solo uso. Solo    │
│ proceso termina al cerrarla │                         │ operaciones fijas: leer Prefetch,│
│ (memoria liberada al 100%)  │                         │ log Security, limpiar Windows\Temp│
└─────────────────────────────┘                         └─────────────────────────────────┘
```

- **El buscador va dentro del agente.** WPF tarda en abrir en frío entre 0.5 y 1 s *(est.)*, demasiado para un atajo tipo Spotlight. Una ventanita ligera dentro del agente aparece en menos de 100 ms *(est.)*. El resto de la interfaz va en el proceso WPF aparte.
- **Base de datos:** `%LOCALAPPDATA%\Opticloud\opticloud.db` (SQLite en modo WAL). Contiene el índice, las etiquetas, el historial y diario, la línea base de seguridad, las alertas y la lista de confianza.
- **Configuración:** `%LOCALAPPDATA%\Opticloud\config.toml`, legible y comentada. Se valida al cargar; si es inválida, se usan los valores por defecto y se avisa, nunca se adivina.
- **Secreto (API key de VirusTotal):** cifrado con DPAPI del usuario, nunca en texto plano en el TOML.

### Cómo se cumplen los objetivos de rendimiento

| Objetivo | Mecanismo | Cifra |
|---|---|---|
| CPU en reposo <0.5% | Todo por eventos; los sondeos hacen diferencias (deltas) y duran milisegundos | Se mide en la Fase 6 |
| RAM del agente <60 MB | Ver el riesgo de arriba | Prototipo en la Fase 2 |
| Arranque diferido 1–2 min | Tarea programada con retraso de 90 s | — |
| Sin escaneos completos repetidos | Índice inicial una vez, luego FileSystemWatcher. Si su búfer se desborda, se reescanea **solo** esa carpeta | ~12 000 entradas medidas hoy; enumerarlas tarda unos 1.5 s |
| USN journal | **No se usa.** Con 12 000 archivos no se justifica y exige más permisos | — |
| Trabajo pesado solo en inactividad | Más de 5 min sin teclado ni ratón (`GetLastInputInfo`), sin modo silencio y con el hilo en `THREAD_MODE_BACKGROUND_BEGIN` (baja prioridad de CPU y de E/S) | — |
| Búsqueda <100 ms | SQLite FTS5 con tokenizador trigram (encuentra subcadenas) sobre unas 12 000 filas | <10 ms *(est.)* |

### Modo silencio

Se revisa cada 5 s; cuesta menos de 1 ms. Se activa si se cumple cualquiera de estas condiciones:
- Hay un proceso de la lista configurable: `reaper.exe`, `obs64.exe`, `TikTok LIVE Studio.exe`, `veadotube mini.exe`.
- Hay un proceso cuyo ejecutable está bajo `steamapps\common\`, `Epic Games\` o `Riot Games\`, salvo los launchers y Wallpaper Engine.
- `SHQueryUserNotificationState` devuelve pantalla completa D3D o modo presentación.

Mientras dura, se pausa toda la cola de trabajo y solo se notifica lo Urgente. Los vigilantes por eventos siguen anotando sin procesar.

---

## 3. Permisos

| Operación | Permiso | Notas |
|---|---|---|
| Índice, reglas, cuarentena en tus carpetas | Usuario | |
| Leer Run HKCU/HKLM, tareas, servicios, WMI, puertos, firma de ejecutables, Defender (estado y detecciones), UserAssist, contadores de GPU | Usuario | Verificado hoy sin admin |
| Línea de comandos de procesos de **otros** usuarios o SYSTEM | Admin | Sin admin solo se ven tus procesos |
| Prefetch, log Security (logons fallidos, cuentas nuevas) | Admin, con UAC y bajo demanda | Botón "Revisar con permisos de administrador" |
| `C:\Windows\Temp`, DISM | Admin, con UAC | Para Windows se prefiere lanzar Storage Sense o el Liberador de espacio |
| Instalación | Admin, **una sola vez** | Va a `C:\Program Files\Opticloud` |

**Por qué instalar en Program Files aunque el agente no sea admin:** el ejecutable `Opticloud.Elevated.exe` se ejecuta con UAC. Si viviera en una carpeta donde tu usuario puede escribir, un malware podría reemplazarlo y conseguir admin la próxima vez que aceptaras el UAC. En Program Files tu usuario no puede modificarlo. Además, ningún componente carga DLL ni scripts desde carpetas escribibles (`SetDefaultDllDirectories` limitado a System32 y la carpeta de la app).

**Nada arranca elevado de forma automática.**

### Arranque automático: tarea programada (elegida) frente a la clave Run de HKCU

| | Tarea programada al iniciar sesión | Run HKCU |
|---|---|---|
| Retraso nativo | **Sí** (90 s) | No; habría que dormir dentro de la app, que ya estaría cargada |
| Reinicio si falla | Sí | No |
| Requiere admin | No (es una tarea de tu usuario) | No |
| Aparece en la pestaña Inicio del Administrador de tareas | No | Sí |

Elijo la **tarea programada** porque da el retraso real sin consumir nada durante el arranque. Se crea solo con tu permiso (Fase 5) y se activa o desactiva desde Ajustes.

### Seguridad de la propia app

- Sin puertos de red. IPC por named pipe con `PipeOptions.CurrentUserOnly` y ACL limitada a tu SID.
- Ningún comando se arma con cadenas: siempre `ProcessStartInfo.ArgumentList`, que escapa cada argumento. Ejemplo: Defender se invoca como `MpCmdRun.exe -Scan -ScanType 3 -File <ruta>`, con la ruta como un argumento aparte.
- `Opticloud.Elevated` acepta solo un **enum** de operaciones con argumentos validados (rutas canónicas y dentro de una lista blanca). Nada de "ejecutar lo que me pasen".
- Toda ruta se canonicaliza (`GetFullPath`, se resuelven reparse points y junctions) antes de comprobar zonas protegidas, para evitar escapes con `..` o enlaces.
- Sin telemetría. La consulta a VirusTotal envía **solo el SHA-256**, viene apagada y usa tu API key.

---

## 4. Estructura del proyecto

```
C:\Centinela\
  CLAUDE.md  PROGRESO.md  README.md  config.ejemplo.toml
  docs\        INFORME_FASE0.md, DISENO_FASE1.md
  src\
    Opticloud.Core\        índice, parser .rpp, reglas, plan/ejecutor, diario, cuarentena, espacio
    Opticloud.Security\    línea base, detectores, MITRE, lista de confianza
    Opticloud.Agent\       bandeja, atajo, buscador, planificador, vigilantes, IPC
    Opticloud.UI\          WPF (pestañas)
    Opticloud.Elevated\    operaciones fijas con UAC
  tests\
    Opticloud.Tests\       xUnit
    Fixtures\              generador de la carpeta falsa (incluye proyectos REAPER falsos)
  installer\               Inno Setup (Fase 5)
```

Carpeta de prueba: `C:\Centinela\_sandbox\`, regenerada en cada prueba. **Ningún test toca rutas fuera de `_sandbox`**: los tests validan esto y fallan si alguna ruta escapa.

---

## 5. Motor de acciones (común a Orden y Espacio)

1. **Análisis**: produce un **Plan**, una lista de acciones propuestas, cada una con su motivo, riesgo, tamaño y si es reversible. No toca nada.
2. **Vista previa**: muestra el árbol antes y después, con casillas por acción, por carpeta o para todo.
3. **Ejecución**, solo lo aprobado y con diario de escritura anticipada:
   - Anota la intención (origen, destino, tamaño, fecha de modificación, hash parcial).
   - Ejecuta la acción.
   - La marca como hecha.

   Si la app se corta a mitad, al arrancar reconcilia el diario.
4. **Deshacer**: mueve de vuelta solo si el archivo en el destino sigue siendo el mismo (mismo tamaño, fecha y hash parcial). Si cambió, avisa y no fuerza nada.

**Validaciones antes de cada acción** (si alguna falla, la acción se descarta):
- No está en una zona protegida.
- No está dentro de una carpeta REAPER, salvo que se mueva la unidad completa.
- No es un archivo solo-nube.
- REAPER no está abierto, si la acción toca música.
- No hay conflicto de nombre. Si lo hay, se propone el sufijo ` (2)` y nunca se sobrescribe.
- Hay espacio en el destino.

**Cuarentena**: `<unidad>:\.opticloud-cuarentena\` en la **misma unidad** que el archivo. Mover dentro de una unidad es un simple renombrado: instantáneo y sin copiar. Queda oculta y con ACL solo para tu usuario. Por defecto 30 días; al vencer, **pregunta** antes de vaciar. Muestra por separado el "espacio liberado" y el "espacio que se liberará al vaciar". Opción en Ajustes: usar la Papelera de Windows en su lugar.

---

## 6. Módulo Orden

### Carpetas vigiladas (por defecto)

`Descargas`, `Escritorio`, `Documentos`, `Música`, `Imágenes`, `Vídeos`, `D:\Universidad`, `D:\Certrificados`, `D:\Curso Linux y Hacking` y `E:\` (música).

**Zonas excluidas por defecto:** carpetas de partidas guardadas y de programas dentro de Documentos (`Dead Space (2023)`, `CAPCOM`, `League of Legends`, `CD Projekt Red`, `NFS Most Wanted`, `Marvel`, `Rainmeter`, `Topaz*`, `Virtual Machines`, `Visual Studio 18`, `My Web Sites`, `IISExpress`, `MATLAB`, `OneNote Notebooks`, `Custom Office Templates`). **Moverlas rompería juegos y programas.** Solo se indexan para la búsqueda.

### Estructura propuesta (respeta lo que ya usas)

```
D:\Universidad\
  4to Semestre\<Materia>\              (se queda como está)
  5to Semestre\<Materia>\              ← corregir el typo "Sesmetre" (propuesta, con tu OK)
D:\Certificados\                       ← typo "Certrificados" (propuesta)
  Cisco\  AWS\  Red Hat\
E:\                                    (música: no se reorganiza nada sin un análisis de .rpp aprobado)
C:\Users\Sebastián\
  Proyectos\  Libro\  Web\  Marca\  Contenido\TikTok\  Contenido\VTuber\   ← no encontré estos proyectos; ¿dónde están?
  Vídeos\Clips\  Imágenes\
```

### Reglas para Descargas y Escritorio (bandeja de entrada)

Todas vienen como **propuestas**; ninguna es automática.

| Regla | Condición | Propuesta |
|---|---|---|
| Entrega de la U | PDF/DOCX/PPTX con palabras clave de la materia (tabla editable: p. ej. "Esteganografia" → Informática Forense) o "Tarea", "Laboratorio", "Lab", "Informe", "P\d" | `D:\Universidad\<semestre actual>\<materia>\`, o `\_Por clasificar\` si no hay coincidencia |
| Audio suelto | wav/mp3/flac | **Primero** se comprueba si algún `.rpp` lo usa. Si lo usa, no se toca y el proyecto se marca como frágil. Si no lo usa, se propone un destino en `E:\` que elijas tú |
| Instalador usado | exe/msi/msix cuyo producto aparece en la lista de programas instalados | Borrar (cuarentena) |
| Zip ya extraído | Existe una carpeta hermana cuyo contenido coincide con el listado del zip (nombres y tamaños) | Borrar el zip (cuarentena) |
| Copia "(1)" | `nombre (1).ext` con el mismo hash que `nombre.ext` | Borrar la copia |
| Vídeo | mp4/webm/mkv | `Vídeos\` |
| Imagen | png/jpg/webp | `Imágenes\` |
| Acceso directo | .lnk/.url en el Escritorio | No se toca |

### Convención de nombres para entregas (solo si apruebas cada renombrado)

`AAAA-MM-DD_<Materia o código>_<Tipo>_<Tema>_Montalvo.ext`

Ejemplo: `2026-11-11_InfForense_Lab7_Esteganografia_Montalvo.pdf`. Si quieres los códigos tipo `ICBS0020`, me das la tabla código → materia y se usa el código.

### Búsqueda

- FTS5 sobre nombre y ruta, con filtros `tipo:`, `ext:`, `en:`, `#etiqueta` y por fecha.
- Si el archivo lo movió Opticloud, aparece también "antes estaba en …".
- Etiquetas guardadas en la base de datos. No se usan flujos alternativos (ADS) de NTFS: no se tocan tus archivos.
- Atajo `Ctrl+Alt+Espacio` (configurable). Si otro programa ya lo usa, se avisa.

### REAPER

- **Parser**: lee el `.rpp` línea por línea, extrae `FILE "..."` dentro de `<SOURCE` (incluidas fuentes anidadas como `SECTION`) y resuelve las rutas relativas respecto a la carpeta del `.rpp`. Nunca escribe.
- **Validación con un proyecto real** antes de confiar en el parser: propongo `E:\miles de kilometros\miles de kilometros.rpp`, solo lectura.
- **Unidad**: una carpeta con al menos un `.rpp` se mueve completa o no se mueve.
- **Frágil**: algún `FILE` resuelve fuera de la carpeta, o no existe → no se mueve nada y se recomienda consolidar.
- **E: tiene 7.4 GB libres**: antes de recomendar consolidar, se calcula cuánto ocuparía.
- **Candidatos a borrar**: `.reapeaks` (riesgo bajo), `.rpp-bak` y backups con fecha (riesgo medio) y audios que **ningún** `.rpp` de la carpeta usa (riesgo medio; se recomienda primero *Clean current project directory*).
- Sugerencia aparte, que se configura en REAPER y no lo hace Opticloud: fijar una ruta de grabación por defecto para que no se acumule material en `Documents\REAPER Media`.

---

## 7. Módulo Espacio — categorías y umbrales

| Categoría | Qué | Umbral | Riesgo | Reversible |
|---|---|---|---|---|
| Temp del usuario | `%TEMP%` | Elementos con >7 días y no bloqueados | Bajo | No (regenerable) |
| Temp de Windows / actualizaciones | `C:\Windows\Temp`, WinSxS, Update | Solo con herramientas oficiales (Storage Sense, cleanmgr, `DISM /StartComponentCleanup`) | Bajo | No |
| Caché de shaders | NVIDIA DXCache/GLCache, D3DSCache, AMD DxCache | Sin juego abierto; aviso de tirones | Bajo/medio | No (se regenera) |
| Papelera | Todas las unidades | — | Bajo | **No** |
| Volcados y logs | `CrashDumps`, `*.dmp`, logs conocidos | >30 días | Bajo | No |
| Duplicados | Solo carpetas personales; fuera de programas, juegos y proyectos REAPER | ≥1 MB (configurable). Se compara tamaño → XxHash3 de 64 KB al inicio y al final → XxHash128 completo | Medio | Sí (cuarentena) |
| Grandes y viejos | Carpetas personales | >500 MB, o >100 MB sin uso en 180 días | Medio | Sí |
| "No lo uso" | Último acceso | `disablelastaccess=2`, actualizaciones activas. **Lo valido en la Fase 2** con un archivo de prueba antes de usarlo; si falla, uso la fecha de modificación y lo digo | Medio | Sí |
| Programas sin uso | Uninstall + UserAssist (166 apps con fecha, verificado). Prefetch, opcional con admin | >90 días sin uso. **"Sin dato"** si no aparece | Alto | Vía el desinstalador |
| Juegos | Steam `LastPlayed` (verificado). Epic y Riot no lo registran localmente → "sin dato" | >60 días | Alto | Solo desde el launcher |
| Inicio | Run + StartupApproved + carpeta de Inicio + tareas | Impacto: CPU y E/S acumuladas por cada proceso de inicio cuando arranca Opticloud. Es una aproximación y se presenta como tal; el "impacto" del Administrador de tareas no es accesible de forma fiable | — | Sí (mismo interruptor `StartupApproved`) |
| Bloatware | Paquetes Appx del usuario (50 de la Store) contra una lista conocida | Solo listar y proponer | — | Reinstalable desde la Store |

Con los datos de hoy: ~79 GB en Temp, 26.7 GB de shaders NVIDIA, 3.7 GB de D3DSCache y 3 GB en la Papelera.

---

## 8. Módulo Seguridad — detectores

| Detector | Cómo | Frecuencia | Nivel | MITRE (a verificar en la Fase 3) |
|---|---|---|---|---|
| Run/RunOnce HKCU y HKLM | `RegNotifyChangeKeyValue` + diferencia con la línea base | Por eventos | Revisar | T1547.001 |
| Carpetas de Inicio | FileSystemWatcher | Por eventos | Revisar | T1547.001 |
| Tareas programadas | Diferencia con la línea base (nombre, acción, desencadenador) | 30 min o inactividad | Revisar | T1053.005 |
| Servicios nuevos | Diferencia de `Win32_Service` | 30 min | Revisar | T1543.003 |
| Suscripciones WMI | Diferencia de `root\subscription` (la base hoy es solo "SCM Event Log Filter") | 30 min | **Urgente** si hay algo nuevo | T1546.003 |
| Extensiones de navegador | Brave: carpetas `Extensions\<id>` + `manifest.json` (nombre y permisos) | 1 h | Revisar | T1176 (.001) |
| Proceso sin firma o con firma inválida | `WinVerifyTrust`, con caché por ruta+tamaño+fecha | Al aparecer un proceso | Info (Program Files) / Revisar (carpeta escribible) | — |
| Proceso desde Temp/AppData/Descargas | Ruta | Al aparecer | Revisar (Info si está firmado y en la lista de confianza) | — |
| Imitación de proceso del sistema | Nombres (`svchost`, `lsass`, `csrss`, `winlogon`, `services`, `smss`, `explorer`, `rundll32`, `dllhost`, `conhost`, `taskhostw`, `spoolsv`) fuera de su ruta | Al aparecer | **Urgente** | T1036.005 |
| PowerShell/cmd ofuscado | `-enc`/`-EncodedCommand`, `-w hidden`, `FromBase64String`, `IEX`, `DownloadString` | Al aparecer | Revisar/Urgente | T1059.001, T1027 |
| Padre-hijo raro | Office, lector PDF o navegador → powershell, cmd, wscript, cscript, mshta, rundll32, regsvr32 | Al aparecer | **Urgente** | T1204.002 |
| Minero | Inactivo ≥10 min **y** un proceso con >30% de CPU o >40% de GPU 3D/Compute durante ≥5 min, fuera de la lista de confianza | Cada 10 s solo en inactividad | Revisar (Urgente si no tiene firma) | T1496 |
| Puerto nuevo escuchando | Diferencia de `GetExtendedTcpTable` | 60 s | Revisar (Urgente si no tiene firma y escucha en 0.0.0.0) | — |
| Conexión saliente sin firma | Tabla TCP + firma | 60 s | Revisar | — |
| hosts / DNS / proxy | FileSystemWatcher sobre hosts, notificación de registro en Internet Settings, DNS cada 5 min | Por eventos | Revisar (Urgente si hosts redirige dominios conocidos) | — |
| Defender | `MSFT_MpComputerStatus` y `MSFT_MpThreatDetection` | 30 min | Tiempo real apagado → **Urgente**; firmas >3 días → Revisar; Tamper apagado → Revisar; detección nueva → Urgente | T1562.001 |
| Cuentas nuevas / logons fallidos | Log Security | Solo con admin, bajo demanda | Revisar | T1136.001, T1110 |

**Limitación honesta:** sin admin, la detección de procesos se hace sondeando cada 3 s, así que los procesos que viven menos de 3 s se pueden escapar. La cobertura completa requiere ETW de kernel, que necesita admin, o Sysmon. Lo dejo como mejora opcional, no por defecto.

**Línea base al instalar:** lo de hoy, incluidos los puertos de Wondershare y MiniTool, entra como "conocido". Esos dos salen además como recomendación de higiene en la primera revisión.

**Avisos:** se agrupan. "Revisar" genera como máximo un toast cada 15 min; "Urgente" sale al momento, pero sin repetir la misma alerta en 1 h. Cada alerta incluye qué vio, dónde, por qué es raro, la probabilidad de falso positivo y la recomendación, con los botones *Es mío, ignorar siempre* / *Analizar con Defender* / *Abrir ubicación* / *Detalles*. En modo aprendizaje se añaden una línea técnica y la técnica MITRE.

**Lista de confianza:** se precarga con lo que vi hoy (sección 8 del informe de la Fase 0). Las entradas se definen por ruta + firmante, o por **hash** para los VST sin firma, que se añaden de un clic.

---

## 9. Interfaz

- WPF con tema Fluent en modo oscuro, en español.
- Pestañas: **Inicio**, **Seguridad**, **Orden**, **Espacio**, **Búsqueda**, **Historial**, **Ajustes**.
- Bandeja: verde = nada pendiente; amarillo = hay algo en Revisar o propuestas pendientes; rojo = hay algo Urgente.
- Toasts mediante una identidad de app (AUMID) registrada con el acceso directo del menú Inicio que crea el instalador.
- Resumen semanal opcional, apagado por defecto.

## 10. Desinstalador

1. Pregunta si quieres conservar el historial y la cuarentena.
2. Quita la tarea programada y el acceso directo.
3. Borra `%LOCALAPPDATA%\Opticloud` (salvo lo que pediste conservar).
4. Borra `C:\Program Files\Opticloud`.
5. Si había cuarentena con archivos, **no la vacía**: te la muestra y decides tú.

---

## 11. Decisiones que necesito de ti

1. Stack: **C#/.NET 10** (recomendado), Rust o Python.
2. ¿Dónde están tus proyectos personales (libro, web, marca, TikTok/VTuber)? ¿O la estructura de `C:\Users\Sebastián\Proyectos\` es nueva?
3. ¿Quieres los códigos de materia (`ICBS0020`) en las carpetas o nombres de entrega? Si es así, necesito la tabla.
4. Destino en `E:\` para los audios sueltos de Descargas que no use ningún proyecto.
5. Permiso para que, en la Fase 2, lea en solo lectura `E:\miles de kilometros\miles de kilometros.rpp` para validar el parser.
6. Permiso para instalar el .NET 10 SDK con winget al empezar la Fase 2.

# Instala Opticloud para TU usuario (sin admin) y, opcionalmente, registra el arranque automático.
# SOLO se ejecuta con permiso explícito de Seba. Qué hace, exactamente:
#   1) Publica el agente y la interfaz en %LOCALAPPDATA%\Programs\Opticloud
#   2) Crea %LOCALAPPDATA%\Opticloud\config.toml desde config.ejemplo.toml (si no existe) con el atajo elegido
#   3) Con -ArranqueAutomatico: registra la tarea programada "Opticloud" (tu usuario, 90 s de retraso, sin privilegios)
#   4) Arranca el agente
param([string]$Atajo = 'Ctrl+Alt+F', [switch]$ArranqueAutomatico)
$ErrorActionPreference = 'Stop'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$repo = 'C:\Centinela'
$dest = Join-Path $env:LOCALAPPDATA 'Programs\Opticloud'
$data = Join-Path $env:LOCALAPPDATA 'Opticloud'

if (Get-Process Opticloud.Agent -ErrorAction SilentlyContinue | Where-Object { $_.Path -like "$dest*" }) { throw 'Opticloud ya está corriendo desde la carpeta instalada: ciérralo primero (bandeja > Salir).' }

New-Item -ItemType Directory -Force $dest, $data | Out-Null
foreach ($p in 'Opticloud.Agent', 'Opticloud.UI') {
    dotnet publish "$repo\src\$p" -c Release -r win-x64 --self-contained false -p:PublishReadyToRun=true -o $dest -nologo -v q
    if ($LASTEXITCODE -ne 0) { throw "Falló la publicación de $p" }
}

$cfg = Join-Path $data 'config.toml'
if (-not (Test-Path $cfg)) {
    $t = [IO.File]::ReadAllText("$repo\config.ejemplo.toml", [Text.UTF8Encoding]::new($false))
    $t = $t -replace "atajo_busqueda = '[^']*'", "atajo_busqueda = '$Atajo'"
    [IO.File]::WriteAllText($cfg, $t, [Text.UTF8Encoding]::new($false))
    "config.toml creado con el atajo $Atajo"
} else { "config.toml ya existía: no lo toco" }

if ($ArranqueAutomatico) {
    & "$repo\src\Opticloud.Cli\bin\Release\net10.0-windows\Opticloud.Cli.exe" autostart register (Join-Path $dest 'Opticloud.Agent.exe')
}

# Accesos directos: Escritorio y menú Inicio (abren la ventana; la ventana arranca el agente si hace falta).
$shell = New-Object -ComObject WScript.Shell
foreach ($lnk in @([Environment]::GetFolderPath('Desktop'), (Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs'))) {
    $s = $shell.CreateShortcut((Join-Path $lnk 'Opticloud.lnk'))
    $s.TargetPath = Join-Path $dest 'Opticloud.UI.exe'
    $s.WorkingDirectory = $dest
    $s.IconLocation = (Join-Path $dest 'Opticloud.UI.exe') + ',0'
    $s.Description = 'Opticloud: seguridad, orden y espacio'
    $s.Save()
}
"Accesos directos creados en el Escritorio y en el menú Inicio"

Start-Process (Join-Path $dest 'Opticloud.Agent.exe')
"Opticloud instalado en $dest y en marcha. Datos en $data."

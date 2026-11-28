# Prueba en vivo del detector de persistencia (Fase 3). SOLO se ejecuta con permiso explícito de Seba.
# Qué toca: UN valor en HKCU\Software\Microsoft\Windows\CurrentVersion\Run llamado "CentinelaPrueba",
# que apunta a un archivo falso del sandbox (bytes aleatorios, no es un programa). Lo borra al terminar.
$ErrorActionPreference = 'Stop'
$key  = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
$name = 'CentinelaPrueba'
$dir  = 'C:\Centinela\_sandbox\prueba-run'
$exe  = Join-Path $dir 'falso-updater.exe'
$db   = 'C:\Centinela\_sandbox\medicion\seguridad.db'
$cli  = 'C:\Centinela\src\Centinela.Cli\bin\Release\net10.0-windows\Centinela.Cli.exe'

if (Get-ItemProperty -Path $key -Name $name -ErrorAction SilentlyContinue) { throw "Ya existe un valor '$name': no toco nada." }

New-Item -ItemType Directory -Force $dir | Out-Null
$bytes = New-Object byte[] 4096; (New-Object Random 42).NextBytes($bytes); [IO.File]::WriteAllBytes($exe, $bytes)

try {
    New-ItemProperty -Path $key -Name $name -Value "`"$exe`" --silencioso" -PropertyType String | Out-Null
    "== 1) Entrada creada. Revisión:"
    & $cli seguridad $db | Select-String -Pattern 'CentinelaPrueba' -Context 0,9
}
finally {
    Remove-ItemProperty -Path $key -Name $name -ErrorAction SilentlyContinue
    "== 2) Entrada borrada. ¿Sigue existiendo? " + [bool](Get-ItemProperty -Path $key -Name $name -ErrorAction SilentlyContinue)
}
"== 3) Revisión después de borrarla:"
& $cli seguridad $db | Select-String -Pattern 'CentinelaPrueba' -Context 0,2
Remove-Item $exe -Force

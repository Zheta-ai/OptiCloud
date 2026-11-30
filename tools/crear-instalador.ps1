# Genera dist\OpticloudSetup.exe: un solo .exe con la app completa (agente + interfaz, con .NET incluido).
# No instala nada en esta PC.
$ErrorActionPreference = 'Stop'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$repo = 'C:\Centinela'
$stage = Join-Path $repo '_sandbox\paquete'
$payload = Join-Path $repo 'src\Opticloud.Setup\payload.zip'
if (Test-Path $stage) { [IO.Directory]::Delete($stage, $true) }

foreach ($p in 'Opticloud.Agent', 'Opticloud.UI') {
    dotnet publish "$repo\src\$p" -c Release -r win-x64 --self-contained true -p:PublishReadyToRun=true -o $stage -nologo -v q
    if ($LASTEXITCODE -ne 0) { throw "Falló la publicación de $p" }
}
Get-ChildItem $stage -Filter *.pdb | ForEach-Object { [IO.File]::Delete($_.FullName) }
if (Test-Path $payload) { [IO.File]::Delete($payload) }
Add-Type -AssemblyName System.IO.Compression.FileSystem
[IO.Compression.ZipFile]::CreateFromDirectory($stage, $payload, [IO.Compression.CompressionLevel]::Optimal, $false)

dotnet publish "$repo\src\Opticloud.Setup" -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true `
    -p:EnableCompressionInSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=none -o (Join-Path $repo 'dist') -nologo -v q
if ($LASTEXITCODE -ne 0) { throw 'Falló la publicación del instalador' }
$exe = Get-Item (Join-Path $repo 'dist\OpticloudSetup.exe')
"Instalador: {0} ({1:N1} MB) · app dentro: {2:N1} MB comprimida" -f $exe.FullName, ($exe.Length / 1MB), ((Get-Item $payload).Length / 1MB)

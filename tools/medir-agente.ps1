# Mide RAM y CPU del agente durante N segundos. Solo lectura (consulta contadores del proceso).
param([int]$ProcessId, [int]$Seconds = 180, [int]$Interval = 10, [int]$SkipFirst = 30)

$p = Get-Process -Id $ProcessId -ErrorAction Stop
$cores = [Environment]::ProcessorCount
Start-Sleep -Seconds $SkipFirst   # deja terminar el índice inicial
$p.Refresh()
$cpu0 = $p.TotalProcessorTime.TotalMilliseconds
$t0 = [Diagnostics.Stopwatch]::StartNew()
$samples = @()
while ($t0.Elapsed.TotalSeconds -lt $Seconds) {
    Start-Sleep -Seconds $Interval
    $p.Refresh()
    $wsPriv = (Get-CimInstance Win32_PerfFormattedData_PerfProc_Process -Filter "IDProcess=$ProcessId").WorkingSetPrivate
    $samples += [pscustomobject]@{
        t = [int]$t0.Elapsed.TotalSeconds
        PrivWS_MB = [math]::Round($wsPriv / 1MB, 1)
        WS_MB = [math]::Round($p.WorkingSet64 / 1MB, 1)
        Private_MB = [math]::Round($p.PrivateMemorySize64 / 1MB, 1)
        Threads = $p.Threads.Count
        Handles = $p.HandleCount
    }
}
$p.Refresh()
$cpuMs = $p.TotalProcessorTime.TotalMilliseconds - $cpu0
$samples | Format-Table -AutoSize | Out-String
"Ventana medida: {0:N0} s (tras {1} s de calentamiento), {2} núcleos lógicos" -f $t0.Elapsed.TotalSeconds, $SkipFirst, $cores
"CPU usada: {0:N0} ms -> promedio {1:N4} % del total de la máquina" -f $cpuMs, (100 * $cpuMs / ($t0.Elapsed.TotalMilliseconds * $cores))
"RAM privada (columna Memoria del Adm. de tareas): min {0} / max {1} / última {2} MB" -f ($samples.PrivWS_MB | Measure-Object -Minimum).Minimum, ($samples.PrivWS_MB | Measure-Object -Maximum).Maximum, $samples[-1].PrivWS_MB

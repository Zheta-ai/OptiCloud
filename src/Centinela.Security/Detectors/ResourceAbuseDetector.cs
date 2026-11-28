namespace Centinela.Security.Detectors;

public sealed record ResourceSample(int Pid, string Name, string? Path, double CpuPercent, double GpuPercent, string? Signer, bool Signed);

/// <summary>
/// Minero: con la PC inactiva ≥ 10 min, un proceso que sostiene ≥ 25 % de CPU total o ≥ 40 % de GPU durante ≥ 5 min.
/// Con estado; se alimenta con muestras periódicas (solo mientras estás inactivo).
/// </summary>
public sealed class ResourceAbuseDetector(TrustList trust, TimeSpan? idleThreshold = null, TimeSpan? sustain = null, double cpuPct = 25, double gpuPct = 40)
{
    private readonly TimeSpan _idle = idleThreshold ?? TimeSpan.FromMinutes(10);
    private readonly TimeSpan _sustain = sustain ?? TimeSpan.FromMinutes(5);
    private readonly Dictionary<(int, string), (DateTime Since, double MaxCpu, double MaxGpu)> _over = [];
    private readonly Dictionary<string, DateTime> _lastAlert = new(StringComparer.OrdinalIgnoreCase);

    public IEnumerable<Alert> Feed(DateTime nowUtc, TimeSpan userIdle, IReadOnlyList<ResourceSample> samples)
    {
        if (userIdle < _idle) { _over.Clear(); yield break; } // estás usando la PC: no aplica

        var seen = new HashSet<(int, string)>();
        foreach (var s in samples)
        {
            var key = (s.Pid, s.Path ?? s.Name);
            var high = s.CpuPercent >= cpuPct || s.GpuPercent >= gpuPct;
            if (!high) continue;
            seen.Add(key);
            if (!_over.TryGetValue(key, out var st)) { _over[key] = (nowUtc, s.CpuPercent, s.GpuPercent); continue; }
            st = (st.Since, Math.Max(st.MaxCpu, s.CpuPercent), Math.Max(st.MaxGpu, s.GpuPercent));
            _over[key] = st;
            if (nowUtc - st.Since < _sustain) continue;

            var id = s.Path ?? s.Name;
            if (_lastAlert.TryGetValue(id, out var last) && nowUtc - last < TimeSpan.FromHours(1)) continue;
            var a = new Alert("resource.miner", s.Signed ? AlertLevel.Revisar : AlertLevel.Urgente,
                $"{s.Name} usa mucha {(st.MaxGpu >= gpuPct ? "GPU" : "CPU")} mientras no usas la PC",
                $"Hasta {st.MaxCpu:0}% de CPU y {st.MaxGpu:0}% de GPU durante {(nowUtc - st.Since).TotalMinutes:0} min, con la PC inactiva {userIdle.TotalMinutes:0} min",
                s.Path ?? s.Name,
                "Uso alto y sostenido justo cuando no estás es la señal típica de un minero de criptomonedas (tu RTX 5060 es un objetivo atractivo).",
                s.Signed ? FalsePositive.Media : FalsePositive.Baja,
                s.Signed ? "Puede ser una actualización, un render o un juego minimizado. Si no te suena, analízalo con Defender."
                         : "Programa sin firma: analízalo con Defender y revisa cómo arranca (pestaña Seguridad > Persistencia).",
                Mitre.ComputeHijacking,
                $"pid={s.Pid} path={s.Path} cpu_max={st.MaxCpu:0.0} gpu_max={st.MaxGpu:0.0} idle={userIdle.TotalMinutes:0}m signer={s.Signer}",
                $"resource.miner|{id.ToLowerInvariant()}", s.Path, s.Signer);
            if (trust.IsDismissed(a) || trust.IsTrusted(a, TrustScope.Recursos)) continue;
            _lastAlert[id] = nowUtc;
            yield return a;
        }
        foreach (var k in _over.Keys.Where(k => !seen.Contains(k)).ToList()) _over.Remove(k);
    }
}

using System.Text;

namespace Opticloud.Core.Plans;

public enum ActionKind
{
    Move,              // mover (reversible, queda en el historial)
    Rename,            // renombrar (reversible)
    Quarantine,        // "borrar" archivo personal: va a la cuarentena (reversible)
    DeleteRegenerable, // borrado directo de algo regenerable (temporales, cachés, peaks)
    Flag,              // solo aviso, no hace nada (p. ej. proyecto REAPER frágil)
    OfficialTool,      // recomendar herramienta oficial (Storage Sense, DISM, REAPER...)
    Uninstall,         // vía desinstalador oficial / winget / launcher
}

public enum Risk { Bajo, Medio, Alto }

public sealed record ProposedAction(
    ActionKind Kind,
    string Source,
    string? Destination,
    string RuleId,
    string Reason,
    Risk Risk,
    bool Reversible,
    long SizeBytes,
    string? Consequence = null);

/// <summary>Resultado de un análisis en modo simulación: no se ha tocado nada.</summary>
public sealed class Plan
{
    public string Title { get; }
    public List<ProposedAction> Actions { get; } = [];
    public List<string> Notes { get; } = [];
    public Plan(string title) => Title = title;

    public long TotalBytes(ActionKind? kind = null) =>
        Actions.Where(a => kind == null || a.Kind == kind).Sum(a => a.SizeBytes);

    /// <summary>Vista "antes/después" en texto, agrupada por carpeta de destino.</summary>
    public string RenderBeforeAfter()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"== {Title} ==  ({Actions.Count} propuestas, nada aplicado)");
        foreach (var g in Actions.GroupBy(a => a.Kind).OrderBy(g => g.Key))
        {
            sb.AppendLine($"-- {g.Key} ({g.Count()}, {FormatBytes(g.Sum(a => a.SizeBytes))})");
            foreach (var a in g.OrderBy(a => a.Destination).ThenBy(a => a.Source))
            {
                sb.Append("   ").Append(Path.GetFileName(a.Source));
                if (a.Destination != null) sb.Append("  →  ").Append(a.Destination);
                sb.Append($"   [{a.Risk}{(a.Reversible ? ", reversible" : ", NO reversible")}] {a.Reason}");
                sb.AppendLine();
            }
        }
        foreach (var n in Notes) sb.AppendLine("nota: " + n);
        return sb.ToString();
    }

    public static string FormatBytes(long b) => b switch
    {
        >= 1L << 30 => $"{b / (double)(1L << 30):0.00} GB",
        >= 1L << 20 => $"{b / (double)(1L << 20):0.0} MB",
        >= 1L << 10 => $"{b / 1024.0:0} KB",
        _ => $"{b} B",
    };
}

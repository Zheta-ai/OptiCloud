using System.Text.RegularExpressions;
using Opticloud.Core.Plans;
using Opticloud.Core.Util;
using Opticloud.Core.Zones;

namespace Opticloud.Core.Rules;

/// <summary>
/// Convención para entregas de la U: "AAAA-MM-DD_nombre original.ext", con la fecha de la última modificación.
/// Solo propone renombrar (Rename, reversible); nunca lo hace sola.
/// </summary>
public static class DeliverableNaming
{
    private static readonly Regex HasDatePrefix = new(@"^\d{4}-\d{2}-\d{2}[ _-]", RegexOptions.Compiled);

    public static string? ProposeName(string fileName, DateTime modifiedLocal)
    {
        if (HasDatePrefix.IsMatch(fileName)) return null;
        var clean = Regex.Replace(fileName.Trim(), @"\s+", " ");
        return $"{modifiedLocal:yyyy-MM-dd}_{clean}";
    }

    public static Plan ProposeForFolder(string folder, ZoneGuard zones, bool recursive = true)
    {
        folder = PathUtil.Normalize(folder);
        var plan = new Plan($"Nombres con fecha en {folder}");
        if (!Directory.Exists(folder)) { plan.Notes.Add("La carpeta no existe."); return plan; }
        var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var opts = new EnumerationOptions { RecurseSubdirectories = recursive, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System };
        foreach (var f in new DirectoryInfo(folder).EnumerateFiles("*", opts))
        {
            if (!InboxRulesEngine.DocExt.Contains(f.Extension)) continue;
            if (zones.IsProtected(f.FullName, out _)) continue;
            var name = ProposeName(f.Name, f.LastWriteTime);
            if (name == null) continue;
            var dest = PathUtil.FindFreeName(Path.Combine(f.DirectoryName!, name), reserved);
            reserved.Add(dest);
            plan.Actions.Add(new ProposedAction(ActionKind.Rename, f.FullName, dest, "orden.fecha-entrega",
                $"Agrega la fecha de modificación ({f.LastWriteTime:yyyy-MM-dd}) al inicio para ordenar las entregas", Risk.Bajo, true, f.Length));
        }
        return plan;
    }
}

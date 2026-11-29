using System.Text.RegularExpressions;
using Opticloud.Core.Actions;
using Opticloud.Core.Config;
using Opticloud.Core.Plans;
using Opticloud.Core.Reaper;
using Opticloud.Core.Util;
using Opticloud.Core.Zones;

namespace Opticloud.Core.Rules;

/// <summary>
/// "Organizar por disco" (MODO SIMULACIÓN): recorre las carpetas de C: y propone llevar cada cosa a su disco:
///   U → D:\Universidad\semestre\materia · certificados → D:\Certrificados\proveedor ·
///   audios sueltos → E:\Descargas · proyectos REAPER completos (solo si se pueden mover) → E:\Proyectos REAPER.
/// Comprueba el espacio libre de cada disco de destino: lo que no cabe se avisa, no se propone mover.
/// </summary>
public sealed class DriveOrganizer
{
    private static readonly (string Provider, string[] Words)[] CertProviders =
    [
        ("Cisco", ["cisco", "ccna", "ccnp", "netacad", "networking academy", "cybersecurity essentials", "ethical hacker"]),
        ("AWS", ["aws", "amazon web services", "cloud practitioner", "solutions architect"]),
        ("Red Hat", ["red hat", "redhat", "rhcsa", "rhce", "rh124", "rh134"]),
    ];
    private static readonly string[] CertWords = ["certificado", "certificate", "certification", "certificacion", "credencial", "badge", "credly", "diploma"];
    private static readonly HashSet<string> CertExt = new(StringComparer.OrdinalIgnoreCase) { ".pdf", ".png", ".jpg", ".jpeg" };

    private readonly OrdenConfig _cfg;
    private readonly ZoneGuard _zones;
    private readonly IReadOnlyCollection<ReaperUnit> _units;
    private readonly HashSet<string> _pinned;
    private readonly Func<bool> _reaperRunning;
    private readonly Func<string, long> _freeSpace;
    private readonly Func<string, string, bool> _sameVolume;

    public DriveOrganizer(OrdenConfig cfg, ZoneGuard zones, IReadOnlyCollection<ReaperUnit> units, Func<bool> reaperRunning, Func<string, long>? freeSpace = null, Func<string, string, bool>? sameVolume = null)
    {
        _cfg = cfg; _zones = zones; _units = units; _reaperRunning = reaperRunning;
        _pinned = ReaperAnalyzer.PinnedFiles(units);
        _sameVolume = sameVolume ?? SafeFs.SameVolume;
        _freeSpace = freeSpace ?? (p => { try { return new DriveInfo(Path.GetPathRoot(PathUtil.Normalize(p))!).AvailableFreeSpace; } catch { return 0; } });
    }

    public Plan Simulate(IEnumerable<string>? sources = null)
    {
        var plan = new Plan("Organizar por disco");
        var reaperOpen = _reaperRunning();
        if (reaperOpen) plan.Notes.Add("REAPER está abierto: no se proponen audios ni proyectos de música.");
        var materias = InboxRulesEngine.LoadMaterias(_cfg);
        var semester = Path.Combine(PathUtil.Normalize(_cfg.CarpetaUniversidad), _cfg.SemestreActual);
        var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var budget = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase); // bytes ya propuestos por disco

        foreach (var src in (sources ?? _cfg.FuentesOrganizar).Select(PathUtil.Normalize).Where(Directory.Exists))
        {
            // 1) Proyectos REAPER dentro de la fuente: se mueven completos o no se tocan.
            foreach (var u in _units.Where(u => !u.IsLoose && PathUtil.IsUnder(u.Folder, src)))
            {
                if (reaperOpen || _zones.IsProtected(u.Folder, out _)) continue;
                if (!u.IsMovable)
                {
                    plan.Actions.Add(new ProposedAction(ActionKind.Flag, u.Folder, null, "disco.reaper-fijo",
                        $"Proyecto REAPER que no se puede mover así: {u.NotMovableReason}. {ReaperAnalyzer.Recommendation}", Risk.Alto, true, 0));
                    continue;
                }
                Propose(plan, reserved, budget, u.Folder, Path.Combine(PathUtil.Normalize(_cfg.DestinoProyectosReaper), Path.GetFileName(u.Folder)),
                    "disco.reaper", $"Proyecto REAPER completo ({u.RppFiles.Count} .rpp, rutas relativas): va al disco de música", Risk.Medio, SafeFs.SizeOf(u.Folder));
            }

            // 2) Archivos sueltos.
            var opts = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System };
            foreach (var f in new DirectoryInfo(src).EnumerateFiles("*", opts))
            {
                var path = PathUtil.Normalize(f.FullName);
                if (_units.Any(u => !u.IsLoose && PathUtil.IsUnder(path, u.Folder))) continue; // va con su proyecto
                if (PathUtil.IsCloudOnly(f.Attributes) || InboxRulesEngine.SkipExt.Contains(f.Extension)) continue;
                if (_zones.IsProtected(path, out _)) continue;

                var name = Path.GetFileNameWithoutExtension(f.Name);
                var words = InboxRulesEngine.Words(name).ToList();
                var folded = PathUtil.Fold(name);

                if (ReaperAnalyzer.AudioExtensions.Contains(f.Extension))
                {
                    if (reaperOpen) continue;
                    if (_pinned.Contains(path))
                    {
                        plan.Actions.Add(new ProposedAction(ActionKind.Flag, path, null, "disco.audio-fijado",
                            $"Lo usa un proyecto REAPER: no se mueve suelto. {ReaperAnalyzer.Recommendation}", Risk.Alto, true, f.Length));
                        continue;
                    }
                    Propose(plan, reserved, budget, path, Path.Combine(PathUtil.Normalize(_cfg.DestinoAudio), f.Name), "disco.audio",
                        "Audio suelto que no usa ningún proyecto: va al disco de música", Risk.Bajo, f.Length);
                    continue;
                }

                if (CertExt.Contains(f.Extension) && (CertWords.Any(w => folded.Contains(w)) || CertProviders.Any(p => p.Words.Any(w => folded.Contains(w)))))
                {
                    var prov = CertProviders.FirstOrDefault(p => p.Words.Any(w => folded.Contains(w))).Provider ?? "Otros";
                    Propose(plan, reserved, budget, path, Path.Combine(PathUtil.Normalize(_cfg.DestinoCertificados), prov, f.Name), "disco.certificado",
                        $"Parece un certificado ({prov})", Risk.Medio, f.Length);
                    continue;
                }

                if (InboxRulesEngine.DocExt.Contains(f.Extension))
                {
                    var (materia, hits) = InboxRulesEngine.GuessMateria(f.Name, materias);
                    var deliverable = words.Any(w => _cfg.PalabrasEntrega.Any(p => w == p || (w.StartsWith(p) && w.Length <= p.Length + 2)));
                    if (materia != null)
                        Propose(plan, reserved, budget, path, Path.Combine(semester, materia, f.Name), "disco.uni-materia",
                            $"Parece de {materia} (coincide: {string.Join(", ", hits)})", Risk.Medio, f.Length);
                    else if (deliverable)
                        Propose(plan, reserved, budget, path, Path.Combine(semester, "_Por clasificar", f.Name), "disco.uni",
                            "Parece una entrega de la U; no sé de qué materia", Risk.Medio, f.Length);
                }
            }
        }

        foreach (var (drive, used) in budget)
            plan.Notes.Add($"{drive} recibiría {Plan.FormatBytes(used)} (libre: {Plan.FormatBytes(_freeSpace(drive))}).");
        return plan;
    }

    private void Propose(Plan plan, HashSet<string> reserved, Dictionary<string, long> budget, string source, string dest, string rule, string reason, Risk risk, long size)
    {
        if (_zones.IsReadOnly(dest, out var why)) { plan.Notes.Add($"{Path.GetFileName(source)}: destino protegido ({why})."); return; }
        var drive = Path.GetPathRoot(dest)!;
        if (_sameVolume == SafeFs.SameVolume && !Directory.Exists(drive)) { plan.Notes.Add($"{Path.GetFileName(source)}: no existe la unidad {drive}."); return; }
        var free = _freeSpace(drive) - _cfg.ReservaLibreMb * 1024L * 1024 - budget.GetValueOrDefault(drive);
        if (!_sameVolume(source, dest) && size > free)
        {
            plan.Actions.Add(new ProposedAction(ActionKind.Flag, source, dest, rule + ".sin-espacio",
                $"{reason}, pero no cabe en {drive}: necesita {Plan.FormatBytes(size)} y quedan {Plan.FormatBytes(Math.Max(0, free))} (dejando {_cfg.ReservaLibreMb} MB de reserva).",
                Risk.Alto, true, size));
            return;
        }
        var final = PathUtil.FindFreeName(dest, reserved);
        reserved.Add(final);
        if (!_sameVolume(source, dest)) budget[drive] = budget.GetValueOrDefault(drive) + size;
        plan.Actions.Add(new ProposedAction(ActionKind.Move, source, final, rule,
            reason + (final != dest ? " — ya existe uno con ese nombre, se renombra" : ""), risk, true, size));
    }
}

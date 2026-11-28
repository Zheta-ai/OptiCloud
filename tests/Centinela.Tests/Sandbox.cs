using System.Text;
using Centinela.Core.Util;

namespace Centinela.Tests;

/// <summary>
/// Carpeta de prueba con archivos falsos. Todo vive bajo C:\Centinela\_sandbox\.
/// Cualquier intento de escribir fuera lanza excepción: los tests nunca tocan archivos reales.
/// </summary>
public sealed class Sandbox : IDisposable
{
    public static readonly string SandboxRoot = FindRepoRoot() is { } r ? Path.Combine(r, "_sandbox") : throw new InvalidOperationException("No encontré Centinela.sln");

    public string Root { get; }

    public Sandbox(string name)
    {
        Root = Path.Combine(SandboxRoot, $"{name}-{Guid.NewGuid():N}"[..Math.Min(name.Length + 9, 60)]);
        Directory.CreateDirectory(Root);
    }

    public string P(string relative)
    {
        var full = PathUtil.Normalize(Path.Combine(Root, relative));
        if (!PathUtil.IsUnder(full, Root)) throw new InvalidOperationException($"Ruta fuera del sandbox: {full}");
        return full;
    }

    public string Dir(string relative) { var p = P(relative); Directory.CreateDirectory(p); return p; }

    public string File(string relative, int size = 128, int seed = 0, DateTime? mtimeUtc = null)
    {
        var p = P(relative);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        var data = new byte[size];
        new Random(seed == 0 ? relative.GetHashCode() : seed).NextBytes(data);
        System.IO.File.WriteAllBytes(p, data);
        if (mtimeUtc is { } t) { System.IO.File.SetLastWriteTimeUtc(p, t); }
        return p;
    }

    public string Text(string relative, string content)
    {
        var p = P(relative);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        System.IO.File.WriteAllText(p, content, new UTF8Encoding(false));
        return p;
    }

    public string Copy(string fromRelative, string toRelative)
    {
        var to = P(toRelative);
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        System.IO.File.Copy(P(fromRelative), to);
        return to;
    }

    public void Dispose()
    {
        // Directory.Delete recursivo en .NET no entra en junctions: borra el enlace, no el destino.
        try { if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true); } catch { /* se limpia en la próxima corrida */ }
    }

    /// <summary>Crea una junction (no requiere admin). Solo se usa con rutas del sandbox.</summary>
    public static void CreateJunction(string link, string target)
    {
        var psi = new System.Diagnostics.ProcessStartInfo("cmd.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in new[] { "/c", "mklink", "/J", link, target }) psi.ArgumentList.Add(a);
        using var p = System.Diagnostics.Process.Start(psi)!;
        p.WaitForExit();
        if (p.ExitCode != 0) throw new IOException("mklink /J falló: " + p.StandardError.ReadToEnd());
    }

    private static string? FindRepoRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d != null && !System.IO.File.Exists(Path.Combine(d.FullName, "Centinela.sln"))) d = d.Parent;
        return d?.FullName;
    }

    /// <summary>Genera un .rpp mínimo con las fuentes indicadas (formato real de REAPER).</summary>
    public static string Rpp(params (string Type, string FileLine)[] sources)
    {
        var sb = new StringBuilder();
        sb.AppendLine("<REAPER_PROJECT 0.1 \"7.72/win64\" 1732800000");
        sb.AppendLine("  RECORD_PATH \"Audio\" \"\"");
        sb.AppendLine("  <TRACK {11111111-2222-3333-4444-555555555555}");
        sb.AppendLine("    NAME \"Voz\"");
        foreach (var (type, line) in sources)
        {
            sb.AppendLine("    <ITEM");
            sb.AppendLine("      POSITION 0");
            if (type == "SECTION")
            {
                sb.AppendLine("      <SOURCE SECTION");
                sb.AppendLine("        LENGTH 4");
                sb.AppendLine("        <SOURCE WAVE");
                sb.AppendLine("          " + line);
                sb.AppendLine("        >");
                sb.AppendLine("      >");
            }
            else
            {
                sb.AppendLine($"      <SOURCE {type}");
                sb.AppendLine("        " + line);
                sb.AppendLine("      >");
            }
            sb.AppendLine("    >");
        }
        sb.AppendLine("  >");
        sb.AppendLine(">");
        return sb.ToString();
    }
}

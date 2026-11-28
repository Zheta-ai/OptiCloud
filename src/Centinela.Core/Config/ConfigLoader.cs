using System.Text.Json;
using Tomlyn;

namespace Centinela.Core.Config;

public sealed record ConfigLoadResult(CentinelaConfig Config, string? Error);

public static class ConfigLoader
{
    private static readonly TomlSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
    };

    /// <summary>
    /// Carga config.toml. Si no existe devuelve valores por defecto. Si es inválido devuelve
    /// valores por defecto + el error, para que la app avise en vez de adivinar.
    /// </summary>
    public static ConfigLoadResult Load(string path)
    {
        if (!File.Exists(path)) return new(new CentinelaConfig(), null);
        try
        {
            var text = File.ReadAllText(path);
            var cfg = TomlSerializer.Deserialize<CentinelaConfig>(text, Options) ?? new CentinelaConfig();
            var problems = Validate(cfg);
            return problems.Count == 0
                ? new(cfg, null)
                : new(new CentinelaConfig(), "Configuración inválida: " + string.Join("; ", problems));
        }
        catch (Exception ex)
        {
            return new(new CentinelaConfig(), $"No pude leer {path}: {ex.Message}");
        }
    }

    public static string Serialize(CentinelaConfig cfg) => TomlSerializer.Serialize(cfg, Options);

    public static List<string> Validate(CentinelaConfig c)
    {
        var p = new List<string>();
        if (c.General.RetrasoArranqueSegundos is < 0 or > 900) p.Add("general.retraso_arranque_segundos debe estar entre 0 y 900");
        if (c.General.MinutosInactividad is < 1 or > 240) p.Add("general.minutos_inactividad debe estar entre 1 y 240");
        if (c.Cuarentena.Dias is < 1 or > 365) p.Add("cuarentena.dias debe estar entre 1 y 365");
        if (c.Espacio.DiasTemp < 1) p.Add("espacio.dias_temp debe ser >= 1");
        if (c.Espacio.DuplicadosTamanoMinimoKb < 1) p.Add("espacio.duplicados_tamano_minimo_kb debe ser >= 1");
        foreach (var f in c.Indice.CarpetasVigiladas)
            if (!Path.IsPathFullyQualified(Environment.ExpandEnvironmentVariables(f))) p.Add($"ruta no absoluta: {f}");
        return p;
    }
}

using Microsoft.Win32;
using Opticloud.Core.Data;
using Opticloud.Core.Util;

namespace Opticloud.Core.Sys;

public enum StartupLocation { RunUser, RunMachine, RunMachine32, StartupFolderUser, StartupFolderCommon }

public sealed record StartupEntry(string Name, StartupLocation Location, string Command, bool Enabled, bool NeedsAdmin);

/// <summary>Acceso mínimo al registro, para poder probar con un registro simulado.</summary>
public interface IStartupRegistry
{
    IEnumerable<(string Name, string Command)> ListRun(StartupLocation loc);
    byte[]? GetApproved(StartupLocation loc, string name);
    void SetApproved(StartupLocation loc, string name, byte[]? value);
}

/// <summary>
/// Programas de inicio con el MISMO interruptor que usa el Administrador de tareas (claves StartupApproved).
/// No borra la entrada Run: solo la marca como deshabilitada. Cada cambio se registra y se puede deshacer.
/// Los de HKLM necesitan admin: se rechazan aquí y los hará el ayudante con UAC (Fase 5).
/// </summary>
public sealed class StartupManager
{
    private readonly OpticloudDb _db;
    private readonly IStartupRegistry _reg;
    private readonly Func<DateTime> _clock;

    public StartupManager(OpticloudDb db, IStartupRegistry reg, Func<DateTime>? clock = null)
    {
        _db = db; _reg = reg; _clock = clock ?? (() => DateTime.UtcNow);
        _db.Exec("""
            CREATE TABLE IF NOT EXISTS act_startup(
                id INTEGER PRIMARY KEY, name TEXT NOT NULL, location INTEGER NOT NULL,
                old_value BLOB, new_value BLOB, at INTEGER NOT NULL, undone INTEGER NOT NULL DEFAULT 0);
            """);
    }

    public static bool NeedsAdmin(StartupLocation l) => l is StartupLocation.RunMachine or StartupLocation.RunMachine32 or StartupLocation.StartupFolderCommon;

    /// <summary>Byte 0: 0x02 / 0x06 = habilitado; 0x03 / 0x07 = deshabilitado (resto: FILETIME del cambio).</summary>
    public static bool IsEnabled(byte[]? approved) => approved == null || approved.Length == 0 || (approved[0] & 0x01) == 0;

    public List<StartupEntry> List()
    {
        var list = new List<StartupEntry>();
        foreach (var loc in new[] { StartupLocation.RunUser, StartupLocation.RunMachine, StartupLocation.RunMachine32 })
            foreach (var (name, cmd) in _reg.ListRun(loc))
                list.Add(new StartupEntry(name, loc, cmd, IsEnabled(_reg.GetApproved(loc, name)), NeedsAdmin(loc)));
        return list;
    }

    public (bool Ok, string Message, long? ChangeId) SetEnabled(StartupEntry e, bool enable)
    {
        if (NeedsAdmin(e.Location)) return (false, "Este programa arranca para todos los usuarios (HKLM): cambiarlo requiere permisos de administrador.", null);
        var old = _reg.GetApproved(e.Location, e.Name);
        if (IsEnabled(old) == enable) return (true, enable ? "Ya estaba habilitado." : "Ya estaba deshabilitado.", null);
        var value = new byte[12];
        value[0] = enable ? (byte)0x02 : (byte)0x03;
        if (!enable) BitConverter.GetBytes(_clock().ToFileTimeUtc()).CopyTo(value, 4);
        _reg.SetApproved(e.Location, e.Name, value);

        using var cmd = _db.Command("INSERT INTO act_startup(name,location,old_value,new_value,at) VALUES($n,$l,$o,$v,$t); SELECT last_insert_rowid();");
        cmd.Parameters.AddWithValue("$n", e.Name);
        cmd.Parameters.AddWithValue("$l", (int)e.Location);
        cmd.Parameters.AddWithValue("$o", (object?)old ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$v", value);
        cmd.Parameters.AddWithValue("$t", PathUtil.ToUnixMs(_clock()));
        var id = (long)cmd.ExecuteScalar()!;
        return (true, enable ? $"{e.Name} vuelve a arrancar con Windows." : $"{e.Name} ya no arrancará con Windows (se puede deshacer).", id);
    }

    public (bool Ok, string Message) Undo(long changeId)
    {
        using var q = _db.Command("SELECT name, location, old_value, undone FROM act_startup WHERE id=$id");
        q.Parameters.AddWithValue("$id", changeId);
        using var r = q.ExecuteReader();
        if (!r.Read()) return (false, "No existe ese cambio.");
        if (r.GetInt32(3) == 1) return (false, "Ya se deshizo.");
        var name = r.GetString(0);
        var loc = (StartupLocation)r.GetInt32(1);
        var old = r.IsDBNull(2) ? null : (byte[])r.GetValue(2);
        r.Close();
        _reg.SetApproved(loc, name, old);
        using var u = _db.Command("UPDATE act_startup SET undone=1 WHERE id=$id");
        u.Parameters.AddWithValue("$id", changeId);
        u.ExecuteNonQuery();
        return (true, $"{name}: restaurado como estaba.");
    }
}

/// <summary>Registro real (HKCU/HKLM). Se usa desde la app; los tests usan uno simulado.</summary>
public sealed class WindowsStartupRegistry : IStartupRegistry
{
    private const string Run = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string Approved = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\";

    private static (RegistryKey Hive, string RunKey, string ApprovedKey) Map(StartupLocation l) => l switch
    {
        StartupLocation.RunUser => (Registry.CurrentUser, Run, Approved + "Run"),
        StartupLocation.RunMachine => (Registry.LocalMachine, Run, Approved + "Run"),
        StartupLocation.RunMachine32 => (Registry.LocalMachine, @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Run", Approved + "Run32"),
        StartupLocation.StartupFolderUser => (Registry.CurrentUser, "", Approved + "StartupFolder"),
        _ => (Registry.LocalMachine, "", Approved + "StartupFolder"),
    };

    public IEnumerable<(string Name, string Command)> ListRun(StartupLocation loc)
    {
        var (hive, run, _) = Map(loc);
        using var k = hive.OpenSubKey(run);
        if (k == null) yield break;
        foreach (var n in k.GetValueNames()) yield return (n, k.GetValue(n)?.ToString() ?? "");
    }

    public byte[]? GetApproved(StartupLocation loc, string name)
    {
        var (hive, _, ap) = Map(loc);
        using var k = hive.OpenSubKey(ap);
        return k?.GetValue(name) as byte[];
    }

    public void SetApproved(StartupLocation loc, string name, byte[]? value)
    {
        var (hive, _, ap) = Map(loc);
        using var k = hive.CreateSubKey(ap, writable: true);
        if (value == null) k.DeleteValue(name, throwOnMissingValue: false);
        else k.SetValue(name, value, RegistryValueKind.Binary);
    }
}

public sealed class FakeStartupRegistry : IStartupRegistry
{
    public Dictionary<StartupLocation, Dictionary<string, string>> Run { get; } = new();
    public Dictionary<(StartupLocation, string), byte[]> Approved { get; } = new();
    public IEnumerable<(string Name, string Command)> ListRun(StartupLocation loc) =>
        Run.TryGetValue(loc, out var d) ? d.Select(kv => (kv.Key, kv.Value)) : [];
    public byte[]? GetApproved(StartupLocation loc, string name) => Approved.TryGetValue((loc, name), out var v) ? v : null;
    public void SetApproved(StartupLocation loc, string name, byte[]? value)
    {
        if (value == null) Approved.Remove((loc, name)); else Approved[(loc, name)] = value;
    }
}

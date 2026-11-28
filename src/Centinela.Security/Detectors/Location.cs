using Centinela.Core.Util;

namespace Centinela.Security.Detectors;

public enum LocationClass { Sistema, ProgramFiles, Temp, AppData, Descargas, Escritorio, PerfilUsuario, Publica, OtraUnidad, CarpetaEscribible, ProgramData, Desconocida }

/// <summary>Clasifica una ruta por "quién puede escribir ahí". Las rutas de usuario son donde vive el malware común.</summary>
public sealed class LocationClassifier
{
    private readonly string _win, _pf, _pf86, _pd, _profile, _temp, _appData, _localAppData, _downloads, _desktop, _public;

    public LocationClassifier(string? userProfile = null)
    {
        _win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        _pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        _pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        _pd = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        _profile = userProfile ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        _temp = Path.GetTempPath();
        _appData = Path.Combine(_profile, @"AppData\Roaming");
        _localAppData = Path.Combine(_profile, @"AppData\Local");
        _downloads = Path.Combine(_profile, "Downloads");
        _desktop = Path.Combine(_profile, "Desktop");
        _public = Path.Combine(Path.GetDirectoryName(_profile) ?? @"C:\Users", "Public");
    }

    public LocationClass Classify(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) return LocationClass.Desconocida;
        if (PathUtil.IsUnder(path, _temp) || PathUtil.IsUnder(path, Path.Combine(_win, "Temp"))) return LocationClass.Temp;
        if (PathUtil.IsUnder(path, _win)) return LocationClass.Sistema;
        if (PathUtil.IsUnder(path, _pf) || PathUtil.IsUnder(path, _pf86)) return LocationClass.ProgramFiles;
        if (PathUtil.IsUnder(path, _pd)) return LocationClass.ProgramData;
        if (PathUtil.IsUnder(path, _downloads)) return LocationClass.Descargas;
        if (PathUtil.IsUnder(path, _desktop)) return LocationClass.Escritorio;
        if (PathUtil.IsUnder(path, _appData) || PathUtil.IsUnder(path, _localAppData)) return LocationClass.AppData;
        if (PathUtil.IsUnder(path, _public)) return LocationClass.Publica;
        if (PathUtil.IsUnder(path, _profile)) return LocationClass.PerfilUsuario;
        var root = Path.GetPathRoot(path);
        if (root != null && !root.Equals(Path.GetPathRoot(_win), StringComparison.OrdinalIgnoreCase)) return LocationClass.OtraUnidad;
        // Carpetas en la raíz de C: (C:\Algo): por herencia de permisos suelen ser modificables por cualquier usuario.
        return IsWritableByUsers(Path.GetDirectoryName(path)) ? LocationClass.CarpetaEscribible : LocationClass.Desconocida;
    }

    private readonly Dictionary<string, bool> _aclCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>¿La ACL de la carpeta da permiso de escritura a Usuarios, Usuarios autenticados, Todos, Interactivo o a tu usuario?</summary>
    public bool IsWritableByUsers(string? dir)
    {
        while (dir != null && !Directory.Exists(dir)) dir = Path.GetDirectoryName(dir);
        if (dir == null) return false;
        if (_aclCache.TryGetValue(dir, out var cached)) return cached;
        bool writable = false;
        try
        {
            var me = System.Security.Principal.WindowsIdentity.GetCurrent().User;
            var sids = new HashSet<string> { "S-1-5-32-545", "S-1-5-11", "S-1-1-0", "S-1-5-4" };
            if (me != null) sids.Add(me.Value);
            // Solo los bits que permiten crear o escribir archivos. (Modify/FullControl incluyen también lectura:
            // usarlos como máscara haría "escribible" cualquier carpeta legible, como System32.)
            const System.Security.AccessControl.FileSystemRights write =
                System.Security.AccessControl.FileSystemRights.WriteData | System.Security.AccessControl.FileSystemRights.AppendData;
            var acl = new DirectoryInfo(dir).GetAccessControl();
            foreach (System.Security.AccessControl.FileSystemAccessRule r in acl.GetAccessRules(true, true, typeof(System.Security.Principal.SecurityIdentifier)))
            {
                if (!sids.Contains(r.IdentityReference.Value) || (r.FileSystemRights & write) == 0) continue;
                if (r.AccessControlType == System.Security.AccessControl.AccessControlType.Deny) { writable = false; break; }
                if ((r.PropagationFlags & System.Security.AccessControl.PropagationFlags.InheritOnly) == 0) writable = true;
            }
        }
        catch { writable = false; }
        _aclCache[dir] = writable;
        return writable;
    }

    /// <summary>Carpetas donde cualquier programa de tu usuario puede escribir (o reemplazar el ejecutable).</summary>
    public static bool IsUserWritable(LocationClass c) => c is LocationClass.Temp or LocationClass.AppData or LocationClass.Descargas
        or LocationClass.Escritorio or LocationClass.PerfilUsuario or LocationClass.Publica or LocationClass.OtraUnidad or LocationClass.CarpetaEscribible;

    public static string Describe(LocationClass c) => c switch
    {
        LocationClass.Temp => "la carpeta de temporales",
        LocationClass.AppData => "AppData (escribible por tu usuario)",
        LocationClass.Descargas => "Descargas",
        LocationClass.Escritorio => "el Escritorio",
        LocationClass.PerfilUsuario => "tu carpeta de usuario",
        LocationClass.Publica => "la carpeta Pública",
        LocationClass.OtraUnidad => "otra unidad (D:/E:, escribible por usuarios)",
        LocationClass.CarpetaEscribible => "una carpeta en C: que cualquier usuario puede modificar",
        LocationClass.Sistema => "Windows",
        LocationClass.ProgramFiles => "Program Files",
        LocationClass.ProgramData => "ProgramData",
        _ => "una ubicación desconocida",
    };
}

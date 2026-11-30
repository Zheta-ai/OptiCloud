using System.Runtime.InteropServices;
using System.Text;

namespace Opticloud.Core.Sys;

/// <summary>Nombre para saludar: primer nombre visible de la cuenta de Windows o, si no hay, el usuario.</summary>
public static class UserName
{
    [DllImport("secur32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetUserNameExW(int format, StringBuilder name, ref uint size);

    public static string First()
    {
        try
        {
            uint size = 256;
            var sb = new StringBuilder((int)size);
            if (GetUserNameExW(3 /* NameDisplay */, sb, ref size) && sb.Length > 0)
                return sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries)[0];
        }
        catch { }
        var u = Environment.UserName;
        return u.Length > 0 ? char.ToUpper(u[0]) + u[1..] : "hola";
    }
}

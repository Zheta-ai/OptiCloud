using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace Opticloud.Agent;

public enum TrayState { Ok, Revisar, Urgente, Silencio }

/// <summary>
/// Ícono de la bandeja: la imagen de Opticloud con un punto de estado en la esquina
/// (verde = todo en orden, amarillo = algo para revisar, rojo = urgente, gris = modo silencio).
/// </summary>
internal sealed class TrayIcons : IDisposable
{
    private readonly Icon _base;
    private readonly Dictionary<TrayState, Icon> _cache = [];
    private readonly List<IntPtr> _handles = [];

    public TrayIcons()
    {
        using var s = typeof(TrayIcons).Assembly.GetManifestResourceStream("Opticloud.Agent.opticloud.ico")
                      ?? throw new InvalidOperationException("Falta el recurso opticloud.ico");
        var size = SystemInformation.SmallIconSize; // respeta el escalado de pantalla (16, 20, 24, 32...)
        _base = new Icon(s, size);
    }

    public Icon AppIcon => _base;

    public Icon For(TrayState state)
    {
        if (_cache.TryGetValue(state, out var ic)) return ic;
        var size = _base.Size;
        using var bmp = new Bitmap(size.Width, size.Height);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.DrawIcon(_base, new Rectangle(Point.Empty, size));
            var d = Math.Max(6, (int)(size.Width * 0.45));
            var rect = new Rectangle(size.Width - d, size.Height - d, d - 1, d - 1);
            var color = state switch
            {
                TrayState.Ok => Color.FromArgb(46, 190, 80),
                TrayState.Revisar => Color.FromArgb(245, 190, 30),
                TrayState.Urgente => Color.FromArgb(235, 50, 50),
                _ => Color.FromArgb(140, 140, 150),
            };
            using var b = new SolidBrush(color);
            using var p = new Pen(Color.FromArgb(20, 20, 24), Math.Max(1f, size.Width / 16f));
            g.FillEllipse(b, rect);
            g.DrawEllipse(p, rect);
        }
        var h = bmp.GetHicon();
        _handles.Add(h);
        ic = Icon.FromHandle(h);
        _cache[state] = ic;
        return ic;
    }

    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr h);

    public void Dispose()
    {
        foreach (var i in _cache.Values) i.Dispose();
        foreach (var h in _handles) DestroyIcon(h); // Icon.FromHandle no es dueño del handle
        _base.Dispose();
    }
}

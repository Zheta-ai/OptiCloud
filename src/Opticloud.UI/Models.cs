using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Media;
using Opticloud.Core.Plans;

namespace Opticloud.UI;

public abstract class Notify : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}

/// <summary>Una propuesta con casilla para aprobar.</summary>
public sealed class ProposalRow : Notify
{
    private bool _selected;
    public ProposedAction Action { get; }
    public ProposalRow(ProposedAction a, bool selected) { Action = a; _selected = selected; }
    public bool Selected { get => _selected; set => Set(ref _selected, value); }
    public string Kind => Action.Kind switch
    {
        ActionKind.Move => "Mover",
        ActionKind.Rename => "Renombrar",
        ActionKind.Quarantine => "A cuarentena",
        ActionKind.DeleteRegenerable => "Borrar (regenerable)",
        ActionKind.Flag => "Aviso",
        ActionKind.OfficialTool => "Herramienta oficial",
        _ => Action.Kind.ToString(),
    };
    public string Name => Action.RuleId == "space.recyclebin" ? "Papelera de reciclaje" : System.IO.Path.GetFileName(Action.Source.TrimEnd('\\'));
    public string From => Action.Source;
    public string To => Action.Destination ?? (Action.Kind == ActionKind.Quarantine ? "(cuarentena 30 días)" : "");
    public string Size => Action.SizeBytes > 0 ? Plan.FormatBytes(Action.SizeBytes) : "";
    public string Risk => Action.Risk.ToString() + (Action.Reversible ? " · reversible" : " · NO reversible");
    public string Reason => Action.Reason + (Action.Consequence != null ? "  →  " + Action.Consequence : "");
    public bool Actionable => Action.Kind is ActionKind.Move or ActionKind.Rename or ActionKind.Quarantine or ActionKind.DeleteRegenerable;
    /// <summary>Etiqueta de riesgo: fondo según nivel y texto claro siempre (el carmesí no se usa como texto: poco contraste).</summary>
    public Brush RiskBrush => Action.Risk switch
    {
        Core.Plans.Risk.Bajo => Brushes.Transparent,
        Core.Plans.Risk.Medio => (Brush)App.Current.Resources["Navy"],
        _ => (Brush)App.Current.Resources["Crimson"],
    };
    public Brush RiskBorder => Action.Risk == Core.Plans.Risk.Bajo ? (Brush)App.Current.Resources["Steel"] : RiskBrush;
}

public sealed class AlertRow
{
    public required Security.SecurityStore.StoredAlert A { get; init; }
    public string Level => A.Level.ToString().ToUpperInvariant();
    public Brush LevelBrush => (Brush)App.Current.Resources[A.Level switch { Security.AlertLevel.Urgente => "Urgente", Security.AlertLevel.Revisar => "Revisar", _ => "Info" }];
    /// <summary>Texto de la etiqueta: claro sobre carmesí/acero, oscuro sobre hielo (contraste suficiente en los tres).</summary>
    public Brush LevelText => (Brush)App.Current.Resources[A.Level == Security.AlertLevel.Revisar ? "Void" : "Ice"];
    public string Title => A.Title;
    public string Body => A.Body.Contains('\n') ? A.Body[(A.Body.IndexOf('\n') + 1)..] : A.Body;
    public string When => A.CreatedUtc.ToLocalTime().ToString("dd/MM HH:mm");
    public string Status => A.Status;
    public bool HasPath => A.Subject != null && (System.IO.File.Exists(A.Subject) || System.IO.Directory.Exists(A.Subject));
    public double Opacity => A.Status == "nueva" ? 1.0 : 0.55;
}

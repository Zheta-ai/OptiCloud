namespace Centinela.Security;

public sealed record Toast(AlertLevel Level, string Title, string Body, IReadOnlyList<Alert> Alerts);

/// <summary>
/// Qué avisos salen como notificación de Windows, sin spam:
///  - Info: nunca (solo en la pestaña Seguridad).
///  - Urgente: al momento (la deduplicación ya la hace el almacén).
///  - Revisar: agrupados, como mucho una notificación cada 15 min.
///  - Modo silencio (REAPER, juego, directo): solo Urgente; lo demás espera.
/// </summary>
public sealed class NotificationPolicy(TimeSpan? reviewInterval = null)
{
    private readonly TimeSpan _interval = reviewInterval ?? TimeSpan.FromMinutes(15);
    private readonly List<Alert> _pendingReview = [];
    private DateTime _lastReviewToast = DateTime.MinValue;

    public int PendingReview => _pendingReview.Count;

    public List<Toast> Decide(IEnumerable<Alert> newAlerts, DateTime nowUtc, bool quietMode)
    {
        var toasts = new List<Toast>();
        foreach (var a in newAlerts)
        {
            if (a.Level == AlertLevel.Urgente) toasts.Add(new Toast(a.Level, "Centinela: " + a.Title, a.WhyOdd, [a]));
            else if (a.Level == AlertLevel.Revisar) _pendingReview.Add(a);
        }
        if (!quietMode && _pendingReview.Count > 0 && nowUtc - _lastReviewToast >= _interval)
        {
            var group = _pendingReview.ToList();
            _pendingReview.Clear();
            _lastReviewToast = nowUtc;
            toasts.Add(group.Count == 1
                ? new Toast(AlertLevel.Revisar, "Centinela: " + group[0].Title, group[0].WhyOdd, group)
                : new Toast(AlertLevel.Revisar, $"Centinela: {group.Count} cosas para revisar",
                    string.Join(" · ", group.Take(3).Select(g => g.Title)) + (group.Count > 3 ? " …" : ""), group));
        }
        return toasts;
    }
}

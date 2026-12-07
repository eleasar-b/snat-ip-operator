namespace SnatIpOperator.Entities;

/// <summary>
/// Simplified Kubernetes condition (metav1.Condition).
/// </summary>
public sealed class Condition
{
    public string Type { get; set; } = string.Empty;

    public string Status { get; set; } = "Unknown";

    public string Reason { get; set; } = string.Empty;

    public string Message { get; set; } = string.Empty;

    public DateTime LastTransitionTime { get; set; }
}

public static class ConditionListExtensions
{
    /// <summary>
    /// Sets a condition. LastTransitionTime only changes when the status changes.
    /// Returns true if anything changed.
    /// </summary>
    public static bool Set(this List<Condition> conditions, string type, bool status, string reason, string message, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(conditions);
        ArgumentNullException.ThrowIfNull(time);

        var statusText = status ? "True" : "False";
        var existing = conditions.Find(c => c.Type == type);
        if (existing is null)
        {
            conditions.Add(new Condition
            {
                Type = type,
                Status = statusText,
                Reason = reason,
                Message = message,
                LastTransitionTime = time.GetUtcNow().UtcDateTime,
            });
            return true;
        }

        if (existing.Status == statusText && existing.Reason == reason && existing.Message == message)
        {
            return false;
        }

        if (existing.Status != statusText)
        {
            existing.LastTransitionTime = time.GetUtcNow().UtcDateTime;
        }

        existing.Status = statusText;
        existing.Reason = reason;
        existing.Message = message;
        return true;
    }

    public static bool Remove(this List<Condition> conditions, string type)
    {
        ArgumentNullException.ThrowIfNull(conditions);
        return conditions.RemoveAll(c => c.Type == type) > 0;
    }
}

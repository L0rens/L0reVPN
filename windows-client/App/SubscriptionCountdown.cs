namespace LoreVpn.App;

internal sealed record SubscriptionCountdown(string Remaining, double Fraction, bool Warning)
{
    public static SubscriptionCountdown Calculate(DateTimeOffset now, DateTimeOffset? start, DateTimeOffset expiry)
    {
        var left = expiry - now;
        var fraction = start.HasValue && expiry > start.Value
            ? Math.Clamp(left.TotalSeconds / (expiry - start.Value).TotalSeconds, 0, 1)
            : 0;
        if (left <= TimeSpan.Zero) return new("Срок истёк", 0, true);

        string remaining;
        if (left.TotalDays >= 60)
        {
            var startUtc = now.UtcDateTime;
            var endUtc = expiry.UtcDateTime;
            var months = (endUtc.Year - startUtc.Year) * 12 + endUtc.Month - startUtc.Month;
            if (startUtc.AddMonths(months) > endUtc) months--;
            remaining = months >= 12 ? $"{months / 12} г. {months % 12} мес."
                : $"{months} мес. {(endUtc - startUtc.AddMonths(months)).Days} дн.";
        }
        else remaining = left.TotalDays switch
        {
            >= 1 => $"{left.Days} дн. {left.Hours} ч.",
            _ when left.Hours > 0 => $"{left.Hours} ч. {left.Minutes} мин.",
            _ => $"{Math.Max(1, (int)Math.Ceiling(left.TotalMinutes))} мин.",
        };
        return new($"Осталось {remaining}", fraction, left < TimeSpan.FromDays(3));
    }
}

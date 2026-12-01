namespace FishyNet.Features;

public sealed record IspDataCapForecast(
    bool IsEnabled,
    DateOnly CycleStart,
    DateOnly CycleEnd,
    long UsedBytes,
    long CapBytes,
    long RemainingBytes,
    double UsedPercent,
    long DailyBurnBytes,
    DateOnly? ProjectedExhaustionDate,
    int AlertThresholdLevel, // 0, 75, 90, 100
    string SummaryText);

/// <summary>
/// Tracks ISP monthly data-cap usage across a configurable billing cycle start day,
/// computing daily burn rate, projected exhaustion date, and 75% / 90% / 100% threshold alerts.
/// </summary>
public static class IspDataCapTracker
{
    public static (DateOnly Start, DateOnly End) GetCurrentBillingCycle(DateOnly today, int cycleStartDay)
    {
        int clampedDay = Math.Clamp(cycleStartDay, 1, 28);
        DateOnly start;
        if (today.Day >= clampedDay)
        {
            start = new DateOnly(today.Year, today.Month, clampedDay);
        }
        else
        {
            DateOnly prevMonth = today.AddMonths(-1);
            start = new DateOnly(prevMonth.Year, prevMonth.Month, clampedDay);
        }

        DateOnly end = start.AddMonths(1).AddDays(-1);
        return (start, end);
    }

    public static IspDataCapForecast ComputeForecast(
        long usedBytesInCycle,
        int monthlyCapGB,
        int cycleStartDay,
        DateOnly? referenceDate = null)
    {
        DateOnly today = referenceDate ?? DateOnly.FromDateTime(DateTime.Now);
        (DateOnly start, DateOnly end) = GetCurrentBillingCycle(today, cycleStartDay);

        if (monthlyCapGB <= 0)
        {
            return new IspDataCapForecast(
                IsEnabled: false,
                CycleStart: start,
                CycleEnd: end,
                UsedBytes: usedBytesInCycle,
                CapBytes: 0,
                RemainingBytes: 0,
                UsedPercent: 0,
                DailyBurnBytes: 0,
                ProjectedExhaustionDate: null,
                AlertThresholdLevel: 0,
                SummaryText: "ISP Monthly Cap: Off");
        }

        long capBytes = monthlyCapGB * 1024L * 1024L * 1024L;
        long used = Math.Max(0L, usedBytesInCycle);
        long remaining = Math.Max(0L, capBytes - used);
        double pct = Math.Min(999.9, (used * 100.0) / capBytes);

        int daysElapsed = Math.Max(1, today.DayNumber - start.DayNumber + 1);
        long dailyBurn = used / daysElapsed;

        DateOnly? projectedExhaustion = null;
        if (remaining == 0)
        {
            projectedExhaustion = today;
        }
        else if (dailyBurn > 0)
        {
            long daysLeftAtRate = remaining / dailyBurn;
            if (daysLeftAtRate <= 365)
            {
                DateOnly candidate = today.AddDays((int)daysLeftAtRate);
                if (candidate <= end)
                {
                    projectedExhaustion = candidate;
                }
            }
        }

        int threshold = pct >= 100.0 ? 100 : pct >= 90.0 ? 90 : pct >= 75.0 ? 75 : 0;

        double usedGb = used / (1024.0 * 1024.0 * 1024.0);
        double burnGb = dailyBurn / (1024.0 * 1024.0 * 1024.0);
        string projText = projectedExhaustion.HasValue
            ? $" · Est. cap hit: {projectedExhaustion.Value:MMM dd}"
            : " · On track";

        string summary = $"ISP Cap: {usedGb:F1} / {monthlyCapGB} GB ({pct:F0}%) · {burnGb:F1} GB/day{projText}";

        return new IspDataCapForecast(
            IsEnabled: true,
            CycleStart: start,
            CycleEnd: end,
            UsedBytes: used,
            CapBytes: capBytes,
            RemainingBytes: remaining,
            UsedPercent: Math.Round(pct, 1),
            DailyBurnBytes: dailyBurn,
            ProjectedExhaustionDate: projectedExhaustion,
            AlertThresholdLevel: threshold,
            SummaryText: summary);
    }
}

namespace AKÇALMASİS.Services;

/// <summary>Masa kullanım ve randevu kuralları (appsettings.json "Rules"). 0 yazılan sınır o kuralı kapatır.</summary>
public record DeskRules(TimeSpan? AbsentLimit, TimeSpan? BreakLimit, double BreakMinutesPerHour, TimeSpan ReturnWindow, int PresenceDistanceCm,
    int MaxDaysAhead, double MaxDailyHours, int MaxOpenReservations)
{
    public static DeskRules From(IConfiguration config)
    {
        TimeSpan? Limit(string key, double fallback)
        {
            var minutes = config.GetValue($"Rules:{key}", fallback);
            return minutes > 0 ? TimeSpan.FromMinutes(minutes) : null;
        }
        return new DeskRules(
            Limit("AbsentMinutes", 20),
            Limit("BreakMinutes", 30),
            config.GetValue("Rules:BreakMinutesPerHour", 10.0),
            TimeSpan.FromMinutes(config.GetValue("Rules:ReturnWindowMinutes", 2.0)),
            config.GetValue("Rules:PresenceDistanceCm", 45),
            config.GetValue("Rules:MaxDaysAhead", 7),
            config.GetValue("Rules:MaxDailyHours", 8.0),
            config.GetValue("Rules:MaxOpenReservations", 3));
    }

    /// <summary>Verilen kullanım süresinin toplam mola hakkı (dakika); kural kapalıysa null.</summary>
    public double? BreakQuota(double hours) => BreakMinutesPerHour > 0 ? hours * BreakMinutesPerHour : null;

    /// <summary>Şimdi çıkılacak molanın en uzun süresi: kalan hak ile tek mola sınırından küçük olanı.</summary>
    public TimeSpan? NextBreak(double? minutesLeft)
    {
        TimeSpan? left = minutesLeft is { } m ? TimeSpan.FromMinutes(m) : null;
        return left is null ? BreakLimit : BreakLimit is null || left < BreakLimit ? left : BreakLimit;
    }
}

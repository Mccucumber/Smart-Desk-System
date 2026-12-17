using System.ComponentModel.DataAnnotations;

namespace AKÇALMASİS.Models;

public class Desk
{
    [Key]
    public string DeskId { get; set; } = string.Empty;

    public string DeskName { get; set; } = string.Empty;

    public string Status { get; set; } = "AVAILABLE"; // AVAILABLE | RESERVED | OCCUPIED | BREAK | WRONG_CARD | CLOSED

    // Görevli masayı bakım/arıza için kapattı: randevu alınamaz, kart oturum açmaz, boş cep kilitli kalır
    public bool IsClosed { get; set; }

    public bool IsOccupied { get; set; }

    public bool IsBreak { get; set; }

    public bool AccessGranted { get; set; }

    public bool? PendingLockCommand { get; set; }

    // Cepteki kart (molada boştur)
    public string? CardUid { get; set; }

    // Oturumun sahibi olan kart; molada kart öğrencinin yanındayken de oturum ona aittir
    public string? SessionCardUid { get; set; }

    // Öğrenci molaya çıkmak istedi; kart cepten alınınca mola başlar
    public bool BreakRequested { get; set; }

    // Öğrenci moladan dönüyor: cep kartı takması için açıldı
    public bool BreakReturning { get; set; }

    // Cebin dönüş için açıldığı an; kart kısa sürede takılmazsa cep yeniden kilitlenir
    public DateTime? BreakReturnOpenedAt { get; set; }

    public string? ReservedBy { get; set; }

    public DateTime? ReservationEnd { get; set; }

    public string? WifiSsid { get; set; }

    public string? WifiPassword { get; set; }

    public double Temperature { get; set; }

    public int DistanceCm { get; set; }

    public bool Motion { get; set; }

    public DateTime? OccupiedSince { get; set; }

    // Kart takılıyken masada kimsenin algılanmadığı an (mola dışında)
    public DateTime? AbsentSince { get; set; }

    public DateTime? BreakStartedAt { get; set; }

    public DateTime? BreakEndsAt { get; set; }

    // Mola hakkı: randevu değişince yenilenir (randevusuz oturumda BreakReservationId boştur)
    public int? BreakReservationId { get; set; }

    public DateTime? BreakQuotaSince { get; set; }

    public double? BreakTotalMinutes { get; set; }

    public double BreakUsedMinutes { get; set; }

    // Mola bitti ama öğrenci henüz masada algılanmadı; bu sırada yeni mola verilmez
    public bool AwaitingReturn { get; set; }

    // Oturumu süre nedeniyle kapatılan kart; çıkarılıp yeniden takılana kadar yetki almaz
    public string? ReleasedCardUid { get; set; }

    public DateTime LastSeen { get; set; } = DateTime.UtcNow;

    public double? BreakLeftMinutes => BreakTotalMinutes is { } total ? Math.Max(0, total - BreakUsedMinutes) : null;

    public void ClearSessionTimers()
    {
        AbsentSince = null;
        AwaitingReturn = false;
        BreakRequested = false;
        BreakReturning = false;
        BreakReturnOpenedAt = null;
        BreakStartedAt = null;
        BreakEndsAt = null;
        BreakReservationId = null;
        BreakQuotaSince = null;
        BreakTotalMinutes = null;
        BreakUsedMinutes = 0;
    }

    /// <summary>Oturumu kapatır; masa durumu bir sonraki telemetride yeniden hesaplanır.</summary>
    public void EndSession()
    {
        AccessGranted = false;
        SessionCardUid = null;
        ReservedBy = null;
        ReservationEnd = null;
        WifiSsid = null;
        WifiPassword = null;
        PendingLockCommand = null;
        ClearSessionTimers();
        IsOccupied = false;
        OccupiedSince = null;
        Status = "AVAILABLE";
    }
}
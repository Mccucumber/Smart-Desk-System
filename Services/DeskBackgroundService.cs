using AKÇALMASİS.Data;
using Microsoft.EntityFrameworkCore;

namespace AKÇALMASİS.Services;

public class DeskBackgroundService(IServiceScopeFactory scopeFactory, ILogger<DeskBackgroundService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopeFactory.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var now = DateTime.UtcNow;

                // 1. 15 dk içinde kart takılmayan bekleyen randevuları iptal et
                var expiredPending = await db.Reservations
                    .Where(r => r.Status == "PENDING" && r.StartTime.AddMinutes(15) <= now)
                    .ToListAsync(stoppingToken);

                foreach (var res in expiredPending)
                {
                    var desk = await db.Desks.FindAsync([res.DeskId], stoppingToken);
                    // Cepte başkasının kartı varsa öğrenci kartını takamaz; kart çıkana kadar randevu düşmez
                    if (desk is not null && desk.Status == "WRONG_CARD") continue;

                    res.Status = "CANCELLED";
                    if (desk is not null && desk.Status == "RESERVED" && !desk.IsOccupied)
                    {
                        desk.Status = "AVAILABLE";
                        desk.ReservedBy = null;
                        desk.ReservationEnd = null;
                    }
                }

                // 2. Süresi dolan aktif randevuları tamamla ve Wi-Fi yayınını kapat
                var expiredActive = await db.Reservations
                    .Include(r => r.User)
                    .Where(r => r.Status == "ACTIVE" && r.EndTime <= now)
                    .ToListAsync(stoppingToken);

                foreach (var res in expiredActive)
                {
                    res.Status = "COMPLETED";
                    var desk = await db.Desks.FindAsync([res.DeskId], stoppingToken);

                    // Öğrencinin aynı masada sıradaki randevusu varsa oturum (ve varsa mola) kesilmeden sürer
                    var next = await db.Reservations
                        .Where(r => r.Id != res.Id && r.DeskId == res.DeskId && r.UserId == res.UserId
                                    && (r.Status == "PENDING" || r.Status == "ACTIVE")
                                    && r.StartTime <= now.AddMinutes(15) && r.EndTime > now)
                        .OrderBy(r => r.StartTime)
                        .FirstOrDefaultAsync(stoppingToken);
                    if (desk is not null && desk.SessionCardUid is not null && desk.SessionCardUid == res.User?.CardUid.ToUpperInvariant()
                        && desk.LastSeen > now.AddSeconds(-30) && next is not null)
                    {
                        next.Status = "ACTIVE";
                        desk.ReservationEnd = next.EndTime;
                    }
                    else if (desk is not null)
                    {
                        // Oturum (ve varsa mola) biter; cep kilidi sonraki telemetride açılır
                        desk.AccessGranted = false;
                        desk.SessionCardUid = null;
                        desk.ClearSessionTimers();
                        desk.ReservedBy = null;
                        desk.ReservationEnd = null;
                        desk.WifiSsid = null;
                        desk.WifiPassword = null;
                        desk.Status = desk.IsOccupied ? "OCCUPIED" : "AVAILABLE";
                    }
                }

                // 3. Yaklaşan (15 dk kala) veya aktif randevusu olan boş masaları RESERVED yap
                var activeOrUpcoming = await db.Reservations
                    .Include(r => r.User)
                    .Where(r => (r.Status == "PENDING" || r.Status == "ACTIVE")
                                && r.StartTime <= now.AddMinutes(15) && r.EndTime > now)
                    .ToListAsync(stoppingToken);

                foreach (var res in activeOrUpcoming)
                {
                    var desk = await db.Desks.FindAsync([res.DeskId], stoppingToken);
                    if (desk is not null && !desk.IsClosed && res.Status == "PENDING" && !desk.IsOccupied && !desk.IsBreak)
                    {
                        desk.Status = "RESERVED";
                        desk.ReservedBy = res.User?.FullName;
                        desk.ReservationEnd = res.EndTime;
                    }
                }

                await db.SaveChangesAsync(stoppingToken);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "DeskBackgroundService döngüsünde hata oluştu.");
            }

            await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
        }
    }
}
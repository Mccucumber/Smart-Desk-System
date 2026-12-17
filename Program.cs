using AKÇALMASİS.Admin;
using AKÇALMASİS.Data;
using AKÇALMASİS.Dtos;
using AKÇALMASİS.Models;
using AKÇALMASİS.Services;
using AKÇALMASİS.Student;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddDbContext<AppDbContext>(options =>
    options.UseSqlite(builder.Configuration.GetConnectionString("DefaultConnection") ?? "Data Source=smartdesk.db"));

builder.Services.AddHostedService<DeskBackgroundService>();

var app = builder.Build();

using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    db.Database.Migrate();
    db.Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL;");
}

static DateTime Utc(DateTime d) => DateTime.SpecifyKind(d, DateTimeKind.Utc);

app.UseDefaultFiles();
app.UseStaticFiles();

app.MapPost("/api/desks/telemetry", async (TelemetryRequestDto req, AppDbContext db, IConfiguration config) =>
{
    var now = DateTime.UtcNow;
    var normalizedUid = string.IsNullOrWhiteSpace(req.CardUid) ? null : req.CardUid.Trim().ToUpperInvariant();

    var desk = await db.Desks.FindAsync(req.DeskId);
    if (desk is null)
    {
        desk = new Desk
        {
            DeskId = req.DeskId,
            DeskName = req.DeskName
        };
        db.Desks.Add(desk);
    }

    var rules = DeskRules.From(config);
    var legNear = req.DistanceCm > 0 && req.DistanceCm < rules.PresenceDistanceCm;
    var present = req.Motion || legNear; // Kart cepte kalsa bile masada gerçekten biri var mı
    var wasOffline = (now - desk.LastSeen).TotalSeconds > 30;
    var alreadySeated = normalizedUid is not null && desk.AccessGranted && desk.CardUid == normalizedUid;

    // Kart çıktıysa veya değiştiyse önceki oturumun sayaçları geçersizdir
    if (desk.CardUid != normalizedUid)
    {
        desk.ClearSessionTimers();
        desk.ReleasedCardUid = null;
    }
    var released = normalizedUid is not null && desk.ReleasedCardUid == normalizedUid;

    // Kart çıkarıldıysa bekleyen komutu sıfırla; cihaz komutu uyguladıysa temizle
    if (normalizedUid is null)
        desk.PendingLockCommand = null;
    else if (desk.PendingLockCommand.HasValue && desk.PendingLockCommand == req.IsBreak)
        desk.PendingLockCommand = null;

    desk.DeskName = req.DeskName;
    desk.IsBreak = req.IsBreak;
    desk.CardUid = normalizedUid;
    desk.Temperature = req.Temperature;
    desk.DistanceCm = req.DistanceCm;
    desk.Motion = req.Motion;
    desk.LastSeen = now;

    // Aktif/mevcut randevu kontrolü
    var reservation = await db.Reservations
        .Include(r => r.User)
        .Where(r => r.DeskId == req.DeskId
                    && (r.Status == "PENDING" || r.Status == "ACTIVE")
                    && r.StartTime <= now.AddMinutes(15)
                    && r.EndTime > now)
        .OrderBy(r => r.StartTime)
        .FirstOrDefaultAsync();

    var matchedUser = normalizedUid is not null
        ? await db.Users.FirstOrDefaultAsync(u => u.CardUid.ToUpper() == normalizedUid)
        : null;

    bool accessGranted = false;
    string? reservedBy = reservation?.User?.FullName;
    DateTime? reservationEnd = reservation?.EndTime;
    var wifiConfig = new WifiConfigDto(false, "", "");

    // Ağ adı herkese görünür, bu yüzden öğrenci adı içermez. eduroam olan kurumlarda ayarla kapatılır.
    WifiConfigDto PersonalWifi(User user) => config.GetValue("PersonalWifi:Enabled", true)
        ? new WifiConfigDto(true, req.DeskId, user.PersonalWifiPassword)
        : new WifiConfigDto(false, "", "");

    if (released)
    {
        // Unutulan kart: yetki yok, cep kilitliyse açılır
        desk.PendingLockCommand = req.IsBreak ? false : null;
    }
    else if (normalizedUid is not null)
    {
        if (reservation is not null)
        {
            if (reservation.User is not null &&
                string.Equals(reservation.User.CardUid, normalizedUid, StringComparison.OrdinalIgnoreCase))
            {
                reservation.Status = "ACTIVE";
                accessGranted = true;
                reservedBy = reservation.User.FullName;
                reservationEnd = reservation.EndTime;

                wifiConfig = PersonalWifi(reservation.User);
            }
            else
            {
                accessGranted = false;
                desk.PendingLockCommand = false;
            }
        }
        // Bir öğrenci aynı anda tek masada oturabilir: randevusu başka masadaysa burada oturum açılmaz
        else if (matchedUser is not null && !alreadySeated && await db.Reservations.AnyAsync(r =>
                     r.UserId == matchedUser.Id && r.DeskId != req.DeskId && r.Status == "PENDING"
                     && r.StartTime <= now.AddMinutes(15) && r.EndTime > now))
        {
            desk.PendingLockCommand = false;
        }
        else if (matchedUser is not null)
        {
            accessGranted = true;
            reservedBy = matchedUser.FullName;
            wifiConfig = PersonalWifi(matchedUser);
        }
    }
    else if (reservation is not null && reservation.Status == "ACTIVE")
    {
        reservation.Status = "COMPLETED";
    }

    // Kart buraya takıldıysa önceki masadan ayrılmıştır (o masa çevrimdışıyken çıkarılmış olabilir)
    if (accessGranted && !alreadySeated && matchedUser is not null)
    {
        var oldReservations = await db.Reservations
            .Where(r => r.UserId == matchedUser.Id && r.DeskId != req.DeskId && r.Status == "ACTIVE")
            .ToListAsync();
        foreach (var old in oldReservations) old.Status = "COMPLETED";

        var oldDesks = await db.Desks
            .Where(d => d.DeskId != req.DeskId && d.AccessGranted && d.CardUid == normalizedUid)
            .ToListAsync();
        foreach (var old in oldDesks) old.EndSession();
    }

    // Masada görünmeme ve mola süreleri
    if (accessGranted)
    {
        if (desk.BreakQuotaSince is null || desk.BreakReservationId != reservation?.Id)
        {
            desk.BreakReservationId = reservation?.Id;
            desk.BreakQuotaSince = now;
            desk.BreakUsedMinutes = 0;
        }
        // Randevulu: randevu süresine göre. Randevusuz: oturdukça her başlayan saat için.
        desk.BreakTotalMinutes = rules.BreakQuota(reservation is not null
            ? (reservation.EndTime - reservation.StartTime).TotalHours
            : Math.Floor((now - desk.BreakQuotaSince.Value).TotalHours) + 1);
    }

    if (!accessGranted)
    {
        desk.ClearSessionTimers();
    }
    else if (req.IsBreak)
    {
        if (desk.BreakStartedAt is null)
        {
            desk.BreakStartedAt = now;
            // Görevli hakkı bitmiş öğrenciyi kilitlerse masa anında boşalmasın diye en az 1 dk
            desk.BreakEndsAt = now + rules.NextBreak(desk.BreakLeftMinutes is { } left ? Math.Max(1, left) : null);
        }
        desk.AbsentSince = null;
    }
    else
    {
        if (desk.BreakStartedAt is not null)
        {
            // Mola sırasında yeni randevu başladıysa önceki kısım onun hakkından düşmez
            var countedFrom = desk.BreakStartedAt > desk.BreakQuotaSince ? desk.BreakStartedAt : desk.BreakQuotaSince;
            desk.BreakUsedMinutes += (now - countedFrom!.Value).TotalMinutes;
            desk.BreakStartedAt = null;
            desk.BreakEndsAt = null;
            desk.AwaitingReturn = true;
        }
        if (present)
        {
            desk.AbsentSince = null;
            desk.AwaitingReturn = false;
        }
        else if (desk.AbsentSince is null || wasOffline) // Bağlantı yokken geçen süre sayılmaz
            desk.AbsentSince = now;
    }

    if (now >= desk.BreakEndsAt || now - desk.AbsentSince >= rules.AbsentLimit)
    {
        if (reservation is not null) reservation.Status = "COMPLETED";
        reservation = null;
        accessGranted = false;
        released = true;
        reservedBy = null;
        reservationEnd = null;
        wifiConfig = new WifiConfigDto(false, "", "");
        desk.ReleasedCardUid = normalizedUid;
        desk.ClearSessionTimers();
        desk.PendingLockCommand = req.IsBreak ? false : null;
    }

    // Cihaz takılı her kartı dolu sayar; unutulmuş kartta yalnızca sensörlere bakılır
    var occupied = released ? legNear && req.Motion : req.IsOccupied;
    if (!occupied)
        desk.OccupiedSince = null;
    else if (!desk.IsOccupied)
        desk.OccupiedSince = now;
    desk.IsOccupied = occupied;

    desk.AccessGranted = accessGranted;
    desk.ReservedBy = accessGranted ? reservedBy : reservation?.User?.FullName;
    desk.ReservationEnd = reservationEnd;
    desk.WifiSsid = wifiConfig.Enabled ? wifiConfig.Ssid : null;
    desk.WifiPassword = wifiConfig.Enabled ? wifiConfig.Password : null;

    if (req.IsBreak && accessGranted)
        desk.Status = "BREAK";
    else if (normalizedUid is not null && !accessGranted && !released)
        desk.Status = "WRONG_CARD"; // Kart takılı ama yetkisiz: masa dolu sayılmaz, ekranda hata gösterilir
    else if (occupied)
        desk.Status = "OCCUPIED";
    else if (reservation is not null && reservation.Status == "PENDING")
        desk.Status = "RESERVED";
    else
        desk.Status = "AVAILABLE";

    var lastLog = await db.TelemetryLogs
        .Where(l => l.DeskId == req.DeskId)
        .OrderByDescending(l => l.Id)
        .FirstOrDefaultAsync();

    if (lastLog is null || (now - lastLog.Timestamp).TotalSeconds >= 30 || lastLog.IsOccupied != occupied)
    {
        db.TelemetryLogs.Add(new TelemetryLog
        {
            DeskId = req.DeskId,
            Temperature = req.Temperature,
            IsOccupied = occupied,
            Timestamp = now
        });
    }

    await db.SaveChangesAsync();

    bool? responseLockCommand = desk.PendingLockCommand;
    if (responseLockCommand == true && !accessGranted)
        responseLockCommand = false;

    return Results.Ok(new TelemetryResponseDto(
        true,
        accessGranted,
        responseLockCommand,
        reservedBy,
        wifiConfig
    ));
});

// Girişsiz görünüm: yalnızca masa durumu ve dolu saatler (isim, kart ve Wi-Fi bilgisi içermez)
app.MapGet("/api/desks", async (AppDbContext db) =>
{
    var now = DateTime.UtcNow;
    var desks = await db.Desks.OrderBy(d => d.DeskId).ToListAsync();
    var reservations = await db.Reservations
        .Where(r => (r.Status == "PENDING" || r.Status == "ACTIVE") && r.EndTime > now)
        .OrderBy(r => r.StartTime)
        .ToListAsync();
    var users = await db.Users.Select(u => new { u.Id, CardUid = u.CardUid.ToUpper() }).ToListAsync();

    string? CardError(Desk d)
    {
        if (d.CardUid is not null && d.ReleasedCardUid == d.CardUid)
            return "Masada unutulmuş bir kart var. Lütfen görevliye teslim edin.";
        if (d.Status != "WRONG_CARD") return null;

        var owner = users.FirstOrDefault(u => u.CardUid == d.CardUid);
        if (owner is null) return "Bu kart sistemde kayıtlı değil. Lütfen görevliye başvurun.";

        var current = reservations.Where(r => r.StartTime <= now.AddMinutes(15)).ToList();
        var otherDesk = current.FirstOrDefault(r => r.UserId == owner.Id && r.DeskId != d.DeskId);
        return otherDesk is not null && !current.Any(r => r.DeskId == d.DeskId)
            ? $"Bu kartın randevusu {otherDesk.DeskId} için. Lütfen kartınızı alın."
            : "Bu masa başkasına ayrılmış. Lütfen kartınızı alın.";
    }

    return Results.Ok(desks.Select(d => new PublicDeskDto(
        d.DeskId,
        d.DeskName,
        d.Status,
        (now - d.LastSeen).TotalSeconds <= 10,
        d.Temperature,
        CardError(d),
        reservations.Where(r => r.DeskId == d.DeskId).Select(r => new BusySlotDto(
            Utc(r.StartTime),
            Utc(r.EndTime))))));
});

app.MapGet("/api/desks/{deskId}/logs", async (string deskId, AppDbContext db) =>
{
    var rawLogs = await db.TelemetryLogs
        .Where(l => l.DeskId == deskId)
        .OrderByDescending(l => l.Id)
        .Take(50)
        .OrderBy(l => l.Id)
        .ToListAsync();

    var logs = rawLogs.Select(l => new TelemetryLogDto(Utc(l.Timestamp), l.Temperature, l.IsOccupied));
    return Results.Ok(logs);
});

app.MapStudentEndpoints();
app.MapAdminEndpoints();

// ESP32'nin aynı ağdan (telefon hotspot) erişebilmesi için tüm arayüzleri dinle
app.Urls.Add("http://0.0.0.0:5000");

app.Run();
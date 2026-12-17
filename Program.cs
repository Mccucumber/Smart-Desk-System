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
// Sayfa güncellenince tarayıcı eski sürümü önbellekten göstermesin
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = ctx => ctx.Context.Response.Headers.CacheControl = "no-cache"
});

app.MapPost("/api/desks/telemetry", async (TelemetryRequestDto req, AppDbContext db, IConfiguration config) =>
{
    var now = DateTime.UtcNow;
    var uid = string.IsNullOrWhiteSpace(req.CardUid) ? null : req.CardUid.Trim().ToUpperInvariant();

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

    desk.DeskName = req.DeskName;
    desk.IsBreak = req.IsBreak; // Cihazda cep kilidi kapalı mı
    desk.CardUid = uid;
    desk.Temperature = req.Temperature;
    desk.DistanceCm = req.DistanceCm;
    desk.Motion = req.Motion;
    desk.LastSeen = now;

    // Oturumu kapatılan kart çıkarılınca normal karta döner
    if (desk.ReleasedCardUid is not null && desk.ReleasedCardUid != uid)
        desk.ReleasedCardUid = null;
    var released = uid is not null && desk.ReleasedCardUid == uid;

    var reservation = await db.Reservations
        .Include(r => r.User)
        .Where(r => r.DeskId == req.DeskId
                    && (r.Status == "PENDING" || r.Status == "ACTIVE")
                    && r.StartTime <= now.AddMinutes(15)
                    && r.EndTime > now)
        .OrderBy(r => r.StartTime)
        .FirstOrDefaultAsync();

    bool OwnedBy(Reservation? r, string? card) =>
        r?.User is not null && card is not null && string.Equals(r.User.CardUid, card, StringComparison.OrdinalIgnoreCase);

    // Oturumu kapatır; sahibinin aktif randevusu tamamlanır. Cep kilidi en sondaki kuralla açılır.
    void EndSessionHere()
    {
        if (reservation is not null && reservation.Status == "ACTIVE" && OwnedBy(reservation, desk.SessionCardUid))
            reservation.Status = "COMPLETED";
        desk.SessionCardUid = null;
        desk.ClearSessionTimers();
    }

    // ---- 1. Açık oturumun kart hareketleri ----
    // Molada kart öğrencinin yanındadır (kütüphane turnikesi için); boş cep kilitlenir, masa ona ayrılı kalır.
    if (desk.SessionCardUid is { } owner)
    {
        // Eski sürümden kalan bekleyen istek: mola şimdi başlar
        if (desk.BreakRequested && desk.BreakStartedAt is null)
        {
            desk.BreakStartedAt = now;
            desk.BreakEndsAt = now + rules.NextBreak(desk.BreakLeftMinutes is { } left ? Math.Max(1, left) : null);
        }

        if (desk.BreakStartedAt is not null)
        {
            // Mola "Molaya çık" ile başlar; kart cepten alınınca boş cep kilitlenir
            if (uid is null && desk.BreakRequested)
                desk.BreakRequested = false;
            else if (uid == owner && !desk.BreakRequested)
            {
                // Kart geri takıldı: mola biter. Mola sırasında yeni randevu başladıysa önceki kısım onun hakkından düşmez.
                var countedFrom = desk.BreakStartedAt > desk.BreakQuotaSince ? desk.BreakStartedAt : desk.BreakQuotaSince;
                desk.BreakUsedMinutes += (now - countedFrom!.Value).TotalMinutes;
                desk.BreakStartedAt = null;
                desk.BreakEndsAt = null;
                desk.BreakReturning = false;
                desk.AbsentSince = null;
            }
        }
        else if (uid != owner)
        {
            EndSessionHere(); // Kart molaya çıkılmadan çıkarıldı (veya değişti): oturum biter
        }
    }

    // Kapalı masada oturum sürmez (görevli kapattığında açık kalmışsa burada kapanır)
    if (desk.IsClosed && desk.SessionCardUid is not null)
        EndSessionHere();

    var onBreak = desk.SessionCardUid is not null && desk.BreakStartedAt is not null;

    // ---- 2. Cepteki kartın yetkisi ----
    var matchedUser = uid is not null
        ? await db.Users.FirstOrDefaultAsync(u => u.CardUid.ToUpper() == uid)
        : null;
    var alreadySeated = uid is not null && desk.SessionCardUid == uid;

    bool accessGranted = false;
    if (uid is not null && !released && !onBreak && !desk.IsClosed) // Molada cebe takılan başka kart masayı alamaz
    {
        if (reservation is not null)
            accessGranted = OwnedBy(reservation, uid);
        // Bir öğrenci aynı anda tek masada oturabilir: randevusu başka masadaysa burada oturum açılmaz
        else if (matchedUser is not null)
            accessGranted = alreadySeated || !await db.Reservations.AnyAsync(r =>
                r.UserId == matchedUser.Id && r.DeskId != req.DeskId && r.Status == "PENDING"
                && r.StartTime <= now.AddMinutes(15) && r.EndTime > now);
    }

    if (alreadySeated && !accessGranted && !onBreak)
        EndSessionHere(); // Örn. randevusuz otururken masanın sıradaki randevusu yaklaştı

    if (accessGranted)
    {
        if (OwnedBy(reservation, uid)) reservation!.Status = "ACTIVE";
        if (!alreadySeated)
        {
            desk.SessionCardUid = uid;
            desk.ClearSessionTimers();

            // Kart buraya takıldıysa önceki masadan ayrılmıştır (o masa çevrimdışıyken çıkarılmış olabilir)
            var oldReservations = await db.Reservations
                .Where(r => r.UserId == matchedUser!.Id && r.DeskId != req.DeskId && r.Status == "ACTIVE")
                .ToListAsync();
            foreach (var old in oldReservations) old.Status = "COMPLETED";
            var oldDesks = await db.Desks
                .Where(d => d.DeskId != req.DeskId && d.SessionCardUid == uid)
                .ToListAsync();
            foreach (var old in oldDesks) old.EndSession();
        }
    }

    // Molada masanın sıradaki randevusu başka birine aitse mola ve oturum biter
    if (onBreak && reservation is not null && !OwnedBy(reservation, desk.SessionCardUid))
        EndSessionHere();

    onBreak = desk.SessionCardUid is not null && desk.BreakStartedAt is not null;
    var sessionOpen = desk.SessionCardUid is not null;
    var ownReservation = OwnedBy(reservation, desk.SessionCardUid) ? reservation : null;

    // ---- 3. Mola hakkı, masada görünmeme ve süre sınırları ----
    if (sessionOpen)
    {
        if (desk.BreakQuotaSince is null || desk.BreakReservationId != ownReservation?.Id)
        {
            desk.BreakReservationId = ownReservation?.Id;
            desk.BreakQuotaSince = now;
            desk.BreakUsedMinutes = 0;
        }
        // Randevulu: randevu süresine göre. Randevusuz: oturdukça her başlayan saat için.
        desk.BreakTotalMinutes = rules.BreakQuota(ownReservation is not null
            ? (ownReservation.EndTime - ownReservation.StartTime).TotalHours
            : Math.Floor((now - desk.BreakQuotaSince.Value).TotalHours) + 1);

        if (onBreak || present)
            desk.AbsentSince = null;
        else if (desk.AbsentSince is null || wasOffline) // Bağlantı yokken geçen süre sayılmaz
            desk.AbsentSince = now;

        if (now >= desk.BreakEndsAt || now - desk.AbsentSince >= rules.AbsentLimit)
        {
            if (uid == desk.SessionCardUid) desk.ReleasedCardUid = uid; // Kart cepte unutuldu
            EndSessionHere();
            accessGranted = false;
            released = uid is not null && desk.ReleasedCardUid == uid;
        }
    }

    onBreak = desk.SessionCardUid is not null && desk.BreakStartedAt is not null;
    sessionOpen = desk.SessionCardUid is not null;
    ownReservation = OwnedBy(reservation, desk.SessionCardUid) ? reservation : null;
    var sessionUser = sessionOpen
        ? ownReservation?.User ?? await db.Users.FirstOrDefaultAsync(u => u.CardUid.ToUpper() == desk.SessionCardUid)
        : null;

    // Dönüş için açılan cebe kısa sürede kart takılmazsa cep yeniden kilitlenir, mola sürer.
    // Böylece uzaktan "Molayı bitir"e basılıp açık kalan cebe başkası kart takamaz.
    if (onBreak && desk.BreakReturning && uid is null && now - desk.BreakReturnOpenedAt >= rules.ReturnWindow)
    {
        desk.BreakReturning = false;
        desk.BreakReturnOpenedAt = null;
    }

    // ---- 4. Cep kilidi: yalnızca molada ve öğrenci dönüşte açmadıysa kilitli ----
    // Kapalı masada boş cep kilitli durur; ESP kart takılıyken zaten kilitlemez
    var wantLocked = (onBreak && !desk.BreakReturning) || (desk.IsClosed && uid is null);
    desk.PendingLockCommand = req.IsBreak == wantLocked ? null : wantLocked;

    // Ağ adı herkese görünür, bu yüzden öğrenci adı içermez. eduroam olan kurumlarda ayarla kapatılır.
    var wifiConfig = accessGranted && sessionUser is not null && config.GetValue("PersonalWifi:Enabled", true)
        ? new WifiConfigDto(true, req.DeskId, sessionUser.PersonalWifiPassword)
        : new WifiConfigDto(false, "", "");

    // Masa yalnızca onaylı oturumda, molada (ayrılı) ya da sensörler birini görürse dolu sayılır.
    // Reddedilen veya unutulan kart masayı dolu yapmaz.
    var occupied = onBreak || accessGranted || (legNear && req.Motion);
    if (!occupied)
        desk.OccupiedSince = null;
    else if (!desk.IsOccupied)
        desk.OccupiedSince = now;
    desk.IsOccupied = occupied;

    desk.AccessGranted = accessGranted;
    desk.ReservedBy = sessionUser?.FullName ?? reservation?.User?.FullName;
    desk.ReservationEnd = sessionOpen ? ownReservation?.EndTime : reservation?.EndTime;
    desk.WifiSsid = wifiConfig.Enabled ? wifiConfig.Ssid : null;
    desk.WifiPassword = wifiConfig.Enabled ? wifiConfig.Password : null;

    if (desk.IsClosed)
        desk.Status = "CLOSED";
    else if (uid is not null && !accessGranted && !released && !(onBreak && uid == desk.SessionCardUid))
        desk.Status = "WRONG_CARD"; // Kart takılı ama yetkisiz: ekranda hata gösterilir
    else if (onBreak)
        desk.Status = "BREAK";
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

    return Results.Ok(new TelemetryResponseDto(
        true,
        accessGranted,
        desk.PendingLockCommand,
        accessGranted ? sessionUser?.FullName : null,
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
        if (d.IsClosed)
            return d.CardUid is not null ? "Masa kapalı. Lütfen kartınızı alın." : null;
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
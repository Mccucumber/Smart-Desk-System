using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using AKÇALMASİS.Data;
using AKÇALMASİS.Models;
using AKÇALMASİS.Student;
using Microsoft.EntityFrameworkCore;

namespace AKÇALMASİS.Admin;

public record AdminLoginDto(string Password);
public record AdminUserDto(string FullName, string StudentNumber, string CardUid, string PersonalWifiPassword);
public record AdminPasswordDto(string Password);
public record AdminExtendDto(int Minutes);
public record AdminLockDto(bool Lock);
public record AdminClosedDto(bool Closed);

public static class AdminEndpoints
{
    private const string TokenHeader = "X-Admin-Token";
    private static readonly TimeSpan TokenLifetime = TimeSpan.FromHours(12);

    // Basit bellek içi oturum: token -> son geçerlilik zamanı (sunucu yeniden başlarsa tekrar giriş gerekir)
    private static readonly ConcurrentDictionary<string, DateTime> Tokens = new();

    private static DateTime Utc(DateTime d) => DateTime.SpecifyKind(d, DateTimeKind.Utc);
    private static DateTime? Utc(DateTime? d) => d.HasValue ? Utc(d.Value) : null;

    public static void MapAdminEndpoints(this WebApplication app)
    {
        // ---------- Giriş / Çıkış ----------
        app.MapPost("/api/admin/login", (AdminLoginDto req, IConfiguration config) =>
        {
            var expected = config["Admin:Password"] ?? "";
            var given = req.Password ?? "";
            var ok = expected.Length > 0 &&
                     CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(given), Encoding.UTF8.GetBytes(expected));
            if (!ok)
                return Results.Json(new { message = "Şifre hatalı." }, statusCode: 401);

            var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            Tokens[token] = DateTime.UtcNow.Add(TokenLifetime);
            return Results.Ok(new { token });
        });

        var admin = app.MapGroup("/api/admin").AddEndpointFilter(async (ctx, next) =>
        {
            var token = ctx.HttpContext.Request.Headers[TokenHeader].ToString();
            if (string.IsNullOrEmpty(token) || !Tokens.TryGetValue(token, out var expires) || expires < DateTime.UtcNow)
            {
                if (!string.IsNullOrEmpty(token)) Tokens.TryRemove(token, out _);
                return Results.Json(new { message = "Oturum geçersiz, tekrar giriş yapın." }, statusCode: 401);
            }
            return await next(ctx);
        });

        admin.MapPost("/logout", (HttpContext http) =>
        {
            Tokens.TryRemove(http.Request.Headers[TokenHeader].ToString(), out _);
            return Results.Ok(new { ok = true });
        });

        // ---------- Kullanıcı & Kart Yönetimi ----------
        admin.MapGet("/users", async (AppDbContext db) =>
        {
            var users = await db.Users
                .OrderBy(u => u.FullName)
                .Select(u => new
                {
                    u.Id,
                    u.FullName,
                    u.StudentNumber,
                    u.CardUid,
                    u.PersonalWifiPassword,
                    ReservationCount = db.Reservations.Count(r => r.UserId == u.Id)
                })
                .ToListAsync();
            return Results.Ok(users);
        });

        admin.MapPost("/users", async (AdminUserDto req, AppDbContext db) =>
        {
            var error = await ValidateUser(req, null, db);
            if (error is not null) return Results.BadRequest(new { message = error });

            var user = new User
            {
                FullName = req.FullName.Trim(),
                StudentNumber = req.StudentNumber.Trim(),
                CardUid = NormalizeUid(req.CardUid),
                PersonalWifiPassword = req.PersonalWifiPassword
            };
            db.Users.Add(user);
            await db.SaveChangesAsync();
            return Results.Ok(new { ok = true, user.Id });
        });

        admin.MapPut("/users/{id:int}", async (int id, AdminUserDto req, AppDbContext db) =>
        {
            var user = await db.Users.FindAsync(id);
            if (user is null) return Results.NotFound(new { message = "Kullanıcı bulunamadı." });

            var error = await ValidateUser(req, id, db);
            if (error is not null) return Results.BadRequest(new { message = error });

            user.FullName = req.FullName.Trim();
            user.StudentNumber = req.StudentNumber.Trim();
            user.CardUid = NormalizeUid(req.CardUid);
            user.PersonalWifiPassword = req.PersonalWifiPassword;
            await db.SaveChangesAsync();
            return Results.Ok(new { ok = true });
        });

        // Öğrencinin web giriş şifresini belirle
        admin.MapPost("/users/{id:int}/password", async (int id, AdminPasswordDto req, AppDbContext db) =>
        {
            if ((req.Password ?? "").Length < 6)
                return Results.BadRequest(new { message = "Giriş şifresi en az 6 karakter olmalı." });
            var user = await db.Users.FindAsync(id);
            if (user is null) return Results.NotFound(new { message = "Kullanıcı bulunamadı." });

            user.PasswordHash = StudentEndpoints.HashPassword(req.Password!);
            await db.SaveChangesAsync();
            return Results.Ok(new { ok = true });
        });

        admin.MapDelete("/users/{id:int}", async (int id, AppDbContext db) =>
        {
            var user = await db.Users.FindAsync(id);
            if (user is null) return Results.NotFound(new { message = "Kullanıcı bulunamadı." });

            var hasActive = await db.Reservations.AnyAsync(r => r.UserId == id && (r.Status == "PENDING" || r.Status == "ACTIVE"));
            if (hasActive)
                return Results.Conflict(new { message = "Kullanıcının bekleyen/aktif randevusu var. Önce randevuyu iptal edin." });

            db.Users.Remove(user); // Geçmiş randevular cascade ile silinir
            await db.SaveChangesAsync();
            return Results.Ok(new { ok = true });
        });

        // Masaya takılmış ama hiçbir kullanıcıya ait olmayan kartlar (yeni kart kaydı için)
        admin.MapGet("/unknown-cards", async (AppDbContext db) =>
        {
            var knownUids = await db.Users.Select(u => u.CardUid.ToUpper()).ToListAsync();
            var desks = await db.Desks.Where(d => d.CardUid != null).ToListAsync();
            var unknown = desks
                .Where(d => !knownUids.Contains(d.CardUid!.ToUpperInvariant()))
                .Select(d => new { d.CardUid, d.DeskId, LastSeen = Utc(d.LastSeen) });
            return Results.Ok(unknown);
        });

        // ---------- Randevu Yönetimi ----------
        admin.MapGet("/reservations", async (string? status, string? deskId, AppDbContext db) =>
        {
            var q = db.Reservations.Include(r => r.User).AsQueryable();
            if (!string.IsNullOrWhiteSpace(status)) q = q.Where(r => r.Status == status);
            if (!string.IsNullOrWhiteSpace(deskId)) q = q.Where(r => r.DeskId == deskId);

            var items = await q.OrderByDescending(r => r.StartTime).Take(200).ToListAsync();
            return Results.Ok(items.Select(r => new
            {
                r.Id,
                r.DeskId,
                StudentName = r.User?.FullName ?? "",
                StudentNumber = r.User?.StudentNumber ?? "",
                StartTime = Utc(r.StartTime),
                EndTime = Utc(r.EndTime),
                r.Status
            }));
        });

        admin.MapPost("/reservations/{id:int}/cancel", async (int id, AppDbContext db) =>
        {
            var res = await db.Reservations.FindAsync(id);
            if (res is null) return Results.NotFound(new { message = "Randevu bulunamadı." });
            if (res.Status is not ("PENDING" or "ACTIVE"))
                return Results.BadRequest(new { message = "Sadece bekleyen veya aktif randevular iptal edilebilir." });

            res.Status = "CANCELLED";
            var desk = await db.Desks.FindAsync(res.DeskId);
            if (desk is not null && desk.Status == "RESERVED")
            {
                desk.Status = "AVAILABLE";
                desk.ReservedBy = null;
                desk.ReservationEnd = null;
            }
            await db.SaveChangesAsync();
            return Results.Ok(new { ok = true });
        });

        admin.MapPost("/reservations/{id:int}/extend", async (int id, AdminExtendDto req, AppDbContext db) =>
        {
            if (req.Minutes is < 5 or > 480)
                return Results.BadRequest(new { message = "Uzatma süresi 5-480 dakika arasında olmalı." });

            var res = await db.Reservations.FindAsync(id);
            if (res is null) return Results.NotFound(new { message = "Randevu bulunamadı." });
            if (res.Status is not ("PENDING" or "ACTIVE"))
                return Results.BadRequest(new { message = "Sadece bekleyen veya aktif randevular uzatılabilir." });

            var newEnd = res.EndTime.AddMinutes(req.Minutes);
            var conflict = await db.Reservations.AnyAsync(r =>
                r.Id != id && (r.DeskId == res.DeskId || r.UserId == res.UserId)
                && (r.Status == "PENDING" || r.Status == "ACTIVE")
                && r.StartTime < newEnd && r.EndTime > res.StartTime);
            if (conflict)
                return Results.Conflict(new { message = "Uzatılan süre başka bir randevuyla çakışıyor." });

            res.EndTime = newEnd;
            var desk = await db.Desks.FindAsync(res.DeskId);
            if (desk is not null && desk.ReservationEnd.HasValue) desk.ReservationEnd = newEnd;
            await db.SaveChangesAsync();
            return Results.Ok(new { ok = true, endTime = Utc(newEnd) });
        });

        // ---------- Masa Kontrolü ----------
        admin.MapGet("/desks", async (AppDbContext db) =>
        {
            var now = DateTime.UtcNow;
            var desks = await db.Desks.OrderBy(d => d.DeskId).ToListAsync();
            return Results.Ok(desks.Select(d => new
            {
                d.DeskId,
                d.DeskName,
                d.Status,
                d.IsClosed,
                IsOnline = (now - d.LastSeen).TotalSeconds <= 10,
                d.IsOccupied,
                d.IsBreak,
                d.AccessGranted,
                d.PendingLockCommand,
                d.CardUid,
                d.SessionCardUid,
                d.BreakRequested,
                d.ReservedBy,
                ReservationEnd = Utc(d.ReservationEnd),
                d.WifiSsid,
                d.WifiPassword,
                d.Temperature,
                d.DistanceCm,
                d.Motion,
                OccupiedSince = Utc(d.OccupiedSince),
                AbsentSince = Utc(d.AbsentSince),
                BreakStartedAt = Utc(d.BreakStartedAt),
                BreakEndsAt = Utc(d.BreakEndsAt),
                CardForgotten = d.CardUid != null && d.ReleasedCardUid == d.CardUid,
                LastSeen = Utc(d.LastSeen)
            }));
        });

        admin.MapPost("/desks/{deskId}/lock", async (string deskId, AdminLockDto req, AppDbContext db) =>
        {
            var desk = await db.Desks.FindAsync(deskId);
            if (desk is null) return Results.NotFound(new { message = "Masa bulunamadı." });

            // Cep yalnızca öğrenci molaya çıkıp kartını alınca kilitlenir; görevli yalnızca açabilir
            if (req.Lock)
                return Results.BadRequest(new { message = "Cep, öğrenci molaya çıkıp kartını alınca kendiliğinden kilitlenir." });

            if (desk.BreakStartedAt is not null)
            {
                desk.BreakReturning = true;
                desk.BreakReturnOpenedAt = DateTime.UtcNow;
            }
            desk.PendingLockCommand = desk.IsBreak ? false : null;
            await db.SaveChangesAsync();
            return Results.Ok(new { ok = true });
        });

        // Bakım/arıza: masayı kapat veya yeniden aç
        admin.MapPost("/desks/{deskId}/closed", async (string deskId, AdminClosedDto req, AppDbContext db) =>
        {
            var desk = await db.Desks.FindAsync(deskId);
            if (desk is null) return Results.NotFound(new { message = "Masa bulunamadı." });

            var now = DateTime.UtcNow;
            desk.IsClosed = req.Closed;
            if (req.Closed)
            {
                // Şu anki oturum biter, başlamış/yaklaşan randevu düşer; ileri tarihli randevular kalır
                var current = await db.Reservations
                    .Where(r => r.DeskId == deskId && (r.Status == "PENDING" || r.Status == "ACTIVE")
                                && r.StartTime <= now.AddMinutes(15) && r.EndTime > now)
                    .ToListAsync();
                foreach (var r in current) r.Status = r.Status == "ACTIVE" ? "COMPLETED" : "CANCELLED";

                if (desk.CardUid is not null && desk.CardUid == desk.SessionCardUid)
                    desk.ReleasedCardUid = desk.CardUid;
                desk.SessionCardUid = null;
                desk.AccessGranted = false;
                desk.WifiSsid = null;
                desk.WifiPassword = null;
                desk.ClearSessionTimers();
                desk.ReservedBy = null;
                desk.ReservationEnd = null;
                desk.IsOccupied = false;
                desk.Status = "CLOSED";
                desk.PendingLockCommand = desk.CardUid is null && !desk.IsBreak ? true : null;
            }
            else
            {
                desk.Status = "AVAILABLE";
                desk.PendingLockCommand = desk.IsBreak ? false : null;
            }
            await db.SaveChangesAsync();
            return Results.Ok(new { ok = true });
        });

        // Kilidi zorla aç ve masa durumunu sıfırla (bir sonraki telemetride cihaz durumu yeniden hesaplanır)
        admin.MapPost("/desks/{deskId}/reset", async (string deskId, AppDbContext db) =>
        {
            var desk = await db.Desks.FindAsync(deskId);
            if (desk is null) return Results.NotFound(new { message = "Masa bulunamadı." });

            desk.PendingLockCommand = desk.IsBreak ? false : null;
            desk.SessionCardUid = null;
            desk.AccessGranted = false;
            desk.WifiSsid = null;
            desk.WifiPassword = null;
            desk.ClearSessionTimers();
            desk.ReleasedCardUid = null;
            desk.ReservedBy = null;
            desk.ReservationEnd = null;
            desk.Status = desk.IsClosed ? "CLOSED" : desk.IsOccupied ? "OCCUPIED" : "AVAILABLE";
            await db.SaveChangesAsync();
            return Results.Ok(new { ok = true });
        });

        // Yanlış DESK_ID ile otomatik oluşmuş masaları temizlemek için
        admin.MapDelete("/desks/{deskId}", async (string deskId, AppDbContext db) =>
        {
            var desk = await db.Desks.FindAsync(deskId);
            if (desk is null) return Results.NotFound(new { message = "Masa bulunamadı." });

            var hasActive = await db.Reservations.AnyAsync(r => r.DeskId == deskId && (r.Status == "PENDING" || r.Status == "ACTIVE"));
            if (hasActive)
                return Results.Conflict(new { message = "Masanın bekleyen/aktif randevusu var." });

            db.TelemetryLogs.RemoveRange(db.TelemetryLogs.Where(l => l.DeskId == deskId));
            db.Desks.Remove(desk);
            await db.SaveChangesAsync();
            return Results.Ok(new { ok = true });
        });

        // ---------- Log & İstatistik ----------
        admin.MapGet("/desks/{deskId}/logs", async (string deskId, int? hours, AppDbContext db) =>
        {
            var since = DateTime.UtcNow.AddHours(-Math.Clamp(hours ?? 24, 1, 24 * 14));
            var logs = await db.TelemetryLogs
                .Where(l => l.DeskId == deskId && l.Timestamp >= since)
                .OrderBy(l => l.Timestamp)
                .ToListAsync();
            return Results.Ok(logs.Select(l => new { Timestamp = Utc(l.Timestamp), l.Temperature, l.IsOccupied }));
        });

        admin.MapGet("/stats", async (int? hours, AppDbContext db) =>
        {
            var now = DateTime.UtcNow;
            var h = Math.Clamp(hours ?? 24, 1, 24 * 14);
            var since = now.AddHours(-h);
            // Loglar arasında bundan uzun boşluk varsa masa çevrimdışıydı say, süreye katma
            var maxGap = TimeSpan.FromMinutes(5);

            var desks = await db.Desks.OrderBy(d => d.DeskId).ToListAsync();
            var logs = await db.TelemetryLogs.Where(l => l.Timestamp >= since).OrderBy(l => l.Timestamp).ToListAsync();

            var deskStats = desks.Select(d =>
            {
                var dl = logs.Where(l => l.DeskId == d.DeskId).ToList();
                double occupiedMin = 0, onlineMin = 0;
                for (int i = 0; i < dl.Count; i++)
                {
                    var end = i + 1 < dl.Count ? dl[i + 1].Timestamp : now;
                    var span = end - dl[i].Timestamp;
                    if (span > maxGap) span = i + 1 < dl.Count ? TimeSpan.Zero : TimeSpan.FromSeconds(Math.Min(span.TotalSeconds, 30));
                    onlineMin += span.TotalMinutes;
                    if (dl[i].IsOccupied) occupiedMin += span.TotalMinutes;
                }
                return new
                {
                    d.DeskId,
                    d.DeskName,
                    OnlineMinutes = Math.Round(onlineMin, 1),
                    OccupiedMinutes = Math.Round(occupiedMin, 1),
                    OccupancyRate = onlineMin > 0 ? Math.Round(occupiedMin / onlineMin * 100, 1) : 0,
                    AvgTemperature = dl.Count > 0 ? Math.Round(dl.Average(l => l.Temperature), 1) : (double?)null,
                    MinTemperature = dl.Count > 0 ? dl.Min(l => l.Temperature) : (double?)null,
                    MaxTemperature = dl.Count > 0 ? dl.Max(l => l.Temperature) : (double?)null
                };
            }).ToList();

            var resByStatus = await db.Reservations
                .GroupBy(r => r.Status)
                .Select(g => new { Status = g.Key, Count = g.Count() })
                .ToListAsync();

            return Results.Ok(new
            {
                Hours = h,
                UserCount = await db.Users.CountAsync(),
                Desks = deskStats,
                ReservationsByStatus = resByStatus
            });
        });
    }

    private static string NormalizeUid(string uid) => uid.Trim().Replace(" ", "").Replace(":", "").ToUpperInvariant();

    private static async Task<string?> ValidateUser(AdminUserDto req, int? existingId, AppDbContext db)
    {
        if (string.IsNullOrWhiteSpace(req.FullName)) return "Ad soyad boş olamaz.";
        if (string.IsNullOrWhiteSpace(req.StudentNumber)) return "Öğrenci numarası boş olamaz.";
        if (string.IsNullOrWhiteSpace(req.CardUid)) return "Kart UID boş olamaz.";

        var uid = NormalizeUid(req.CardUid);
        if (!System.Text.RegularExpressions.Regex.IsMatch(uid, "^[0-9A-F]{8,20}$"))
            return "Kart UID sadece hex karakter içermeli (örn. A3F9120B).";

        // ESP32 SoftAP WPA2 şifresi 8-63 karakter olmalı, aksi halde Wi-Fi açılmaz
        var pass = req.PersonalWifiPassword ?? "";
        if (pass.Length is < 8 or > 63) return "Wi-Fi şifresi 8-63 karakter olmalı (WPA2 kuralı).";

        var studentNo = req.StudentNumber.Trim();
        if (await db.Users.AnyAsync(u => u.StudentNumber == studentNo && u.Id != existingId))
            return "Bu öğrenci numarası başka bir kullanıcıda kayıtlı.";
        if (await db.Users.AnyAsync(u => u.CardUid.ToUpper() == uid && u.Id != existingId))
            return "Bu kart başka bir kullanıcıya atanmış.";

        return null;
    }
}

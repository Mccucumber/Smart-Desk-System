using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using AKÇALMASİS.Data;
using AKÇALMASİS.Models;
using AKÇALMASİS.Services;
using Microsoft.EntityFrameworkCore;

namespace AKÇALMASİS.Student;

public record StudentLoginDto(string StudentNumber, string Password);
public record StudentReservationDto(string DeskId, DateTime StartTime, DateTime EndTime);
public record StudentLockDto(bool Lock);

public static class StudentEndpoints
{
    private const string TokenHeader = "X-Student-Token";
    private static readonly TimeSpan TokenLifetime = TimeSpan.FromHours(12);

    // Bellek içi oturum: token -> öğrenci (sunucu yeniden başlarsa tekrar giriş gerekir)
    private static readonly ConcurrentDictionary<string, (int UserId, DateTime Expires)> Tokens = new();

    private static DateTime Utc(DateTime d) => DateTime.SpecifyKind(d, DateTimeKind.Utc);
    private static int CurrentUserId(HttpContext http) => (int)http.Items["StudentId"]!;

    public static void MapStudentEndpoints(this WebApplication app)
    {
        // ---------- Giriş / Çıkış ----------
        app.MapPost("/api/student/login", async (StudentLoginDto req, AppDbContext db, IConfiguration config) =>
        {
            var number = (req.StudentNumber ?? "").Trim().ToLowerInvariant();
            var user = await db.Users.FirstOrDefaultAsync(u => u.StudentNumber.ToLower() == number);
            if (user is null || !CheckPassword(user, req.Password ?? "", config))
                return Results.Json(new { message = "Öğrenci numarası veya şifre hatalı." }, statusCode: 401);

            var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            Tokens[token] = (user.Id, DateTime.UtcNow.Add(TokenLifetime));
            return Results.Ok(new { token, user.FullName });
        });

        var student = app.MapGroup("/api/student").AddEndpointFilter(async (ctx, next) =>
        {
            var http = ctx.HttpContext;
            var token = http.Request.Headers[TokenHeader].ToString();
            if (!Tokens.TryGetValue(token, out var session) || session.Expires < DateTime.UtcNow)
            {
                Tokens.TryRemove(token, out _);
                return Results.Json(new { message = "Oturum geçersiz, tekrar giriş yapın." }, statusCode: 401);
            }
            http.Items["StudentId"] = session.UserId;
            return await next(ctx);
        });

        student.MapPost("/logout", (HttpContext http) =>
        {
            Tokens.TryRemove(http.Request.Headers[TokenHeader].ToString(), out _);
            return Results.Ok(new { ok = true });
        });

        // ---------- Öğrencinin kendi bilgileri ----------
        student.MapGet("/me", async (HttpContext http, AppDbContext db, IConfiguration config) =>
        {
            var user = await db.Users.FindAsync(CurrentUserId(http));
            if (user is null) return Results.Json(new { message = "Kullanıcı bulunamadı." }, statusCode: 401);

            var reservations = await db.Reservations
                .Where(r => r.UserId == user.Id)
                .OrderByDescending(r => r.StartTime)
                .Take(20)
                .ToListAsync();

            // Wi-Fi bilgisi yalnızca kendi kartı masada ve onaylıyken döner
            var desk = await FindMyDesk(user, db);
            var rules = DeskRules.From(config);
            var uid = user.CardUid.ToUpperInvariant();
            var forgottenAt = await db.Desks.FirstOrDefaultAsync(d => d.CardUid == uid && d.ReleasedCardUid == uid);

            // Kısa kalkmalarda uyarma; sürenin dörtte biri dolunca kapanış saatini bildir
            DateTime? absentCloseAt = desk?.AbsentSince is { } since && rules.AbsentLimit is { } limit
                                      && DateTime.UtcNow - since >= limit / 4
                ? Utc(since + limit)
                : null;

            return Results.Ok(new
            {
                user.FullName,
                user.StudentNumber,
                ForgottenCardDesk = forgottenAt?.DeskName,
                // Kart takılmadan önce de mola hakkı gösterilebilsin
                rules.BreakMinutesPerHour,
                SingleBreakMinutes = rules.BreakLimit?.TotalMinutes,
                Session = desk is null ? null : new
                {
                    desk.DeskId,
                    desk.DeskName,
                    IsBreak = desk.BreakStartedAt != null,
                    desk.BreakRequested,
                    desk.BreakReturning,
                    ReturnOpenUntil = desk.BreakReturnOpenedAt is { } opened ? Utc(opened + rules.ReturnWindow) : (DateTime?)null,
                    BreakLimitMinutes = rules.NextBreak(desk.BreakLeftMinutes)?.TotalMinutes,
                    desk.BreakTotalMinutes,
                    desk.BreakLeftMinutes,
                    BreakEndsAt = desk.BreakEndsAt.HasValue ? Utc(desk.BreakEndsAt.Value) : (DateTime?)null,
                    AbsentCloseAt = absentCloseAt,
                    desk.WifiSsid,
                    desk.WifiPassword,
                    ReservationEnd = desk.ReservationEnd.HasValue ? Utc(desk.ReservationEnd.Value) : (DateTime?)null
                },
                Reservations = reservations.Select(r => new
                {
                    r.Id,
                    r.DeskId,
                    StartTime = Utc(r.StartTime),
                    EndTime = Utc(r.EndTime),
                    r.Status
                })
            });
        });

        student.MapPost("/reservations", async (StudentReservationDto req, HttpContext http, AppDbContext db, IConfiguration config) =>
        {
            var startUtc = req.StartTime.ToUniversalTime();
            var endUtc = req.EndTime.ToUniversalTime();

            if (endUtc <= startUtc)
                return Results.BadRequest(new { message = "Bitiş saati başlangıç saatinden büyük olmalıdır." });
            // Başlangıcı 15 dk'dan eski randevu arka plan servisi tarafından hemen iptal edilirdi
            if (startUtc.AddMinutes(15) <= DateTime.UtcNow)
                return Results.BadRequest(new { message = "Geçmiş bir saate randevu alınamaz." });
            var targetDesk = await db.Desks.FindAsync(req.DeskId);
            if (targetDesk is null)
                return Results.NotFound(new { message = "Masa bulunamadı." });
            if (targetDesk.IsClosed)
                return Results.Conflict(new { message = "Bu masa şu an kapalı." });

            var user = await db.Users.FindAsync(CurrentUserId(http));
            if (user is null) return Results.Json(new { message = "Kullanıcı bulunamadı." }, statusCode: 401);

            // Bir öğrenci aynı anda tek masada oturabilir
            var own = await db.Reservations.FirstOrDefaultAsync(r =>
                r.UserId == user.Id
                && (r.Status == "PENDING" || r.Status == "ACTIVE")
                && r.StartTime < endUtc
                && r.EndTime > startUtc);
            if (own is not null)
                return Results.Conflict(new { message = $"Bu saatlerde {own.DeskId} için randevunuz var. Aynı anda tek masa kullanabilirsiniz." });

            // Bir öğrenci masaları günlerce kapatamasın (biten ve iptal edilen randevular sayılmaz)
            var rules = DeskRules.From(config);
            if (rules.MaxDaysAhead > 0 && startUtc > DateTime.UtcNow.AddDays(rules.MaxDaysAhead))
                return Results.BadRequest(new { message = $"En fazla {rules.MaxDaysAhead} gün sonrasına randevu alınabilir." });

            var open = await db.Reservations
                .Where(r => r.UserId == user.Id && (r.Status == "PENDING" || r.Status == "ACTIVE"))
                .ToListAsync();
            if (rules.MaxOpenReservations > 0 && open.Count(r => r.Status == "PENDING") >= rules.MaxOpenReservations)
                return Results.Conflict(new { message = $"En fazla {rules.MaxOpenReservations} bekleyen randevunuz olabilir. Yenisi için birini iptal edin." });

            var startDay = startUtc.ToLocalTime().Date;
            var dayHours = open.Where(r => Utc(r.StartTime).ToLocalTime().Date == startDay).Sum(r => (r.EndTime - r.StartTime).TotalHours)
                           + (endUtc - startUtc).TotalHours;
            if (rules.MaxDailyHours > 0 && dayHours > rules.MaxDailyHours + 0.001)
                return Results.Conflict(new { message = $"Bir gün için en fazla {rules.MaxDailyHours:0.#} saat randevu alabilirsiniz." });

            var seatedAt = await FindMyDesk(user, db);
            if (seatedAt is not null && seatedAt.DeskId != req.DeskId && startUtc <= DateTime.UtcNow.AddMinutes(15))
                return Results.Conflict(new { message = $"Şu an {seatedAt.DeskId} masasında oturuyorsunuz. Masa değiştirmek için önce kartınızı alın." });

            var conflict = await db.Reservations.AnyAsync(r =>
                r.DeskId == req.DeskId
                && (r.Status == "PENDING" || r.Status == "ACTIVE")
                && r.StartTime < endUtc
                && r.EndTime > startUtc);
            if (conflict)
                return Results.Conflict(new { message = "Masa bu saatlerde dolu. Masa kartındaki dolu saatlere bakıp başka bir aralık seçin." });

            var reservation = new Reservation
            {
                DeskId = req.DeskId,
                UserId = user.Id,
                StartTime = startUtc,
                EndTime = endUtc,
                Status = "PENDING"
            };
            db.Reservations.Add(reservation);
            await db.SaveChangesAsync();
            return Results.Ok(new { ok = true, reservation.Id });
        });

        student.MapPost("/reservations/{id:int}/cancel", async (int id, HttpContext http, AppDbContext db) =>
        {
            var userId = CurrentUserId(http);
            var res = await db.Reservations.FirstOrDefaultAsync(r => r.Id == id && r.UserId == userId);
            if (res is null) return Results.NotFound(new { message = "Randevu bulunamadı." });
            if (res.Status != "PENDING")
                return Results.BadRequest(new { message = "Yalnızca bekleyen randevu iptal edilebilir." });

            res.Status = "CANCELLED";
            var now = DateTime.UtcNow;
            var desk = await db.Desks.FindAsync(res.DeskId);
            if (desk is not null && desk.Status == "RESERVED" && res.StartTime <= now.AddMinutes(15))
            {
                desk.Status = "AVAILABLE";
                desk.ReservedBy = null;
                desk.ReservationEnd = null;
            }
            await db.SaveChangesAsync();
            return Results.Ok(new { ok = true });
        });

        // Mola "Molaya çık" ile başlar; öğrenci kartını yanına alınca boş cep kilitlenir.
        // Dönüşte "Molayı bitir" cebi açar; kart geri takılınca mola biter.
        student.MapPost("/break", async (StudentLockDto req, HttpContext http, AppDbContext db, IConfiguration config) =>
        {
            var user = await db.Users.FindAsync(CurrentUserId(http));
            var desk = user is null ? null : await FindMyDesk(user, db);
            if (desk is null)
                return Results.BadRequest(new { message = "Mola için önce kartınızı masaya yerleştirin." });

            if (req.Lock)
            {
                if (desk.BreakStartedAt is not null)
                    return Results.BadRequest(new { message = "Zaten moladasınız." });
                if (desk.BreakLeftMinutes < 1)
                    return Results.BadRequest(new { message = "Mola hakkınız bitti." });
                var now = DateTime.UtcNow;
                desk.BreakRequested = true; // Kart henüz cepte
                desk.BreakStartedAt = now;
                // Görevli hakkı bitmiş birini molaya alsa bile masa hemen boşalmasın diye en az 1 dk
                desk.BreakEndsAt = now + DeskRules.From(config).NextBreak(desk.BreakLeftMinutes is { } left ? Math.Max(1, left) : null);
            }
            else if (desk.BreakStartedAt is not null && desk.BreakRequested)
            {
                // Kart cepten alınmadan mola bitti: geçen süre mola hakkından düşer
                var now = DateTime.UtcNow;
                var countedFrom = desk.BreakStartedAt > desk.BreakQuotaSince ? desk.BreakStartedAt : desk.BreakQuotaSince;
                desk.BreakUsedMinutes += (now - (countedFrom ?? now)).TotalMinutes;
                desk.BreakRequested = false;
                desk.BreakStartedAt = null;
                desk.BreakEndsAt = null;
            }
            else if (desk.BreakStartedAt is not null)
            {
                desk.BreakReturning = true; // Cep açılır, kart takılınca mola biter
                desk.BreakReturnOpenedAt = DateTime.UtcNow;
            }

            await db.SaveChangesAsync();
            return Results.Ok(new { ok = true });
        });

        student.MapPost("/end-session", EndSession);
    }

    // Öğrenci oturumu web'den bitirir: randevu tamamlanır, masa hemen boşalır. Kart cepte kaldıysa
    // çıkarılıp yeniden takılana kadar yetki almaz; moladaysa cep kilidi açılır.
    private static async Task<IResult> EndSession(HttpContext http, AppDbContext db)
    {
        var user = await db.Users.FindAsync(CurrentUserId(http));
        var desk = user is null ? null : await FindMyDesk(user, db);
        if (desk is null)
            return Results.BadRequest(new { message = "Açık oturumunuz yok." });

        var active = await db.Reservations
            .Where(r => r.UserId == user!.Id && r.DeskId == desk.DeskId && r.Status == "ACTIVE")
            .ToListAsync();
        foreach (var r in active) r.Status = "COMPLETED";

        desk.ReleasedCardUid = desk.CardUid == desk.SessionCardUid ? desk.CardUid : null;
        desk.SessionCardUid = null;
        desk.PendingLockCommand = desk.IsBreak ? false : null; // Moladaysa cep hemen açılır
        desk.AccessGranted = false;
        desk.ReservedBy = null;
        desk.ReservationEnd = null;
        desk.WifiSsid = null;
        desk.WifiPassword = null;
        desk.ClearSessionTimers();
        desk.IsOccupied = false;
        desk.OccupiedSince = null;
        desk.Status = "AVAILABLE"; // Sıradaki randevu varsa sonraki telemetride RESERVED olur
        await db.SaveChangesAsync();
        return Results.Ok(new { ok = true });
    }

    private static async Task<Desk?> FindMyDesk(User user, AppDbContext db)
    {
        var uid = user.CardUid.ToUpperInvariant();
        return await db.Desks.FirstOrDefaultAsync(d => d.SessionCardUid == uid);
    }

    // ---------- Şifre ----------
    public static string HashPassword(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, 100_000, HashAlgorithmName.SHA256, 32);
        return Convert.ToHexString(salt) + ":" + Convert.ToHexString(hash);
    }

    private static bool CheckPassword(User user, string password, IConfiguration config)
    {
        if (user.PasswordHash is null)
        {
            // Yönetici henüz şifre belirlemediyse ortak başlangıç şifresi geçerli
            var initial = config["Student:DefaultPassword"] ?? "";
            return initial.Length > 0 &&
                   CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(password), Encoding.UTF8.GetBytes(initial));
        }

        var parts = user.PasswordHash.Split(':');
        var expected = Convert.FromHexString(parts[1]);
        var actual = Rfc2898DeriveBytes.Pbkdf2(password, Convert.FromHexString(parts[0]), 100_000, HashAlgorithmName.SHA256, 32);
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }
}

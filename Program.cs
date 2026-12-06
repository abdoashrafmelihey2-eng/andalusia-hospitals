using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.FileProviders;
using Microsoft.IdentityModel.Tokens;

var builder = WebApplication.CreateBuilder(args);
builder.Logging.ClearProviders();
builder.Logging.AddSimpleConsole(options =>
{
    options.SingleLine = true;
    options.TimestampFormat = "HH:mm:ss ";
});
var config = builder.Configuration;
var connection = config.GetConnectionString("Default") ?? "Data Source=andalusia.db;Cache=Shared;Default Timeout=15";
var databaseProvider = config["Database:Provider"]?.Trim().ToLowerInvariant();
builder.Services.AddDbContextPool<HospitalDb>(o =>
{
    if (databaseProvider == "postgresql" || connection.Contains("Host=", StringComparison.OrdinalIgnoreCase))
        o.UseNpgsql(connection, postgres => postgres.EnableRetryOnFailure(5, TimeSpan.FromSeconds(10), null));
    else
        o.UseSqlite(connection);
});
builder.Services.AddResponseCompression();
builder.Services.AddRequestTimeouts(options => options.DefaultPolicy = new Microsoft.AspNetCore.Http.Timeouts.RequestTimeoutPolicy
{
    Timeout = TimeSpan.FromSeconds(15)
});
builder.Services.Configure<NotificationOptions>(config.GetSection("Notifications"));
builder.Services.AddSingleton<IAdminNotificationSender, SmtpAdminNotificationSender>();
builder.Services.AddHostedService<EmailDeliveryWorker>();
var jwtKey = config["Jwt:Key"] ?? throw new InvalidOperationException("Jwt:Key is required");
if (Encoding.UTF8.GetByteCount(jwtKey) < 32) throw new InvalidOperationException("Jwt:Key must be at least 32 bytes");

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(o =>
{
    o.TokenValidationParameters = new TokenValidationParameters
    {
        ValidateIssuer = true, ValidateAudience = true, ValidateLifetime = true, ValidateIssuerSigningKey = true,
        ClockSkew = TimeSpan.FromSeconds(30), ValidIssuer = "AndalusiaHospitals", ValidAudience = "AndalusiaWeb",
        IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtKey))
    };
});
builder.Services.AddAuthorization(o => o.AddPolicy("AdminOnly", p => p.RequireAuthenticatedUser().RequireRole("Admin")));
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    o.AddPolicy("public", c => RateLimitPartition.GetFixedWindowLimiter(c.Connection.RemoteIpAddress?.ToString() ?? "unknown", _ => new FixedWindowRateLimiterOptions { PermitLimit = 180, Window = TimeSpan.FromMinutes(1), QueueLimit = 0, AutoReplenishment = true }));
    o.AddPolicy("booking", c => RateLimitPartition.GetFixedWindowLimiter(c.Connection.RemoteIpAddress?.ToString() ?? "unknown", _ => new FixedWindowRateLimiterOptions { PermitLimit = 120, Window = TimeSpan.FromMinutes(1), QueueLimit = 0, AutoReplenishment = true }));
    o.AddPolicy("login", c => RateLimitPartition.GetFixedWindowLimiter(c.Connection.RemoteIpAddress?.ToString() ?? "unknown", _ => new FixedWindowRateLimiterOptions { PermitLimit = 5, Window = TimeSpan.FromMinutes(1), QueueLimit = 0, AutoReplenishment = true }));
    o.AddPolicy("patient-request", c => RateLimitPartition.GetFixedWindowLimiter(c.Connection.RemoteIpAddress?.ToString() ?? "unknown", _ => new FixedWindowRateLimiterOptions { PermitLimit = 12, Window = TimeSpan.FromMinutes(1), QueueLimit = 0, AutoReplenishment = true }));
});
builder.Services.AddCors(o => o.AddPolicy("frontend", p => p
    .WithOrigins(config.GetSection("Cors:Origins").Get<string[]>() ?? new[] { "http://localhost:5500", "http://127.0.0.1:5500" })
    .AllowAnyHeader().AllowAnyMethod()));
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

var app = builder.Build();
// The container copies the published web interface here. Keeping it outside
// the application binaries lets the same API serve the site and its API.
var frontendPath = "/frontend";
app.UseExceptionHandler(handler => handler.Run(async context =>
{
    context.Response.StatusCode = StatusCodes.Status500InternalServerError;
    context.Response.ContentType = "application/json; charset=utf-8";
    await context.Response.WriteAsJsonAsync(new { message = "حدث خطأ داخلي. حاول مرة أخرى لاحقًا." });
}));
app.UseHsts();
app.UseResponseCompression();
app.UseCors("frontend");
app.UseRateLimiter();
app.UseRequestTimeouts();
app.UseAuthentication();
app.UseAuthorization();
if (app.Environment.IsDevelopment()) { app.UseSwagger(); app.UseSwaggerUI(); }
if (Directory.Exists(frontendPath))
{
    var frontendFiles = new PhysicalFileProvider(frontendPath);
    app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = frontendFiles });
    app.UseStaticFiles(new StaticFileOptions { FileProvider = frontendFiles });
}

// Bootstrap is idempotent for a fresh SQLite database. Schema upgrades must use migrations.
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<HospitalDb>();
    db.Database.EnsureCreated();
    if (db.Database.IsSqlite())
    {
        await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;");
        await db.Database.ExecuteSqlRawAsync("PRAGMA busy_timeout=15000;");
        // Lightweight development upgrade for databases created before patient
        // confirmations were introduced. Production PostgreSQL deployments
        // should apply the matching EF migration as part of their release.
        await AddSqliteColumnIfMissingAsync(db, "Bookings", "Email", "TEXT NULL");
        await AddSqliteColumnIfMissingAsync(db, "EmailNotifications", "Channel", "TEXT NOT NULL DEFAULT 'Email'");
        await AddSqliteColumnIfMissingAsync(db, "EmailNotifications", "Recipient", "TEXT NULL");
    }
    else if (db.Database.IsNpgsql())
    {
        // Keeps an existing PostgreSQL deployment compatible with the new
        // confirmation channels until formal EF migrations are introduced.
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE \"Bookings\" ADD COLUMN IF NOT EXISTS \"Email\" text NULL;");
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE \"EmailNotifications\" ADD COLUMN IF NOT EXISTS \"Channel\" text NOT NULL DEFAULT 'Email';");
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE \"EmailNotifications\" ADD COLUMN IF NOT EXISTS \"Recipient\" text NULL;");
    }
    if (!await db.Specialties.AnyAsync())
    {
        db.Specialties.AddRange(
            new Specialty { Name = "القلب والأوعية الدموية", Description = "رعاية وتشخيص أمراض القلب", Icon = "♡" },
            new Specialty { Name = "طب الأطفال", Description = "رعاية صحية لصغارنا", Icon = "♧" },
            new Specialty { Name = "العظام", Description = "العظام والمفاصل", Icon = "⌁" },
            new Specialty { Name = "النساء والتوليد", Description = "رعاية متخصصة للمرأة", Icon = "✿" },
            new Specialty { Name = "الجلدية", Description = "صحة الجلد والشعر", Icon = "✧" },
            new Specialty { Name = "طب وجراحة العيون", Description = "رعاية لصحة الإبصار", Icon = "◎" },
            new Specialty { Name = "الأمراض الباطنة", Description = "تشخيص ومتابعة الحالات", Icon = "✚" },
            new Specialty { Name = "طب الأسنان", Description = "صحة الفم والأسنان", Icon = "✦" },
            new Specialty { Name = "الأنف والأذن والحنجرة", Description = "رعاية الأنف والأذن والحنجرة", Icon = "◉" },
            new Specialty { Name = "المخ والأعصاب", Description = "رعاية الجهاز العصبي", Icon = "⌘" },
            new Specialty { Name = "المسالك البولية", Description = "صحة الجهاز البولي", Icon = "⌁" },
            new Specialty { Name = "العلاج الطبيعي", Description = "التأهيل واستعادة الحركة", Icon = "↗" });
    }
    if (!await db.Branches.AnyAsync())
        db.Branches.AddRange(new Branch { Name = "فرع المعادي" }, new Branch { Name = "فرع سموحة" }, new Branch { Name = "فرع رشدي" }, new Branch { Name = "فرع الشلالات" });
    await db.SaveChangesAsync();
    if (!await db.Doctors.AnyAsync())
    {
        db.Doctors.AddRange(
            new Doctor { Id = "D1001", Name = "د. أحمد محمود", Email = "ahmed.demo@example.com", Specialty = "القلب والأوعية الدموية", Branch = "فرع المعادي", Title = "استشاري القلب والأوعية الدموية", Phone = "01000000001", Fee = 450, Duration = 30, Start = "09:00", End = "14:00", Days = "0,1,2,3,4", Active = true },
            new Doctor { Id = "D1002", Name = "د. منى إبراهيم", Email = "mona.demo@example.com", Specialty = "طب الأطفال", Branch = "فرع سموحة", Title = "أخصائي طب الأطفال", Phone = "01000000002", Fee = 350, Duration = 20, Start = "10:00", End = "16:00", Days = "0,1,2,4,5", Active = true },
            new Doctor { Id = "D1003", Name = "د. محمد سامي", Email = "mohamed.demo@example.com", Specialty = "العظام", Branch = "فرع رشدي", Title = "استشاري جراحة العظام", Phone = "01000000003", Fee = 500, Duration = 30, Start = "12:00", End = "18:00", Days = "1,2,3,4,5", Active = true });
        await db.SaveChangesAsync();
    }
    var email = config["Admin:Email"]?.Trim().ToLowerInvariant();
    var password = config["Admin:Password"];
    if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(password) || password.Length < 12)
        throw new InvalidOperationException("Configure Admin:Email and a 12+ character Admin:Password before first run.");
    if (!await db.Users.AnyAsync(u => u.Email == email))
    {
        db.Users.Add(new User { Email = email, FullName = "مدير النظام", PasswordHash = BCrypt.Net.BCrypt.HashPassword(password), Role = "Admin" });
        await db.SaveChangesAsync();
    }
}

app.MapGet("/api/health", async (HospitalDb db) =>
{
    var databaseOk = await db.Database.CanConnectAsync();
    return Results.Json(new { status = databaseOk ? "ok" : "unavailable", database = databaseOk ? "ok" : "unavailable" }, statusCode: databaseOk ? 200 : 503);
});
app.MapPost("/api/auth/login", async (LoginDto dto, HospitalDb db) =>
{
    var normalizedEmail = dto.Email?.Trim().ToLowerInvariant();
    if (string.IsNullOrWhiteSpace(normalizedEmail) || string.IsNullOrWhiteSpace(dto.Password) || dto.Password.Length > 200)
        return Results.BadRequest(new { message = "أدخل البريد وكلمة المرور" });
    var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(x => x.Email == normalizedEmail && x.Active);
    if (user is null || !BCrypt.Net.BCrypt.Verify(dto.Password, user.PasswordHash)) return Results.Unauthorized();
    var claims = new[] { new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()), new Claim(ClaimTypes.Name, user.FullName), new Claim(ClaimTypes.Role, user.Role), new Claim(ClaimTypes.Email, user.Email) };
    var token = new JwtSecurityToken("AndalusiaHospitals", "AndalusiaWeb", claims, expires: DateTime.UtcNow.AddMinutes(20),
        signingCredentials: new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtKey)), SecurityAlgorithms.HmacSha256));
    return Results.Ok(new { token = new JwtSecurityTokenHandler().WriteToken(token), user = new { user.FullName, user.Email, user.Role } });
}).RequireRateLimiting("login");

app.MapGet("/api/specialties", async (HospitalDb db) => Results.Ok(await db.Specialties.AsNoTracking().Where(x => x.Active).OrderBy(x => x.Name).Select(x => new { x.Id, x.Name, desc = x.Description, x.Icon }).ToListAsync())).RequireRateLimiting("public");
app.MapGet("/api/branches", async (HospitalDb db) => Results.Ok(await db.Branches.AsNoTracking().Where(x => x.Active).OrderBy(x => x.Name).Select(x => x.Name).ToListAsync())).RequireRateLimiting("public");
app.MapGet("/api/doctors", async (HospitalDb db) => Results.Ok((await db.Doctors.AsNoTracking().Where(x => x.Active).OrderBy(x => x.Name).ToListAsync()).Select(DoctorView))).RequireRateLimiting("public");
app.MapGet("/api/site-info", () => Results.Ok(new
{
    hospitalName = config["Hospital:Name"] ?? "مستشفيات الأندلسية",
    hotline = config["Hospital:Hotline"] ?? "",
    emergencyPhone = config["Hospital:EmergencyPhone"] ?? config["Hospital:Hotline"] ?? ""
})).RequireRateLimiting("public");
app.MapGet("/api/doctors/{id}/availability", async (string id, string date, HospitalDb db) =>
{
    if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", out var requestedDate))
        return Results.BadRequest(new { message = "تاريخ الموعد غير صحيح" });
    var egyptZone = TimeZoneInfo.FindSystemTimeZoneById(OperatingSystem.IsWindows() ? "Egypt Standard Time" : "Africa/Cairo");
    var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, egyptZone));
    if (requestedDate < today || requestedDate > today.AddMonths(3))
        return Results.BadRequest(new { message = "اختر موعدًا خلال الأشهر الثلاثة القادمة" });
    var doctor = await db.Doctors.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id && x.Active);
    if (doctor is null) return Results.NotFound(new { message = "الطبيب غير متاح للحجز" });
    var bookedTimes = await db.Bookings.AsNoTracking()
        .Where(x => x.DoctorId == id && x.Date == requestedDate && x.Status != "Cancelled" && x.Status != "Rejected")
        .OrderBy(x => x.Time)
        .Select(x => x.Time)
        .ToListAsync();
    return Results.Ok(new { date = requestedDate.ToString("yyyy-MM-dd"), bookedTimes });
}).RequireRateLimiting("public");

app.MapPost("/api/bookings", async (CreateBookingDto dto, HospitalDb db) =>
{
    if (string.IsNullOrWhiteSpace(dto.PatientName) || dto.PatientName.Trim().Length is < 3 or > 120 ||
        string.IsNullOrWhiteSpace(dto.Phone) || !Regex.IsMatch(dto.Phone.Trim(), @"^01[0125][0-9]{8}$") ||
        (!string.IsNullOrWhiteSpace(dto.Email) && (!Regex.IsMatch(dto.Email.Trim(), @"^[^\s@]+@[^\s@]+\.[^\s@]+$") || dto.Email.Trim().Length > 160)) ||
        string.IsNullOrWhiteSpace(dto.DoctorId) || dto.DoctorId.Length > 64 || dto.Notes?.Length > 500 ||
        !DateOnly.TryParseExact(dto.Date, "yyyy-MM-dd", out var date) || !TimeOnly.TryParseExact(dto.Time, "HH:mm", out var time))
        return Results.BadRequest(new { message = "يرجى مراجعة الاسم والهاتف والطبيب والتاريخ والوقت" });
    var egyptZone = TimeZoneInfo.FindSystemTimeZoneById(OperatingSystem.IsWindows() ? "Egypt Standard Time" : "Africa/Cairo");
    var egyptNow = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, egyptZone);
    var today = DateOnly.FromDateTime(egyptNow);
    if (date < today || date > today.AddMonths(3) || (date == today && time <= TimeOnly.FromDateTime(egyptNow)))
        return Results.BadRequest(new { message = "تاريخ ووقت الحجز يجب أن يكونا في المستقبل وخلال الأشهر الثلاثة القادمة" });
    var doctor = await db.Doctors.AsNoTracking().SingleOrDefaultAsync(d => d.Id == dto.DoctorId && d.Active);
    if (doctor is null) return Results.BadRequest(new { message = "الطبيب غير متاح للحجز" });
    if (!doctor.Days.Split(',', StringSplitOptions.RemoveEmptyEntries).Contains(((int)date.DayOfWeek).ToString()) ||
        !TimeOnly.TryParse(doctor.Start, out var start) || !TimeOnly.TryParse(doctor.End, out var end) || time < start || time.AddMinutes(doctor.Duration) > end ||
        (time.ToTimeSpan().TotalMinutes - start.ToTimeSpan().TotalMinutes) % doctor.Duration != 0)
        return Results.BadRequest(new { message = "الموعد المختار خارج جدول الطبيب" });
    var branch = await db.Branches.AnyAsync(x => x.Active && x.Name == doctor.Branch);
    var specialty = await db.Specialties.AnyAsync(x => x.Active && x.Name == doctor.Specialty);
    if (!branch || !specialty) return Results.BadRequest(new { message = "بيانات الطبيب غير مكتملة" });
    var code = "AND-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(8));
    var slotKey = $"{doctor.Id}|{date:yyyy-MM-dd}|{time:HH:mm}";
    var item = new Booking { Code = code, SlotKey = slotKey, PatientName = dto.PatientName.Trim(), Phone = dto.Phone.Trim(), Email = string.IsNullOrWhiteSpace(dto.Email) ? null : dto.Email.Trim().ToLowerInvariant(), Branch = doctor.Branch, Specialty = doctor.Specialty, DoctorId = doctor.Id, DoctorName = doctor.Name, Date = date, Time = time.ToString("HH:mm"), Fee = doctor.Fee, Notes = dto.Notes?.Trim(), Status = "Pending", CreatedAt = DateTime.UtcNow };
    db.Bookings.Add(item);
    var appointmentDetails = $"رقم الحجز: {code}\nالمريض: {item.PatientName}\nالهاتف: {item.Phone}\nالطبيب: {item.DoctorName}\nالفرع: {item.Branch}\nالموعد: {item.Date:yyyy-MM-dd} {item.Time}\nملاحظات: {item.Notes ?? "—"}";
    db.EmailNotifications.Add(CreateNotification("Booking", code, "طلب حجز جديد", appointmentDetails));
    var confirmation = $"مرحبًا {item.PatientName}، تم استلام طلب حجزك في مستشفيات الأندلسية.\n{appointmentDetails}\nالحالة: قيد المراجعة.";
    if (!string.IsNullOrWhiteSpace(item.Email))
        db.EmailNotifications.Add(CreateNotification("PatientBookingConfirmation", code, "تأكيد استلام طلب الحجز", confirmation, "Email", item.Email));
    db.EmailNotifications.Add(CreateNotification("PatientBookingConfirmation", code, "تأكيد طلب الحجز", confirmation, "SMS", item.Phone));
    db.EmailNotifications.Add(CreateNotification("PatientBookingConfirmation", code, "تأكيد طلب الحجز", confirmation, "WhatsApp", item.Phone));
    try { await db.SaveChangesAsync(); }
    catch (DbUpdateException)
    {
        if (await db.Bookings.AsNoTracking().AnyAsync(x => x.SlotKey == slotKey))
            return Results.Conflict(new { message = "هذا الموعد تم حجزه بالفعل، اختر موعدًا آخر" });
        return Results.Problem("تعذر إنشاء رقم حجز فريد. أعد المحاولة.", statusCode: 503);
    }
    return Results.Created($"/api/bookings/{item.Code}", BookingView(item));
}).RequireRateLimiting("booking");

app.MapGet("/api/bookings/lookup", async (string code, string phone, HospitalDb db) =>
{
    if (code.Length > 32 || phone.Length > 20) return Results.BadRequest(new { message = "بيانات الاستعلام غير صحيحة" });
    var item = await db.Bookings.AsNoTracking().SingleOrDefaultAsync(b => b.Code == code.Trim().ToUpperInvariant() && b.Phone == phone.Trim());
    return item is null ? Results.NotFound(new { message = "لم نعثر على حجز مطابق" }) : Results.Ok(BookingView(item));
}).RequireRateLimiting("public");
app.MapGet("/api/bookings", async (HospitalDb db) => Results.Ok((await db.Bookings.AsNoTracking().OrderByDescending(x => x.CreatedAt).Take(1000).ToListAsync()).Select(BookingView))).RequireAuthorization("AdminOnly");
app.MapPost("/api/bookings/{code}/cancel", async (string code, CancelDto dto, HospitalDb db) =>
{
    if (string.IsNullOrWhiteSpace(dto.Phone) || !Regex.IsMatch(dto.Phone.Trim(), @"^01[0125][0-9]{8}$")) return Results.BadRequest(new { message = "أدخل رقم الهاتف المرتبط بالحجز" });
    var item = await db.Bookings.SingleOrDefaultAsync(x => x.Code == code && x.Phone == dto.Phone.Trim());
    if (item is null) return Results.NotFound(new { message = "الحجز غير موجود" });
    if (item.Status is "Cancelled" or "Completed" or "Rejected") return Results.BadRequest(new { message = "لا يمكن إلغاء هذا الحجز" });
    item.Status = "CancellationRequested";
    db.EmailNotifications.Add(CreateNotification("Cancellation", item.Code, "طلب إلغاء حجز", $"رقم الحجز: {item.Code}\nالمريض: {item.PatientName}\nالهاتف: {item.Phone}\nالطبيب: {item.DoctorName}\nالموعد: {item.Date:yyyy-MM-dd} {item.Time}"));
    await db.SaveChangesAsync();
    return Results.Ok(BookingView(item));
}).RequireRateLimiting("public");
app.MapPost("/api/requests", async (CreatePatientRequestDto dto, HospitalDb db) =>
{
    var type = dto.Type?.Trim();
    var name = dto.PatientName?.Trim();
    var phone = dto.Phone?.Trim();
    var email = dto.Email?.Trim().ToLowerInvariant();
    var subject = dto.Subject?.Trim();
    var message = dto.Message?.Trim();
    if (type is not ("Consultation" or "Inquiry") || string.IsNullOrWhiteSpace(name) || name.Length is < 3 or > 120 ||
        string.IsNullOrWhiteSpace(phone) || !Regex.IsMatch(phone, @"^01[0125][0-9]{8}$") ||
        (!string.IsNullOrWhiteSpace(email) && (!Regex.IsMatch(email, @"^[^\s@]+@[^\s@]+\.[^\s@]+$") || email.Length > 160)) ||
        !string.IsNullOrWhiteSpace(subject) && subject.Length > 160 || string.IsNullOrWhiteSpace(message) || message.Length is < 10 or > 3000 ||
        dto.Branch?.Length > 100 || dto.Specialty?.Length > 100)
        return Results.BadRequest(new { message = "يرجى مراجعة بيانات الطلب والرسالة" });

    var code = "REQ-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(8));
    var item = new PatientRequest
    {
        Code = code,
        Type = type,
        PatientName = name,
        Phone = phone,
        Email = email,
        Branch = dto.Branch?.Trim(),
        Specialty = dto.Specialty?.Trim(),
        Subject = subject,
        Message = message,
        Status = "New",
        CreatedAt = DateTime.UtcNow
    };
    db.PatientRequests.Add(item);
    var typeName = type == "Consultation" ? "استشارة طبية" : "استفسار";
    db.EmailNotifications.Add(CreateNotification("PatientRequest", code, $"{typeName} جديد", $"رقم الطلب: {code}\nالنوع: {typeName}\nالاسم: {name}\nالهاتف: {phone}\nالبريد: {email ?? "—"}\nالفرع: {item.Branch ?? "—"}\nالتخصص: {item.Specialty ?? "—"}\nالموضوع: {subject ?? "—"}\nالرسالة:\n{message}"));
    await db.SaveChangesAsync();
    return Results.Accepted($"/api/requests/{code}", new { code, status = item.Status, message = "تم استلام طلبك وسيقوم فريق المستشفى بمراجعته" });
}).RequireRateLimiting("patient-request");
app.MapPatch("/api/bookings/{code}/status", async (string code, StatusDto dto, HospitalDb db) =>
{
    var item = await db.Bookings.SingleOrDefaultAsync(x => x.Code == code);
    if (item is null) return Results.NotFound(new { message = "الحجز غير موجود" });
    var allowed = new[] { "Pending", "Confirmed", "CancellationRequested", "Cancelled", "Completed", "Rejected" };
    if (!allowed.Contains(dto.Status)) return Results.BadRequest(new { message = "حالة الحجز غير صحيحة" });
    item.Status = dto.Status;
    item.SlotKey = dto.Status is "Cancelled" or "Rejected" ? null : $"{item.DoctorId}|{item.Date:yyyy-MM-dd}|{item.Time}";
    try { await db.SaveChangesAsync(); }
    catch (DbUpdateException)
    {
        if (await db.Bookings.AsNoTracking().AnyAsync(x => x.SlotKey == item.SlotKey && x.Id != item.Id))
            return Results.Conflict(new { message = "لا يمكن إعادة تفعيل الحجز؛ الموعد أصبح محجوزًا بالفعل" });
        return Results.Problem("قاعدة البيانات مشغولة مؤقتًا. أعد المحاولة بعد لحظات.", statusCode: 503);
    }
    return Results.Ok(BookingView(item));
}).RequireAuthorization("AdminOnly");

app.MapGet("/api/admin/summary", async (HospitalDb db) => new
{
    bookings = await db.Bookings.CountAsync(), pending = await db.Bookings.CountAsync(x => x.Status == "Pending" || x.Status == "CancellationRequested"),
    doctors = await db.Doctors.CountAsync(), patients = await db.Bookings.Select(x => x.Phone).Distinct().CountAsync(),
    newRequests = await db.PatientRequests.CountAsync(x => x.Status == "New" || x.Status == "InProgress")
}).RequireAuthorization("AdminOnly");
app.MapGet("/api/admin/requests", async (HospitalDb db) =>
    Results.Ok((await db.PatientRequests.AsNoTracking().OrderByDescending(x => x.CreatedAt).Take(500).ToListAsync()).Select(PatientRequestView)))
    .RequireAuthorization("AdminOnly");
app.MapPatch("/api/admin/requests/{code}/status", async (string code, RequestStatusDto dto, HospitalDb db) =>
{
    var allowed = new[] { "New", "InProgress", "Closed" };
    if (!allowed.Contains(dto.Status)) return Results.BadRequest(new { message = "حالة الطلب غير صحيحة" });
    var item = await db.PatientRequests.SingleOrDefaultAsync(x => x.Code == code.Trim().ToUpperInvariant());
    if (item is null) return Results.NotFound(new { message = "الطلب غير موجود" });
    item.Status = dto.Status;
    await db.SaveChangesAsync();
    return Results.Ok(PatientRequestView(item));
}).RequireAuthorization("AdminOnly");
app.MapGet("/api/admin/notifications", async (string? reference, HospitalDb db) =>
{
    IQueryable<EmailNotification> query = db.EmailNotifications.AsNoTracking().OrderByDescending(x => x.CreatedAt);
    if (!string.IsNullOrWhiteSpace(reference)) query = query.Where(x => x.ReferenceCode == reference.Trim().ToUpperInvariant());
    return Results.Ok((await query.Take(500).ToListAsync()).Select(NotificationView));
}).RequireAuthorization("AdminOnly");
app.MapPost("/api/admin/doctors", async (DoctorWriteDto dto, HospitalDb db) =>
{
    if (string.IsNullOrWhiteSpace(dto.Name) || dto.Name.Trim().Length > 120 || !Regex.IsMatch(dto.Email ?? "", @"^[^\s@]+@[^\s@]+\.[^\s@]+$") || dto.Fee < 0 || dto.Fee > 100000 || dto.Duration is not (15 or 20 or 30 or 45 or 60) || !TimeOnly.TryParse(dto.Start, out var start) || !TimeOnly.TryParse(dto.End, out var end) || start >= end || dto.Days is null || dto.Days.Length == 0 || dto.Days.Any(x => x < 0 || x > 6))
        return Results.BadRequest(new { message = "بيانات الطبيب أو جدول العمل غير صحيحة" });
    if (!await db.Specialties.AnyAsync(x => x.Active && x.Name == dto.Specialty) || !await db.Branches.AnyAsync(x => x.Active && x.Name == dto.Branch))
        return Results.BadRequest(new { message = "اختر تخصصًا وفرعًا موجودين ونشطين" });
    var email = dto.Email!.Trim().ToLowerInvariant();
    if (await db.Doctors.AnyAsync(x => x.Email == email)) return Results.Conflict(new { message = "البريد الإلكتروني مستخدم بالفعل" });
    var doctor = new Doctor { Id = "D" + Guid.NewGuid().ToString("N")[..10].ToUpperInvariant(), Name = dto.Name.Trim(), Email = email, Specialty = dto.Specialty, Branch = dto.Branch, Title = dto.Title?.Trim() ?? "", Phone = dto.Phone?.Trim() ?? "", Fee = dto.Fee, Duration = dto.Duration, Start = dto.Start, End = dto.End, Days = string.Join(",", dto.Days.Distinct().Order()), Active = true };
    db.Doctors.Add(doctor);
    await db.SaveChangesAsync();
    return Results.Created($"/api/doctors/{doctor.Id}", DoctorView(doctor));
}).RequireAuthorization("AdminOnly");
app.MapPatch("/api/admin/doctors/{id}/active", async (string id, ActiveDto dto, HospitalDb db) =>
{
    var doctor = await db.Doctors.SingleOrDefaultAsync(x => x.Id == id);
    if (doctor is null) return Results.NotFound();
    doctor.Active = dto.Active; await db.SaveChangesAsync(); return Results.Ok(DoctorView(doctor));
}).RequireAuthorization("AdminOnly");
app.MapDelete("/api/admin/doctors/{id}", async (string id, HospitalDb db) =>
{
    var doctor = await db.Doctors.SingleOrDefaultAsync(x => x.Id == id);
    if (doctor is null) return Results.NotFound();
    if (await db.Bookings.AnyAsync(x => x.DoctorId == id)) return Results.Conflict(new { message = "لا يمكن حذف طبيب لديه حجوزات سابقة؛ أوقف نشره بدلًا من ذلك" });
    db.Doctors.Remove(doctor); await db.SaveChangesAsync(); return Results.NoContent();
}).RequireAuthorization("AdminOnly");
app.MapPost("/api/admin/specialties", async (SpecialtyWriteDto dto, HospitalDb db) =>
{
    var name = dto.Name?.Trim(); if (string.IsNullOrWhiteSpace(name) || name.Length > 100) return Results.BadRequest(new { message = "اسم التخصص مطلوب" });
    if (await db.Specialties.AnyAsync(x => x.Name == name)) return Results.Conflict(new { message = "التخصص موجود بالفعل" });
    var item = new Specialty { Name = name, Description = dto.Description?.Trim() ?? "", Icon = string.IsNullOrWhiteSpace(dto.Icon) ? "✚" : dto.Icon.Trim() };
    db.Specialties.Add(item); await db.SaveChangesAsync(); return Results.Created($"/api/specialties/{item.Id}", item);
}).RequireAuthorization("AdminOnly");
app.MapDelete("/api/admin/specialties/{name}", async (string name, HospitalDb db) =>
{
    var item = await db.Specialties.SingleOrDefaultAsync(x => x.Name == name);
    if (item is null) return Results.NotFound();
    if (await db.Doctors.AnyAsync(x => x.Specialty == name)) return Results.Conflict(new { message = "لا يمكن حذف تخصص مرتبط بأطباء" });
    db.Specialties.Remove(item); await db.SaveChangesAsync(); return Results.NoContent();
}).RequireAuthorization("AdminOnly");
app.MapPost("/api/admin/branches", async (BranchWriteDto dto, HospitalDb db) =>
{
    var name = dto.Name?.Trim(); if (string.IsNullOrWhiteSpace(name) || name.Length > 100) return Results.BadRequest(new { message = "اسم الفرع مطلوب" });
    if (await db.Branches.AnyAsync(x => x.Name == name)) return Results.Conflict(new { message = "الفرع موجود بالفعل" });
    var item = new Branch { Name = name }; db.Branches.Add(item); await db.SaveChangesAsync(); return Results.Created($"/api/branches/{item.Id}", new { item.Name });
}).RequireAuthorization("AdminOnly");
app.MapDelete("/api/admin/branches/{name}", async (string name, HospitalDb db) =>
{
    var item = await db.Branches.SingleOrDefaultAsync(x => x.Name == name);
    if (item is null) return Results.NotFound();
    if (await db.Doctors.AnyAsync(x => x.Branch == name)) return Results.Conflict(new { message = "انقل الأطباء إلى فرع آخر أو أوقفهم أولًا" });
    db.Branches.Remove(item); await db.SaveChangesAsync(); return Results.NoContent();
}).RequireAuthorization("AdminOnly");

app.Run();

static EmailNotification CreateNotification(string type, string referenceCode, string subject, string body, string channel = "Email", string? recipient = null) => new() { Type = type, ReferenceCode = referenceCode, Subject = subject, Body = body, Channel = channel, Recipient = recipient, Status = "Queued", NextAttemptAt = DateTime.UtcNow, CreatedAt = DateTime.UtcNow };
static async Task AddSqliteColumnIfMissingAsync(HospitalDb db, string table, string column, string definition)
{
    var connection = db.Database.GetDbConnection();
    var shouldClose = connection.State != System.Data.ConnectionState.Open;
    if (shouldClose) await connection.OpenAsync();
    try
    {
        using var check = connection.CreateCommand();
        check.CommandText = $"SELECT 1 FROM pragma_table_info('{table}') WHERE name = '{column}' LIMIT 1;";
        if (await check.ExecuteScalarAsync() is null)
        {
            using var alter = connection.CreateCommand();
            alter.CommandText = $"ALTER TABLE \"{table}\" ADD COLUMN \"{column}\" {definition};";
            await alter.ExecuteNonQueryAsync();
        }
    }
    finally { if (shouldClose) await connection.CloseAsync(); }
}
static object BookingView(Booking b) => new { b.Code, b.PatientName, b.Phone, b.Branch, b.Specialty, b.DoctorId, b.DoctorName, Date = b.Date.ToString("yyyy-MM-dd"), b.Time, b.Fee, b.Status, b.Notes, b.CreatedAt };
static object DoctorView(Doctor d) => new { d.Id, d.Name, d.Email, d.Specialty, d.Branch, d.Title, d.Phone, d.Fee, d.Duration, d.Start, d.End, Days = d.Days.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToArray(), d.Active };
static object PatientRequestView(PatientRequest request) => new { request.Code, request.Type, request.PatientName, request.Phone, request.Email, request.Branch, request.Specialty, request.Subject, request.Message, request.Status, request.CreatedAt };
static object NotificationView(EmailNotification notification) => new { notification.ReferenceCode, notification.Type, notification.Subject, notification.Channel, notification.Recipient, notification.Status, notification.Attempts, notification.LastError, notification.CreatedAt, notification.SentAt };
record LoginDto(string? Email, string? Password);
record CreateBookingDto(string PatientName, string Phone, string Branch, string Specialty, string DoctorId, string DoctorName, string Date, string Time, decimal Fee, string? Notes, string? Email = null);
record StatusDto(string Status);
record CancelDto(string Phone);
record CreatePatientRequestDto(string? Type, string? PatientName, string? Phone, string? Email, string? Branch, string? Specialty, string? Subject, string? Message);
record RequestStatusDto(string Status);
record DoctorWriteDto(string Name, string? Email, string Specialty, string Branch, string? Title, string? Phone, decimal Fee, int Duration, string Start, string End, int[] Days);
record SpecialtyWriteDto(string? Name, string? Description, string? Icon);
record BranchWriteDto(string? Name);
record ActiveDto(bool Active);

class HospitalDb(DbContextOptions<HospitalDb> options) : DbContext(options)
{
    public DbSet<User> Users => Set<User>(); public DbSet<Booking> Bookings => Set<Booking>(); public DbSet<Doctor> Doctors => Set<Doctor>();
    public DbSet<Specialty> Specialties => Set<Specialty>(); public DbSet<Branch> Branches => Set<Branch>();
    public DbSet<PatientRequest> PatientRequests => Set<PatientRequest>(); public DbSet<EmailNotification> EmailNotifications => Set<EmailNotification>();
    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<Booking>().HasIndex(x => x.Code).IsUnique();
        b.Entity<Booking>().HasIndex(x => x.SlotKey).IsUnique();
        b.Entity<Booking>().HasIndex(x => new { x.DoctorId, x.Date, x.Status });
        b.Entity<Booking>().HasIndex(x => x.CreatedAt);
        b.Entity<User>().HasIndex(x => x.Email).IsUnique();
        b.Entity<Doctor>().HasIndex(x => x.Email).IsUnique();
        b.Entity<Specialty>().HasIndex(x => x.Name).IsUnique();
        b.Entity<Branch>().HasIndex(x => x.Name).IsUnique();
        b.Entity<PatientRequest>().HasIndex(x => x.Code).IsUnique();
        b.Entity<PatientRequest>().HasIndex(x => new { x.Status, x.CreatedAt });
        b.Entity<EmailNotification>().HasIndex(x => new { x.Status, x.NextAttemptAt });
        b.Entity<EmailNotification>().HasIndex(x => x.ReferenceCode);
    }
}
class User { public int Id { get; set; } public string Email { get; set; } = ""; public string FullName { get; set; } = ""; public string PasswordHash { get; set; } = ""; public string Role { get; set; } = "Admin"; public bool Active { get; set; } = true; }
class Booking { public int Id { get; set; } public string Code { get; set; } = ""; public string? SlotKey { get; set; } public string PatientName { get; set; } = ""; public string Phone { get; set; } = ""; public string? Email { get; set; } public string Branch { get; set; } = ""; public string Specialty { get; set; } = ""; public string DoctorId { get; set; } = ""; public string DoctorName { get; set; } = ""; public DateOnly Date { get; set; } public string Time { get; set; } = ""; public decimal Fee { get; set; } public string Status { get; set; } = "Pending"; public string? Notes { get; set; } public DateTime CreatedAt { get; set; } }
class Doctor { public string Id { get; set; } = ""; public string Name { get; set; } = ""; public string Email { get; set; } = ""; public string Specialty { get; set; } = ""; public string Branch { get; set; } = ""; public string Title { get; set; } = ""; public string Phone { get; set; } = ""; public decimal Fee { get; set; } public int Duration { get; set; } = 30; public string Start { get; set; } = "09:00"; public string End { get; set; } = "17:00"; public string Days { get; set; } = "0,1,2,3,4"; public bool Active { get; set; } = true; }
class Specialty { public int Id { get; set; } public string Name { get; set; } = ""; public string Description { get; set; } = ""; public string Icon { get; set; } = "✚"; public bool Active { get; set; } = true; }
class Branch { public int Id { get; set; } public string Name { get; set; } = ""; public bool Active { get; set; } = true; }
class PatientRequest { public int Id { get; set; } public string Code { get; set; } = ""; public string Type { get; set; } = "Inquiry"; public string PatientName { get; set; } = ""; public string Phone { get; set; } = ""; public string? Email { get; set; } public string? Branch { get; set; } public string? Specialty { get; set; } public string? Subject { get; set; } public string Message { get; set; } = ""; public string Status { get; set; } = "New"; public DateTime CreatedAt { get; set; } }
class EmailNotification { public int Id { get; set; } public string Type { get; set; } = ""; public string ReferenceCode { get; set; } = ""; public string Subject { get; set; } = ""; public string Body { get; set; } = ""; public string Channel { get; set; } = "Email"; public string? Recipient { get; set; } public string Status { get; set; } = "Queued"; public int Attempts { get; set; } public string? LastError { get; set; } public DateTime NextAttemptAt { get; set; } public DateTime CreatedAt { get; set; } public DateTime? SentAt { get; set; } }

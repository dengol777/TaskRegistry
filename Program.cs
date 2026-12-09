using System.Text.Json;
using System.Text.RegularExpressions;
using System.IO.Compression;
using System.Xml.Linq;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Antiforgery;

var builder = WebApplication.CreateBuilder(args);


builder.Services.AddHttpContextAccessor();
builder.Services.AddAntiforgery(options =>
{
    options.HeaderName = "X-CSRF-TOKEN";
});
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.Cookie.Name = "TaskRegistry.Auth";
        options.Cookie.HttpOnly = true;
        options.Cookie.SecurePolicy = builder.Environment.IsDevelopment() ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;
        options.Cookie.SameSite = SameSiteMode.Lax;
        options.ExpireTimeSpan = TimeSpan.FromHours(8);
        options.SlidingExpiration = true;
        options.Events.OnRedirectToLogin = context =>
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return Task.CompletedTask;
        };
        options.Events.OnRedirectToAccessDenied = context =>
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return Task.CompletedTask;
        };
    });
builder.Services.AddAuthorization(options =>
{
    options.FallbackPolicy = new AuthorizationPolicyBuilder()
        .RequireAuthenticatedUser()
        .Build();
});

var app = builder.Build();
var httpContextAccessor = app.Services.GetRequiredService<IHttpContextAccessor>();

var configuredDataDir = Environment.GetEnvironmentVariable("TASKREGISTRY_DATA_DIR");
var dataDir = string.IsNullOrWhiteSpace(configuredDataDir)
    ? Path.Combine(AppContext.BaseDirectory, "App_Data")
    : Path.GetFullPath(configuredDataDir);
Directory.CreateDirectory(dataDir);
var dbPath = Path.Combine(dataDir, "tasks.json");
var notificationsPath = Path.Combine(dataDir, "notifications.json");
var templatesPath = Path.Combine(dataDir, "templates.json");
var recurrenceLock = new object();
var jsonOptions = new JsonSerializerOptions { WriteIndented = true };
var taskCategories = new[] { "Организация охраны труда", "Обучение и инструктажи", "Медицинские осмотры", "Средства индивидуальной защиты", "Специальная оценка условий труда", "Производственный контроль и проверки", "Расследование происшествий", "Документация и отчётность", "Прочее" };
var taskPriorities = new[] { "Низкий", "Обычный", "Высокий", "Критический" };
var usersPath = Path.Combine(dataDir, "users.json");
var users = File.Exists(usersPath)
    ? JsonSerializer.Deserialize<List<UserAccount>>(File.ReadAllText(usersPath)) ?? new()
    : new List<UserAccount>();

void SaveUsers() =>
    File.WriteAllText(usersPath, JsonSerializer.Serialize(users, jsonOptions));

var tasks = File.Exists(dbPath)
    ? JsonSerializer.Deserialize<List<TaskItem>>(File.ReadAllText(dbPath)) ?? new()
    : new List<TaskItem>();
var notifications = File.Exists(notificationsPath)
    ? JsonSerializer.Deserialize<List<UserNotification>>(File.ReadAllText(notificationsPath)) ?? new()
    : new List<UserNotification>();
var templates = File.Exists(templatesPath)
    ? JsonSerializer.Deserialize<List<TaskTemplate>>(File.ReadAllText(templatesPath)) ?? new()
    : new List<TaskTemplate>();

// Миграция данных старой версии: общий срок переносится каждому исполнителю,
// а старый запрос продления привязывается только к автору запроса.
foreach (var task in tasks)
{
    task.Category = taskCategories.Contains(task.Category) ? task.Category : "Прочее";
    task.Priority = taskPriorities.Contains(task.Priority) ? task.Priority : "Обычный";
    task.DueBy ??= new Dictionary<string, DateTime>();
    task.Extensions ??= new List<ExtensionRequest>();
    task.Done ??= new List<string>();
    task.Acknowledged ??= new List<string>();
    task.Submitted ??= new List<string>();
    task.Accepted ??= new List<string>();
    task.Returned ??= new List<string>();
    task.ReviewNotes ??= new Dictionary<string, string>();
    task.History ??= new List<string>();
    task.Events ??= new List<TaskEvent>();

    // В прежней версии отметка специалиста считалась окончательным выполнением.
    // Теперь это передача результата руководителю на проверку.
    foreach (var login in task.Done)
        if (!task.Submitted.Contains(login) && !task.Accepted.Contains(login))
            task.Submitted.Add(login);

    foreach (var login in task.Assignees ?? new List<string>())
        if (!task.DueBy.ContainsKey(login))
            task.DueBy[login] = task.Due;

    if (task.Extension != null && !task.Extensions.Any(x => x.LegacyImported))
    {
        var old = task.Extension;
        task.Extensions.Add(new ExtensionRequest
        {
            Id = Guid.NewGuid(),
            By = old.By,
            Date = old.Date,
            Reason = old.Reason,
            State = old.State,
            LegacyImported = true
        });
        if (old.State == "Согласовано" && !string.IsNullOrWhiteSpace(old.By))
            task.DueBy[old.By] = old.Date;
        task.History.Add($"{DateTime.Now:g} — перенесён запрос продления из предыдущей версии для {DisplayName(old.By)}");
    }
}
void Save() => File.WriteAllText(dbPath, JsonSerializer.Serialize(tasks, jsonOptions));
void SaveNotifications() => File.WriteAllText(notificationsPath, JsonSerializer.Serialize(notifications, jsonOptions));
void SaveTemplates() => File.WriteAllText(templatesPath, JsonSerializer.Serialize(templates, jsonOptions));

DateTime? FirstFutureOccurrence(TaskTemplate template)
{
    var candidate = template.RepeatStart.Date;
    while (candidate < DateTime.Today)
    {
        candidate = NextOccurrence(template, candidate);
        if (template.RepeatEndDate.HasValue && candidate > template.RepeatEndDate.Value.Date) return null;
    }
    return template.RepeatEndDate.HasValue && candidate > template.RepeatEndDate.Value.Date ? null : candidate;
}
DateTime NextOccurrence(TaskTemplate template, DateTime after)
{
    if (template.RepeatMode == "interval") return after.Date.AddDays(Math.Clamp(template.IntervalDays, 1, 3650));
    var monthStep = template.RepeatFrequency switch { "quarterly" => 3, "yearly" => 12, _ => 1 };
    var anchor = template.RepeatStart == default ? after.Date : template.RepeatStart.Date;
    var months = Math.Max(0, ((after.Year - anchor.Year) * 12 + after.Month - anchor.Month) / monthStep);
    DateTime candidate;
    while (true)
    {
        var monthDate = anchor.AddMonths(months * monthStep);
        var day = Math.Min(anchor.Day, DateTime.DaysInMonth(monthDate.Year, monthDate.Month));
        candidate = new DateTime(monthDate.Year, monthDate.Month, day);
        if (candidate > after.Date) return candidate;
        months++;
    }
}
void ProcessRecurringSchedules()
{
    lock (recurrenceLock)
    {
        var now = DateTime.Now;
        var changed = false;
        foreach (var template in templates.Where(x => x.RepeatEnabled && !x.RepeatPaused && !x.RepeatStopped && !x.RepeatCompleted && x.NextRun != null && x.NextRun.Value <= now).ToList())
        {
            var scheduled = template.NextRun!.Value.Date;
            if (template.RepeatEndDate.HasValue && scheduled > template.RepeatEndDate.Value.Date)
            {
                template.RepeatCompleted = true;
                template.NextRun = null;
                template.Updated = now;
                changed = true;
                continue;
            }
            if (template.MaxOccurrences > 0 && template.OccurrencesCreated >= template.MaxOccurrences)
            {
                template.RepeatCompleted = true;
                template.NextRun = null;
                template.Updated = now;
                changed = true;
                continue;
            }

            var recurrenceKey = template.Id.ToString("N") + ":" + scheduled.ToString("yyyyMMdd");
            var existing = tasks.FirstOrDefault(x => x.RecurrenceKey == recurrenceKey);
            if (existing == null && template.Assignees.Count > 0)
            {
                var due = now.Date.AddDays(Math.Clamp(template.DueDays, 1, 3650));
                var task = new TaskItem
                {
                    Id = Guid.NewGuid(), No = tasks.Count == 0 ? 1 : tasks.Max(x => x.No) + 1,
                    Title = template.Title, Description = template.Description, Category = template.Category,
                    Priority = template.Priority, Due = due, Created = now, CreatedBy = "manager",
                    Assignees = template.Assignees.ToList(), DueBy = template.Assignees.ToDictionary(x => x, _ => due),
                    History = new List<string>(), Events = new List<TaskEvent>(), RecurrenceKey = recurrenceKey
                };
                AddEvent(task, "created", "manager", $"Автоматически создана по шаблону «{template.Name}» (плановая дата {scheduled:dd.MM.yyyy})");
                foreach (var assignee in task.Assignees)
                {
                    AddEvent(task, "assigned", "manager", $"Назначен исполнитель: {DisplayName(assignee)}", assignee);
                    Notify(task, assignee, "Повторяющаяся задача", $"Вам назначена задача №{task.No}: {task.Title}");
                }
                tasks.Add(task);
                Save();
                Mail(task, "Повторяющаяся задача", $"Задача автоматически создана по шаблону «{template.Name}».");
                template.OccurrencesCreated++;
                template.RecurrenceHistory.Add(new RecurrenceHistoryEntry { ScheduledFor = scheduled, ProcessedAt = now, Action = "created", TaskId = task.Id, TaskNo = task.No, Details = "Задача автоматически создана" });
            }
            else if (existing != null && !template.RecurrenceHistory.Any(x => x.TaskId == existing.Id))
            {
                template.OccurrencesCreated++;
                template.RecurrenceHistory.Add(new RecurrenceHistoryEntry { ScheduledFor = scheduled, ProcessedAt = now, Action = "created", TaskId = existing.Id, TaskNo = existing.No, Details = "Создание подтверждено после повторной проверки" });
            }

            template.LastRun = now;
            var next = NextOccurrence(template, now);
            if ((template.MaxOccurrences > 0 && template.OccurrencesCreated >= template.MaxOccurrences) ||
                (template.RepeatEndDate.HasValue && next.Date > template.RepeatEndDate.Value.Date))
            {
                template.RepeatCompleted = true;
                template.NextRun = null;
            }
            else template.NextRun = next;
            template.Updated = now;
            changed = true;
        }
        if (changed) SaveTemplates();
    }
}

// В тестовом режиме неизвестный логин не должен автоматически получать права руководителя.
UserAccount User(string? ignoredLogin)
{
    var login = httpContextAccessor.HttpContext?.User
        .FindFirst(ClaimTypes.NameIdentifier)?.Value;

    var account = users.FirstOrDefault(x => x.Login == login && x.IsActive);
    if (account == null)
        throw new UnauthorizedAccessException("Требуется авторизация.");

    return account;
}
string DisplayName(string? login) => users.FirstOrDefault(x => x.Login == login)?.Name ?? login ?? "неизвестный пользователь";
void Notify(TaskItem task, string recipientLogin, string title, string message)
{
    notifications.Add(new UserNotification
    {
        Id = Guid.NewGuid(),
        TaskId = task.Id,
        TaskNo = task.No,
        RecipientLogin = recipientLogin,
        Title = title,
        Message = message,
        Created = DateTime.Now
    });
    SaveNotifications();
}
void AddEvent(TaskItem task, string type, string? actorLogin, string description, string? targetLogin = null)
{
    task.Events.Add(new TaskEvent
    {
        Id = Guid.NewGuid(),
        Date = DateTime.Now,
        Type = type,
        ActorLogin = actorLogin ?? "system",
        ActorName = DisplayName(actorLogin),
        TargetLogin = targetLogin,
        Description = description
    });
}
var mailPath = Path.Combine(dataDir, "mail.txt");
void Mail(TaskItem task, string subject, string body, IEnumerable<string>? recipients = null) =>
    File.AppendAllText(mailPath, $"{DateTime.Now:g} | {subject} | задача #{task.No} | адресаты: {string.Join(",", recipients ?? task.Assignees)}\n{body}\n---\n");

app.UseDefaultFiles();
app.UseStaticFiles();
app.UseAuthentication();

app.Use(async (context, next) =>
{
    var isApiRequest = context.Request.Path.StartsWithSegments("/api");
    var isSafeMethod =
        HttpMethods.IsGet(context.Request.Method) ||
        HttpMethods.IsHead(context.Request.Method) ||
        HttpMethods.IsOptions(context.Request.Method) ||
        HttpMethods.IsTrace(context.Request.Method);

    if (isApiRequest && !isSafeMethod)
    {
        var antiforgery = context.RequestServices.GetRequiredService<IAntiforgery>();

        try
        {
            await antiforgery.ValidateRequestAsync(context);
        }
        catch (AntiforgeryValidationException)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsync("Недействительный или отсутствующий CSRF-токен.");
            return;
        }
    }

    await next();
});

app.UseAuthorization();

app.Use(async (context, next) =>
{
    var login = context.User.FindFirst(ClaimTypes.NameIdentifier)?.Value;

    if (context.User.Identity?.IsAuthenticated == true &&
        !string.IsNullOrWhiteSpace(login) &&
        !users.Any(x => x.Login.Equals(login, StringComparison.OrdinalIgnoreCase) && x.IsActive))
    {
        await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        return;
    }

    await next();
});
var loginAttempts = new Dictionary<string, (int Count, DateTime WindowStart, DateTime? BlockedUntil)>();
var loginAttemptsLock = new object();

bool IsLoginBlocked(string key)
{
    lock (loginAttemptsLock)
    {
        if (!loginAttempts.TryGetValue(key, out var attempt))
            return false;

        var now = DateTime.UtcNow;
        if (attempt.BlockedUntil.HasValue && attempt.BlockedUntil.Value > now)
            return true;

        if (attempt.WindowStart.AddMinutes(5) <= now ||
            (attempt.BlockedUntil.HasValue && attempt.BlockedUntil.Value <= now))
        {
            loginAttempts.Remove(key);
        }

        return false;
    }
}

void RegisterLoginFailure(string key)
{
    lock (loginAttemptsLock)
    {
        var now = DateTime.UtcNow;

        if (!loginAttempts.TryGetValue(key, out var attempt) ||
            attempt.WindowStart.AddMinutes(5) <= now)
        {
            attempt = (0, now, null);
        }

        var count = attempt.Count + 1;
        DateTime? blockedUntil = count >= 5 ? now.AddMinutes(5) : null;
        loginAttempts[key] = (count, attempt.WindowStart, blockedUntil);
    }
}

void ResetLoginAttempts(string key)
{
    lock (loginAttemptsLock)
    {
        loginAttempts.Remove(key);
    }
}
string GetUploadContentType(string extension) =>
    extension.ToLowerInvariant() switch
    {
        ".pdf" => "application/pdf",
        ".doc" => "application/msword",
        ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        ".xls" => "application/vnd.ms-excel",
        ".xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        ".ppt" => "application/vnd.ms-powerpoint",
        ".pptx" => "application/vnd.openxmlformats-officedocument.presentationml.presentation",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".png" => "image/png",
        ".txt" => "text/plain",
        _ => "application/octet-stream"
    };

var passwordHasher = new PasswordHasher<UserAccount>();

app.MapGet("/api/auth/csrf", (HttpContext context, IAntiforgery antiforgery) =>
{
    var tokens = antiforgery.GetAndStoreTokens(context);
    context.Response.Headers.CacheControl = "no-store";
    return Results.Ok(new { token = tokens.RequestToken });
}).AllowAnonymous();

app.MapGet("/api/auth/status", () =>
    Results.Ok(new { setupRequired = users.Count == 0 }))
    .AllowAnonymous();

app.MapPost("/api/auth/setup", async (SetupManagerRequest request, HttpContext context) =>
{
    if (users.Count != 0)
        return Results.Conflict("Первичная настройка уже выполнена.");

    var setupToken = Environment.GetEnvironmentVariable("TASKREGISTRY_SETUP_TOKEN");
    if (string.IsNullOrWhiteSpace(setupToken) ||
        string.IsNullOrWhiteSpace(request.SetupToken) ||
        !string.Equals(setupToken, request.SetupToken, StringComparison.Ordinal))
        return Results.BadRequest("Неверный код первичной настройки.");

    var managerEmail = request.Email?.Trim() ?? "";
    if (string.IsNullOrWhiteSpace(request.Name) ||
        string.IsNullOrWhiteSpace(managerEmail) ||
        managerEmail.Length > 254 ||
        !Regex.IsMatch(managerEmail, @"^[^@\s]+@[^@\s]+\.[^@\s]+$") ||
        string.IsNullOrWhiteSpace(request.Password) ||
        request.Password.Length < 12)
        return Results.BadRequest("Укажите имя, корректную электронную почту и пароль длиной не менее 12 символов.");

    var managerLogin = managerEmail[..managerEmail.IndexOf('@')].Trim();
    if (!Regex.IsMatch(managerLogin, @"^[a-zA-Z0-9._-]{3,40}$"))
        return Results.BadRequest("Часть электронной почты до символа @ должна содержать от 3 до 40 символов: латинские буквы, цифры, точку, дефис или подчёркивание.");

    var manager = new UserAccount
    {
        Login = managerLogin,
        Name = request.Name.Trim(),
        Email = managerEmail,
        Role = "manager",
        IsActive = true
    };
    manager.PasswordHash = passwordHasher.HashPassword(manager, request.Password);
    users.Add(manager);
    SaveUsers();

    var claims = new List<Claim>
    {
        new(ClaimTypes.NameIdentifier, manager.Login),
        new(ClaimTypes.Name, manager.Name),
        new(ClaimTypes.Role, manager.Role)
    };
    var identity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);
    await context.SignInAsync(
        CookieAuthenticationDefaults.AuthenticationScheme,
        new ClaimsPrincipal(identity));

    return Results.Ok(new { login = manager.Login, name = manager.Name, role = manager.Role });
}).AllowAnonymous();

app.MapPost("/api/auth/login", async (LoginRequest request, HttpContext context) =>
{
    var login = request.Login?.Trim();
    var attemptKey = $"{context.Connection.RemoteIpAddress?.ToString() ?? "unknown"}|{(login ?? "").ToLowerInvariant()}";

    if (IsLoginBlocked(attemptKey))
        return Results.Json(new { message = "Слишком много неудачных попыток. Повторите вход через пять минут." }, statusCode: 429);
    var account = users.FirstOrDefault(x =>
        x.Login.Equals(login, StringComparison.OrdinalIgnoreCase) && x.IsActive);

    if (account == null || string.IsNullOrWhiteSpace(account.PasswordHash))
    {
        RegisterLoginFailure(attemptKey);
        return Results.Unauthorized();
    }

    var verification = passwordHasher.VerifyHashedPassword(
        account, account.PasswordHash, request.Password ?? "");

    if (verification == PasswordVerificationResult.Failed)
    {
        RegisterLoginFailure(attemptKey);
        return Results.Unauthorized();
    }

    ResetLoginAttempts(attemptKey);

    if (verification == PasswordVerificationResult.SuccessRehashNeeded)
    {
        account.PasswordHash = passwordHasher.HashPassword(account, request.Password!);
        SaveUsers();
    }

    var claims = new List<Claim>
    {
        new(ClaimTypes.NameIdentifier, account.Login),
        new(ClaimTypes.Name, account.Name),
        new(ClaimTypes.Role, account.Role)
    };
    var identity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);
    await context.SignInAsync(
        CookieAuthenticationDefaults.AuthenticationScheme,
        new ClaimsPrincipal(identity));

    return Results.Ok(new { login = account.Login, name = account.Name, role = account.Role });
}).AllowAnonymous();

app.MapGet("/api/auth/me", () =>
{
    var account = User(null);
    return Results.Ok(new { login = account.Login, name = account.Name, role = account.Role, email = account.Email });
});
app.MapGet("/api/profile", () =>
{
    var account = User(null);
    return Results.Ok(new
    {
        login = account.Login,
        name = account.Name,
        surname = account.Surname,
        firstName = account.FirstName,
        patronymic = account.Patronymic,
        email = account.Email,
        enterprise = account.Enterprise,
        position = account.Position,
        role = account.Role
    });
});

app.MapPut("/api/profile", (UpdateProfileRequest request) =>
{
    var account = User(null);

    var surname = request.Surname?.Trim() ?? "";
    var firstName = request.FirstName?.Trim() ?? "";
    var patronymic = request.Patronymic?.Trim() ?? "";
    var email = request.Email?.Trim() ?? "";
    var enterprise = request.Enterprise?.Trim() ?? "";
    var position = request.Position?.Trim() ?? "";

    if (string.IsNullOrWhiteSpace(surname) || surname.Length > 100)
        return Results.BadRequest("Укажите фамилию длиной не более 100 символов.");

    if (string.IsNullOrWhiteSpace(firstName) || firstName.Length > 100)
        return Results.BadRequest("Укажите имя длиной не более 100 символов.");

    if (patronymic.Length > 100)
        return Results.BadRequest("Отчество не должно превышать 100 символов.");

    if (string.IsNullOrWhiteSpace(email) || email.Length > 254 ||
        !Regex.IsMatch(email, @"^[^@\s]+@[^@\s]+\.[^@\s]+$"))
        return Results.BadRequest("Укажите корректный адрес электронной почты.");

    if (string.IsNullOrWhiteSpace(enterprise) || enterprise.Length > 200)
        return Results.BadRequest("Укажите предприятие длиной не более 200 символов.");

    if (string.IsNullOrWhiteSpace(position) || position.Length > 200)
        return Results.BadRequest("Укажите должность длиной не более 200 символов.");

    if (users.Any(x => x.Login != account.Login &&
        x.Email.Equals(email, StringComparison.OrdinalIgnoreCase)))
        return Results.Conflict("Пользователь с таким адресом электронной почты уже существует.");

    account.Surname = surname;
    account.FirstName = firstName;
    account.Patronymic = patronymic;
    account.Email = email;
    account.Enterprise = enterprise;
    account.Position = position;
    account.Name = string.Join(" ", new[] { surname, firstName, patronymic }
        .Where(x => !string.IsNullOrWhiteSpace(x)));

    SaveUsers();

    return Results.Ok(new
    {
        login = account.Login,
        name = account.Name,
        surname = account.Surname,
        firstName = account.FirstName,
        patronymic = account.Patronymic,
        email = account.Email,
        enterprise = account.Enterprise,
        position = account.Position,
        role = account.Role
    });
});

app.MapPost("/api/profile/change-password", (ChangePasswordRequest request) =>
{
    var account = User(null);

    if (string.IsNullOrEmpty(request.CurrentPassword) ||
        passwordHasher.VerifyHashedPassword(account, account.PasswordHash, request.CurrentPassword)
            == PasswordVerificationResult.Failed)
        return Results.BadRequest("Текущий пароль указан неверно.");

    if (string.IsNullOrEmpty(request.NewPassword) || request.NewPassword.Length < 12)
        return Results.BadRequest("Новый пароль должен содержать не менее 12 символов.");

    if (request.NewPassword != request.ConfirmPassword)
        return Results.BadRequest("Новый пароль и подтверждение не совпадают.");

    account.PasswordHash = passwordHasher.HashPassword(account, request.NewPassword);
    SaveUsers();

    return Results.Ok(new { message = "Пароль успешно изменён." });
});

app.MapPost("/api/auth/logout", async (HttpContext context) =>
{
    await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
    return Results.Ok();
});

app.MapGet("/api/users", () =>
{
    if (User(null).Role != "manager") return Results.Forbid();
    return Results.Ok(users.Select(x => new
    {
        login = x.Login,
        name = x.Name,
        surname = x.Surname,
        firstName = x.FirstName,
        patronymic = x.Patronymic,
        email = x.Email,
        enterprise = x.Enterprise,
        position = x.Position,
        role = x.Role,
        isActive = x.IsActive
    }).ToList());
});
app.MapPost("/api/users", (CreateSpecialistRequest request) =>
{
    if (User(null).Role != "manager") return Results.Forbid();

    var surname = request.Surname?.Trim() ?? "";
    var firstName = request.FirstName?.Trim() ?? "";
    var patronymic = request.Patronymic?.Trim() ?? "";
    var enterprise = request.Enterprise?.Trim() ?? "";
    var position = request.Position?.Trim() ?? "";
    var email = request.Email?.Trim() ?? "";
    var password = request.Password ?? "";

    if (string.IsNullOrWhiteSpace(surname) || surname.Length > 100)
        return Results.BadRequest("Укажите фамилию длиной не более 100 символов.");

    if (string.IsNullOrWhiteSpace(firstName) || firstName.Length > 100)
        return Results.BadRequest("Укажите имя длиной не более 100 символов.");

    if (patronymic.Length > 100)
        return Results.BadRequest("Отчество не должно превышать 100 символов.");

    if (string.IsNullOrWhiteSpace(enterprise) || enterprise.Length > 200)
        return Results.BadRequest("Укажите предприятие длиной не более 200 символов.");

    if (string.IsNullOrWhiteSpace(position) || position.Length > 200)
        return Results.BadRequest("Укажите должность длиной не более 200 символов.");

    if (string.IsNullOrWhiteSpace(email) || email.Length > 254 || !Regex.IsMatch(email, @"^[^@\s]+@[^@\s]+\.[^@\s]+$"))
        return Results.BadRequest("Укажите корректный адрес электронной почты.");

    var login = email[..email.IndexOf('@')].Trim();

    if (!Regex.IsMatch(login, @"^[a-zA-Z0-9._-]{3,40}$"))
        return Results.BadRequest("Часть электронной почты до символа @ должна содержать от 3 до 40 символов: латинские буквы, цифры, точку, дефис или подчёркивание.");

    if (users.Any(x => x.Login.Equals(login, StringComparison.OrdinalIgnoreCase)))
        return Results.Conflict("Пользователь с таким логином уже существует. Проверьте адрес электронной почты.");

    if (password.Length < 12)
        return Results.BadRequest("Пароль должен содержать не менее 12 символов.");

    var name = string.Join(" ", new[] { surname, firstName, patronymic }.Where(x => !string.IsNullOrWhiteSpace(x)));

    var specialist = new UserAccount
    {
        Login = login,
        Name = name,
        Surname = surname,
        FirstName = firstName,
        Patronymic = patronymic,
        Enterprise = enterprise,
        Position = position,
        Email = email,
        Role = "specialist",
        IsActive = true
    };

    specialist.PasswordHash = passwordHasher.HashPassword(specialist, password);
    users.Add(specialist);
    SaveUsers();

    return Results.Ok(new
    {
        login = specialist.Login,
        name = specialist.Name,
        surname = specialist.Surname,
        firstName = specialist.FirstName,
        patronymic = specialist.Patronymic,
        enterprise = specialist.Enterprise,
        position = specialist.Position,
        email = specialist.Email,
        role = specialist.Role,
        isActive = specialist.IsActive
    });
});app.MapPut("/api/users/{login}", (string login, UpdateSpecialistRequest request) =>
{
    if (User(null).Role != "manager") return Results.Forbid();

    var account = users.FirstOrDefault(x =>
        x.Login.Equals(login, StringComparison.OrdinalIgnoreCase));

    if (account == null || account.Role != "specialist")
        return Results.NotFound("Учётная запись специалиста не найдена.");

    if (request.Surname == null && request.FirstName == null &&
        request.Patronymic == null && request.Email == null &&
        request.Enterprise == null && request.Position == null &&
        request.Password == null && request.IsActive == null)
        return Results.BadRequest("Не указаны данные для изменения.");

    var surname = request.Surname?.Trim() ?? account.Surname;
    var firstName = request.FirstName?.Trim() ?? account.FirstName;
    var patronymic = request.Patronymic?.Trim() ?? account.Patronymic;
    var enterprise = request.Enterprise?.Trim() ?? account.Enterprise;
    var position = request.Position?.Trim() ?? account.Position;

    if (request.Surname != null &&
        (string.IsNullOrWhiteSpace(surname) || surname.Length > 100))
        return Results.BadRequest("Укажите фамилию длиной не более 100 символов.");

    if (request.FirstName != null &&
        (string.IsNullOrWhiteSpace(firstName) || firstName.Length > 100))
        return Results.BadRequest("Укажите имя длиной не более 100 символов.");

    if (request.Patronymic != null && patronymic.Length > 100)
        return Results.BadRequest("Отчество не должно превышать 100 символов.");

    if (request.Enterprise != null &&
        (string.IsNullOrWhiteSpace(enterprise) || enterprise.Length > 200))
        return Results.BadRequest("Укажите предприятие длиной не более 200 символов.");

    if (request.Position != null &&
        (string.IsNullOrWhiteSpace(position) || position.Length > 200))
        return Results.BadRequest("Укажите должность длиной не более 200 символов.");

    if (request.Email != null)
    {
        var email = request.Email.Trim();
        if (email.Length > 254 || !Regex.IsMatch(email, @"^[^@\s]+@[^@\s]+\.[^@\s]+$"))
            return Results.BadRequest("Укажите корректный адрес электронной почты.");
        account.Email = email;
    }

    if (request.Password != null)
    {
        if (request.Password.Length < 12)
            return Results.BadRequest("Новый пароль должен содержать не менее 12 символов.");
        account.PasswordHash = passwordHasher.HashPassword(account, request.Password);
    }

    if (request.Surname != null) account.Surname = surname;
    if (request.FirstName != null) account.FirstName = firstName;
    if (request.Patronymic != null) account.Patronymic = patronymic;
    if (request.Enterprise != null) account.Enterprise = enterprise;
    if (request.Position != null) account.Position = position;

    if (request.Surname != null || request.FirstName != null || request.Patronymic != null)
    {
        account.Name = string.Join(" ", new[] { account.Surname, account.FirstName, account.Patronymic }
            .Where(x => !string.IsNullOrWhiteSpace(x)));
    }

    if (request.IsActive.HasValue)
        account.IsActive = request.IsActive.Value;

    SaveUsers();

    return Results.Ok(new
    {
        login = account.Login,
        name = account.Name,
        surname = account.Surname,
        firstName = account.FirstName,
        patronymic = account.Patronymic,
        enterprise = account.Enterprise,
        position = account.Position,
        email = account.Email,
        role = account.Role,
        isActive = account.IsActive
    });
});app.MapGet("/api/templates", (string? user) =>
{
    if (User(user).Role != "manager") return Results.Forbid();
    return Results.Ok(templates.OrderBy(x => x.Name).ToList());
});
app.MapPost("/api/templates", (SaveTaskTemplate request, string? user) =>
{
    if (User(user).Role != "manager") return Results.Forbid();
    if (string.IsNullOrWhiteSpace(request.Name) || string.IsNullOrWhiteSpace(request.Title))
        return Results.BadRequest("Укажите название шаблона и название задачи.");
    if (request.DueDays < 1 || request.DueDays > 3650)
        return Results.BadRequest("Типовой срок должен быть от 1 до 3650 дней.");
    if (request.RepeatEnabled && (request.RepeatStart == default || (request.RepeatEndDate.HasValue && request.RepeatEndDate.Value.Date < request.RepeatStart.Date) || request.MaxOccurrences < 0 || request.MaxOccurrences > 10000 || !new[] { "calendar", "interval" }.Contains(request.RepeatMode) || (request.RepeatMode == "interval" && (request.IntervalDays < 1 || request.IntervalDays > 3650)) || (request.RepeatMode == "calendar" && !new[] { "monthly", "quarterly", "yearly" }.Contains(request.RepeatFrequency))))
        return Results.BadRequest("Проверьте параметры повторения.");
    if (!taskCategories.Contains(request.Category) || !taskPriorities.Contains(request.Priority))
        return Results.BadRequest("Выберите допустимые категорию и приоритет.");
    var assignees = (request.Assignees ?? new List<string>()).Distinct()
        .Where(login => users.Any(u => u.Login == login && u.Role == "specialist")).ToList();
    if (request.RepeatEnabled && assignees.Count == 0) return Results.BadRequest("Для повторяющегося шаблона выберите хотя бы одного исполнителя.");
    var template = new TaskTemplate
    {
        Id = Guid.NewGuid(), Name = request.Name.Trim(), Title = request.Title.Trim(),
        Description = request.Description ?? "", Category = request.Category!, Priority = request.Priority!,
        DueDays = request.DueDays, Assignees = assignees, Created = DateTime.Now, Updated = DateTime.Now,
        RepeatEnabled = request.RepeatEnabled, RepeatMode = request.RepeatMode, RepeatFrequency = request.RepeatFrequency,
        RepeatStart = request.RepeatStart == default ? DateTime.Today : request.RepeatStart.Date, IntervalDays = request.IntervalDays,
        RepeatEndDate = request.RepeatEndDate?.Date, MaxOccurrences = request.MaxOccurrences,
        NextRun = request.RepeatEnabled ? FirstFutureOccurrence(new TaskTemplate { RepeatMode = request.RepeatMode, RepeatFrequency = request.RepeatFrequency, RepeatStart = request.RepeatStart, IntervalDays = request.IntervalDays, RepeatEndDate = request.RepeatEndDate }) : null,
        RepeatCompleted = request.RepeatEnabled && request.RepeatEndDate.HasValue && FirstFutureOccurrence(new TaskTemplate { RepeatMode = request.RepeatMode, RepeatFrequency = request.RepeatFrequency, RepeatStart = request.RepeatStart, IntervalDays = request.IntervalDays, RepeatEndDate = request.RepeatEndDate }) == null
    };
    templates.Add(template);
    SaveTemplates();
    return Results.Ok(template);
});
app.MapPut("/api/templates/{id:guid}", (Guid id, SaveTaskTemplate request, string? user) =>
{
    if (User(user).Role != "manager") return Results.Forbid();
    var template = templates.FirstOrDefault(x => x.Id == id);
    if (template == null) return Results.NotFound();
    if (string.IsNullOrWhiteSpace(request.Name) || string.IsNullOrWhiteSpace(request.Title))
        return Results.BadRequest("Укажите название шаблона и название задачи.");
    if (request.DueDays < 1 || request.DueDays > 3650)
        return Results.BadRequest("Типовой срок должен быть от 1 до 3650 дней.");
    if (!taskCategories.Contains(request.Category) || !taskPriorities.Contains(request.Priority))
        return Results.BadRequest("Выберите допустимые категорию и приоритет.");
    if (request.RepeatEnabled && (request.RepeatStart == default || (request.RepeatEndDate.HasValue && request.RepeatEndDate.Value.Date < request.RepeatStart.Date) || request.MaxOccurrences < 0 || request.MaxOccurrences > 10000 || !new[] { "calendar", "interval" }.Contains(request.RepeatMode) || (request.RepeatMode == "interval" && (request.IntervalDays < 1 || request.IntervalDays > 3650)) || (request.RepeatMode == "calendar" && !new[] { "monthly", "quarterly", "yearly" }.Contains(request.RepeatFrequency))))
        return Results.BadRequest("Проверьте параметры повторения.");
    if (request.RepeatEnabled && (request.Assignees == null || !request.Assignees.Any(login => users.Any(u => u.Login == login && u.Role == "specialist"))))
        return Results.BadRequest("Для повторяющегося шаблона выберите хотя бы одного исполнителя.");
    var recurrenceChanged = template.RepeatEnabled != request.RepeatEnabled || template.RepeatMode != request.RepeatMode || template.RepeatFrequency != request.RepeatFrequency || template.RepeatStart.Date != request.RepeatStart.Date || template.IntervalDays != request.IntervalDays || template.RepeatEndDate != request.RepeatEndDate?.Date || template.MaxOccurrences != request.MaxOccurrences;
    template.Name = request.Name.Trim();
    template.Title = request.Title.Trim();
    template.Description = request.Description ?? "";
    template.Category = request.Category!;
    template.Priority = request.Priority!;
    template.DueDays = request.DueDays;
    template.RepeatEnabled = request.RepeatEnabled;
    template.RepeatMode = request.RepeatMode;
    template.RepeatFrequency = request.RepeatFrequency;
    template.RepeatStart = request.RepeatStart == default ? DateTime.Today : request.RepeatStart.Date;
    template.IntervalDays = request.IntervalDays;
    template.RepeatEndDate = request.RepeatEndDate?.Date;
    template.MaxOccurrences = request.MaxOccurrences;
    if (!template.RepeatEnabled) { template.NextRun = null; template.RepeatPaused = false; template.RepeatStopped = false; template.RepeatCompleted = false; }
    else if (recurrenceChanged) { template.RepeatPaused = false; template.RepeatStopped = false; template.RepeatCompleted = false; template.OccurrencesCreated = 0; template.RecurrenceHistory.Clear(); template.LastRun = null; template.NextRun = FirstFutureOccurrence(template); template.RepeatCompleted = template.NextRun == null; }
    template.Assignees = (request.Assignees ?? new List<string>()).Distinct()
        .Where(login => users.Any(u => u.Login == login && u.Role == "specialist")).ToList();
    template.Updated = DateTime.Now;
    SaveTemplates();
    return Results.Ok(template);
});
app.MapPost("/api/templates/{id:guid}/recurrence/skip", (Guid id, string? user) =>
{
    if (User(user).Role != "manager") return Results.Forbid();
    var template = templates.FirstOrDefault(x => x.Id == id);
    if (template == null) return Results.NotFound();
    if (!template.RepeatEnabled || template.RepeatPaused || template.RepeatStopped || template.RepeatCompleted || template.NextRun == null)
        return Results.BadRequest("Нет активного ближайшего запуска, который можно пропустить.");
    var skipped = template.NextRun.Value.Date;
    template.RecurrenceHistory.Add(new RecurrenceHistoryEntry { ScheduledFor = skipped, ProcessedAt = DateTime.Now, Action = "skipped", Details = "Ближайшее повторение пропущено руководителем" });
    var next = NextOccurrence(template, skipped);
    if ((template.MaxOccurrences > 0 && template.OccurrencesCreated >= template.MaxOccurrences) ||
        (template.RepeatEndDate.HasValue && next.Date > template.RepeatEndDate.Value.Date))
    { template.RepeatCompleted = true; template.NextRun = null; }
    else template.NextRun = next;
    template.Updated = DateTime.Now;
    SaveTemplates();
    return Results.Ok(template);
});
app.MapPost("/api/templates/{id:guid}/recurrence/stop", (Guid id, string? user) =>
{
    if (User(user).Role != "manager") return Results.Forbid();
    var template = templates.FirstOrDefault(x => x.Id == id);
    if (template == null) return Results.NotFound();
    if (!template.RepeatEnabled || template.RepeatStopped || template.RepeatCompleted)
        return Results.BadRequest("Расписание уже остановлено или завершено.");
    template.RepeatStopped = true;
    template.NextRun = null;
    template.Updated = DateTime.Now;
    template.RecurrenceHistory.Add(new RecurrenceHistoryEntry { ScheduledFor = DateTime.Today, ProcessedAt = DateTime.Now, Action = "stopped", Details = "Расписание окончательно остановлено руководителем" });
    SaveTemplates();
    return Results.Ok(template);
});
app.MapPost("/api/templates/{id:guid}/recurrence/toggle", (Guid id, string? user) =>
{
    if (User(user).Role != "manager") return Results.Forbid();
    var template = templates.FirstOrDefault(x => x.Id == id);
    if (template == null) return Results.NotFound();
    if (!template.RepeatEnabled || template.RepeatStopped || template.RepeatCompleted) return Results.BadRequest("Это расписание уже остановлено или завершено.");
    template.RepeatPaused = !template.RepeatPaused;
    template.Updated = DateTime.Now;
    SaveTemplates();
    return Results.Ok(template);
});
app.MapDelete("/api/templates/{id:guid}", (Guid id, string? user) =>
{
    if (User(user).Role != "manager") return Results.Forbid();
    var template = templates.FirstOrDefault(x => x.Id == id);
    if (template == null) return Results.NotFound();
    templates.Remove(template);
    SaveTemplates();
    return Results.Ok(new { success = true });
});
app.MapGet("/api/notifications", (string? user) =>
{
    var current = User(user);
    var own = notifications.Where(x => x.RecipientLogin == current.Login)
        .OrderByDescending(x => x.Created).ToList();
    return Results.Ok(new { unread = own.Count(x => !x.Read), items = own });
});
app.MapPost("/api/notifications/{id:guid}/read", (Guid id, string? user) =>
{
    var current = User(user);
    var item = notifications.FirstOrDefault(x => x.Id == id && x.RecipientLogin == current.Login);
    if (item == null) return Results.NotFound();
    if (!item.Read) { item.Read = true; item.ReadAt = DateTime.Now; SaveNotifications(); }
    return Results.Ok(item);
});
app.MapPost("/api/notifications/read-all", (string? user) =>
{
    var current = User(user);
    var now = DateTime.Now;
    foreach (var item in notifications.Where(x => x.RecipientLogin == current.Login && !x.Read))
    { item.Read = true; item.ReadAt = now; }
    SaveNotifications();
    return Results.Ok(new { success = true });
});
app.MapGet("/api/tasks", (string? user) =>
{
    var current = User(user);
    var visible = tasks.OrderByDescending(x => x.Created)
        .Where(t => current.Role == "manager" || (!t.IsCancelled && t.Assignees.Contains(current.Login)));

    // Специалист получает только собственную часть задачи: без сроков,
    // запросов, отметок и истории других исполнителей.
    if (current.Role == "manager") return Results.Ok(visible);
    var personal = visible.Select(t => new TaskItem
    {
        Id = t.Id, No = t.No, Title = t.Title, Description = t.Description,
        Due = t.DueBy.GetValueOrDefault(current.Login, t.Due), Created = t.Created, CreatedBy = t.CreatedBy,
        Category = t.Category, Priority = t.Priority,
        Assignees = new List<string> { current.Login },
        Done = new List<string>(),
        Acknowledged = t.Acknowledged.Contains(current.Login) ? new List<string> { current.Login } : new List<string>(),
        Submitted = t.Submitted.Contains(current.Login) ? new List<string> { current.Login } : new List<string>(),
        Accepted = t.Accepted.Contains(current.Login) ? new List<string> { current.Login } : new List<string>(),
        Returned = t.Returned.Contains(current.Login) ? new List<string> { current.Login } : new List<string>(),
        ReviewNotes = t.ReviewNotes.TryGetValue(current.Login, out var ownNote) ? new Dictionary<string, string> { [current.Login] = ownNote } : new Dictionary<string, string>(),
        SubmissionFiles = t.SubmissionFiles.TryGetValue(current.Login, out var ownFiles) ? new Dictionary<string, List<SubmissionFile>> { [current.Login] = ownFiles.ToList() } : new Dictionary<string, List<SubmissionFile>>(),
        DueBy = t.DueBy.TryGetValue(current.Login, out var ownDue) ? new Dictionary<string, DateTime> { [current.Login] = ownDue } : new Dictionary<string, DateTime>(),
        Extensions = t.Extensions.Where(x => x.By == current.Login).ToList(),
        Extension = null,
        History = new List<string>()
    });
    return Results.Ok(personal);
});

app.MapPost("/api/tasks", (CreateTask request, string? user) =>
{
    if (User(user).Role != "manager") return Results.Forbid();
    if (string.IsNullOrWhiteSpace(request.Title) || request.Assignees == null ||
        request.Assignees.Count == 0 || request.Due == default)
        return Results.BadRequest("Заполните название, срок и исполнителей.");

    var assignees = request.Assignees.Distinct()
        .Where(login => users.Any(u => u.Login == login && u.Role == "specialist")).ToList();
    if (assignees.Count == 0) return Results.BadRequest("Выберите хотя бы одного специалиста.");

    var task = new TaskItem
    {
        Id = Guid.NewGuid(),
        No = tasks.Count == 0 ? 1 : tasks.Max(x => x.No) + 1,
        Title = request.Title.Trim(),
        Description = request.Description ?? "",
        Category = taskCategories.Contains(request.Category) ? request.Category! : "Прочее",
        Priority = taskPriorities.Contains(request.Priority) ? request.Priority! : "Обычный",
        Due = request.Due,
        Created = DateTime.Now,
        CreatedBy = User(user).Login,
        Assignees = assignees,
        DueBy = assignees.ToDictionary(x => x, _ => request.Due),
        History = new List<string>(),
        Events = new List<TaskEvent>()
    };
    AddEvent(task, "created", User(user).Login, $"Создана задача №{task.No}: {task.Title}");
    foreach (var assignee in assignees)
    {
        AddEvent(task, "assigned", User(user).Login, $"Назначен исполнитель: {DisplayName(assignee)}", assignee);
        Notify(task, assignee, "Новая задача", $"Вам назначена задача №{task.No}: {task.Title}");
    }
    tasks.Add(task);
    Save();
    Mail(task, "Новая задача", "Письмо в тестовом режиме записано как событие; Exchange не подключён.");
    return Results.Ok(task);
});

app.MapPut("/api/tasks/{id:guid}", (Guid id, EditTask request, string? user) =>
{
    var current = User(user);
    if (current.Role != "manager") return Results.Forbid();
    var task = tasks.FirstOrDefault(x => x.Id == id);
    if (task == null) return Results.NotFound();
    if (task.CreatedBy != current.Login) return Results.Forbid();
    if (task.IsCancelled) return Results.BadRequest("Отменённую задачу нельзя редактировать.");
    if (task.Assignees.Count > 0 && task.Assignees.All(x => task.Accepted.Contains(x)))
        return Results.BadRequest("Завершённую задачу нельзя редактировать.");
    if (string.IsNullOrWhiteSpace(request.Title) || request.Due == default)
        return Results.BadRequest("Укажите название и срок выполнения.");
    if (!taskCategories.Contains(request.Category) || !taskPriorities.Contains(request.Priority))
        return Results.BadRequest("Выберите допустимые категорию и приоритет.");

    var assignees = (request.Assignees ?? new List<string>()).Distinct()
        .Where(login => users.Any(u => u.Login == login && u.Role == "specialist")).ToList();
    if (assignees.Count == 0) return Results.BadRequest("Выберите хотя бы одного специалиста.");

    var previousAssignees = task.Assignees.ToList();
    var added = assignees.Except(previousAssignees).ToList();
    var removed = previousAssignees.Except(assignees).ToList();
    var changes = new List<string>();
    if (task.Title != request.Title.Trim()) changes.Add("изменено название");
    if (task.Description != (request.Description ?? "")) changes.Add("изменено описание");
    if (task.Category != request.Category) changes.Add("изменена категория");
    if (task.Priority != request.Priority) changes.Add("изменён приоритет");

    foreach (var login in removed)
    {
        foreach (var extension in task.Extensions.Where(x => x.By == login && x.State == "Ожидает решения"))
            extension.State = "Отозвано: исполнитель снят с задачи";
        Notify(task, login, "Вы сняты с задачи", $"Руководитель снял вас с задачи №{task.No}: {task.Title}");
        AddEvent(task, "assignee-removed", current.Login, $"Исполнитель {DisplayName(login)} снят с задачи", login);
    }
    foreach (var login in added)
    {
        task.Acknowledged.Remove(login);
        task.Submitted.Remove(login);
        task.Accepted.Remove(login);
        task.Returned.Remove(login);
        task.ReviewNotes.Remove(login);
        AddEvent(task, "assigned", current.Login, $"Назначен исполнитель: {DisplayName(login)}", login);
        Notify(task, login, "Новая задача", $"Вам назначена задача №{task.No}: {request.Title.Trim()}");
    }

    var dueChanges = new List<string>();
    foreach (var login in assignees)
    {
        var requestedDue = request.DueBy != null && request.DueBy.TryGetValue(login, out var individualDue) && individualDue != default
            ? individualDue : request.Due;
        var oldDue = task.DueBy.GetValueOrDefault(login, task.Due);
        if (oldDue.Date != requestedDue.Date) dueChanges.Add($"{DisplayName(login)}: {oldDue:dd.MM.yyyy} → {requestedDue:dd.MM.yyyy}");
        task.DueBy[login] = requestedDue;
    }

    if (dueChanges.Count > 0) changes.Add("изменены индивидуальные сроки");
    if (added.Count > 0) changes.Add("добавлены исполнители: " + string.Join(", ", added.Select(DisplayName)));
    if (removed.Count > 0) changes.Add("сняты исполнители: " + string.Join(", ", removed.Select(DisplayName)));

    task.Title = request.Title.Trim();
    task.Description = request.Description ?? "";
    task.Category = request.Category!;
    task.Priority = request.Priority!;
    task.Due = request.Due;
    task.Assignees = assignees;

    var changeDescription = changes.Count == 0 ? "Руководитель проверил и сохранил параметры задачи без изменений" : "Руководитель изменил задачу: " + string.Join("; ", changes);
    if (dueChanges.Count > 0) changeDescription += ". Новые сроки: " + string.Join("; ", dueChanges);
    AddEvent(task, "edited", current.Login, changeDescription);

    foreach (var login in assignees.Except(added))
    {
        var changedForPerson = changes.Count > 0;
        if (changedForPerson)
            Notify(task, login, "Задача изменена", $"Руководитель обновил задачу №{task.No}: {task.Title}. Проверьте описание и срок выполнения.");
    }

    Save();
    Mail(task, "Задача изменена", changeDescription, assignees);
    return Results.Ok(task);
});

app.MapPost("/api/tasks/{id:guid}/cancel", (Guid id, CancelTaskRequest request, string? user) =>
{
    var current = User(user);
    if (current.Role != "manager") return Results.Forbid();
    var task = tasks.FirstOrDefault(x => x.Id == id);
    if (task == null) return Results.NotFound();
    if (task.CreatedBy != current.Login) return Results.Forbid();
    if (task.IsCancelled) return Results.BadRequest("Задача уже отменена.");
    if (task.Assignees.Count > 0 && task.Assignees.All(x => task.Accepted.Contains(x)))
        return Results.BadRequest("Завершённую задачу нельзя отменить.");

    task.IsCancelled = true;
    task.CancelledAt = DateTime.Now;
    task.CancelledBy = current.Login;
    task.CancellationReason = string.IsNullOrWhiteSpace(request.Reason) ? "Не указана" : request.Reason.Trim();
    foreach (var extension in task.Extensions.Where(x => x.State == "Ожидает решения"))
        extension.State = "Отменено: задача отменена";
    AddEvent(task, "cancelled", current.Login, $"Задача отменена. Причина: {task.CancellationReason}");
    foreach (var login in task.Assignees)
        Notify(task, login, "Задача отменена", $"Руководитель отменил задачу №{task.No}: {task.Title}. Причина: {task.CancellationReason}");
    Save();
    Mail(task, "Задача отменена", $"Причина отмены: {task.CancellationReason}");
    return Results.Ok(task);
});

app.MapPost("/api/tasks/{id:guid}/acknowledge", (Guid id, string? user) =>
{
    var current = User(user);
    var task = tasks.FirstOrDefault(x => x.Id == id);
    if (task == null) return Results.NotFound();
    if (task.IsCancelled) return Results.BadRequest("Задача отменена. Действия по ней недоступны.");
    if (current.Role != "specialist" || !task.Assignees.Contains(current.Login)) return Results.Forbid();
    if (task.Accepted.Contains(current.Login) || task.Submitted.Contains(current.Login))
        return Results.BadRequest("По этой задаче уже передан или принят результат.");
    if (!task.Acknowledged.Contains(current.Login))
    {
        task.Acknowledged.Add(current.Login);
        AddEvent(task, "acknowledged", current.Login, "Принял задачу к исполнению", current.Login);
        Notify(task, "manager", "Исполнитель принял задачу", $"{current.Name} принял задачу №{task.No} к исполнению");
        Save();
        Mail(task, "Задача принята к исполнению", $"{current.Name} подтвердил получение задачи №{task.No} и приступил к работе.", new[] { "manager@example.local" });
    }
    return Results.Ok(task);
});

app.MapPost("/api/tasks/{id:guid}/complete", async (Guid id, HttpRequest httpRequest, string? user) =>
{
    var task = tasks.FirstOrDefault(x => x.Id == id);
    var current = User(user);
    if (task == null) return Results.NotFound();
    if (task.IsCancelled) return Results.BadRequest("Задача отменена. Действия по ней недоступны.");
    if (!task.Assignees.Contains(current.Login) || current.Role != "specialist") return Results.Forbid();
    if (!task.Acknowledged.Contains(current.Login)) return Results.BadRequest("Сначала подтвердите получение задачи кнопкой «Принять к исполнению».");
    if (task.Accepted.Contains(current.Login)) return Results.BadRequest("Руководитель уже принял выполнение этой задачи.");
    if (task.Submitted.Contains(current.Login)) return Results.BadRequest("Задача уже передана руководителю на проверку.");

    var form = await httpRequest.ReadFormAsync();
    var comment = form["comment"].ToString();
    var uploads = form.Files;
    var existingFiles = task.SubmissionFiles.TryGetValue(current.Login, out var previousFiles) ? previousFiles : new List<SubmissionFile>();
    var allowedExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".pdf", ".doc", ".docx", ".xls", ".xlsx",
        ".ppt", ".pptx", ".jpg", ".jpeg", ".png", ".txt"
    };

    var invalidFile = uploads.FirstOrDefault(f =>
        !allowedExtensions.Contains(Path.GetExtension(Path.GetFileName(f.FileName))));

    if (invalidFile != null)
        return Results.BadRequest($"Недопустимый тип файла: {Path.GetFileName(invalidFile.FileName)}. Разрешены PDF, Word, Excel, PowerPoint, JPG, PNG и TXT.");
    if (existingFiles.Count + uploads.Count > 10) return Results.BadRequest("Общее количество вложений не должно превышать 10.");
    if (uploads.Any(f => f.Length > 20 * 1024 * 1024)) return Results.BadRequest("Размер одного файла не должен превышать 20 МБ.");
    if (existingFiles.Sum(f => f.Size) + uploads.Sum(f => f.Length) > 25 * 1024 * 1024) return Results.BadRequest("Общий размер вложений не должен превышать 25 МБ.");

    var savedFiles = new List<SubmissionFile>();
    var filesDir = Path.Combine(dataDir, "TaskFiles", task.Id.ToString("N"), current.Login);
    Directory.CreateDirectory(filesDir);
    foreach (var file in uploads)
    {
        if (file.Length == 0) continue;
        var idForFile = Guid.NewGuid();
        var extension = Path.GetExtension(Path.GetFileName(file.FileName));
        if (!Regex.IsMatch(extension, @"^\.[a-zA-Z0-9]{1,10}$")) extension = "";
        var storedName = idForFile.ToString("N") + extension;
        var fullPath = Path.Combine(filesDir, storedName);
        await using (var stream = File.Create(fullPath))
            await file.CopyToAsync(stream);
        savedFiles.Add(new SubmissionFile
        {
            Id = idForFile,
            OriginalName = Path.GetFileName(file.FileName),
            StoredName = storedName,
            ContentType = GetUploadContentType(extension),
            Size = file.Length,
            UploadedAt = DateTime.Now
        });
    }

    existingFiles.AddRange(savedFiles);
    task.SubmissionFiles[current.Login] = existingFiles;
    var totalFilesCount = existingFiles.Count;
    task.Submitted.Add(current.Login);
    task.Returned.Remove(current.Login);
    AddEvent(task, "submitted", current.Login, $"Передал результат на проверку. Комментарий: {(string.IsNullOrWhiteSpace(comment) ? "не указан" : comment)}. Приложено файлов: {totalFilesCount}", current.Login);
    Notify(task, "manager", "Результат ожидает проверки", $"{current.Name} передал результат по задаче №{task.No} на проверку");
    Save();
    Mail(task, "Результат задачи передан на проверку", $"{current.Name} передал задачу на проверку руководителю. Комментарий: {comment}. Приложено файлов: {totalFilesCount}.", new[] { "manager@example.local" });
    return Results.Ok(task);
});

app.MapGet("/api/tasks/{id:guid}/files/{login}/{fileId:guid}", (Guid id, string login, Guid fileId, string? user) =>
{
    var current = User(user);
    var task = tasks.FirstOrDefault(x => x.Id == id);
    if (task == null) return Results.NotFound();
    if (current.Role != "manager" && (current.Role != "specialist" || current.Login != login || !task.Assignees.Contains(current.Login)))
        return Results.Forbid();
    if (!task.SubmissionFiles.TryGetValue(login, out var files)) return Results.NotFound();
    var file = files.FirstOrDefault(x => x.Id == fileId);
    if (file == null) return Results.NotFound();
    var fullPath = Path.Combine(dataDir, "TaskFiles", task.Id.ToString("N"), login, file.StoredName);
    if (!File.Exists(fullPath)) return Results.NotFound("Файл не найден на сервере.");
    return Results.File(fullPath, file.ContentType, file.OriginalName);
});

app.MapDelete("/api/tasks/{id:guid}/files/{login}/{fileId:guid}", (Guid id, string login, Guid fileId, string? user) =>
{
    var current = User(user);
    var task = tasks.FirstOrDefault(x => x.Id == id);
    if (task == null) return Results.NotFound();

    if (!task.Assignees.Contains(login))
        return Results.BadRequest("Указанный исполнитель не назначен на эту задачу.");

    if (current.Role != "specialist" || current.Login != login)
        return Results.Forbid();

    if (!task.Returned.Contains(login) || task.Submitted.Contains(login) || task.Accepted.Contains(login))
        return Results.BadRequest("Управлять вложениями можно только после возврата задачи на доработку.");

    if (!task.SubmissionFiles.TryGetValue(login, out var files))
        return Results.NotFound("Вложения не найдены.");

    var file = files.FirstOrDefault(x => x.Id == fileId);
    if (file == null) return Results.NotFound("Файл не найден.");

    if (string.IsNullOrWhiteSpace(file.StoredName) ||
        Path.GetFileName(file.StoredName) != file.StoredName)
        return Results.BadRequest("Некорректное имя файла.");

    var filesDir = Path.GetFullPath(Path.Combine(dataDir, "TaskFiles", task.Id.ToString("N"), login));
    var fullPath = Path.GetFullPath(Path.Combine(filesDir, file.StoredName));

    if (!fullPath.StartsWith(filesDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        return Results.BadRequest("Недопустимый путь к файлу.");

    if (File.Exists(fullPath))
        File.Delete(fullPath);

    files.Remove(file);

    if (files.Count == 0)
        task.SubmissionFiles.Remove(login);

    AddEvent(task, "file-deleted", current.Login,
        $"Удалил вложение «{file.OriginalName}» исполнителя {DisplayName(login)}",
        login);

    Save();
    return Results.Ok(new { message = "Вложение удалено." });
});
app.MapPut("/api/tasks/{id:guid}/files/{login}/{fileId:guid}", async (Guid id, string login, Guid fileId, HttpRequest httpRequest, string? user) =>
{
    var current = User(user);
    var task = tasks.FirstOrDefault(x => x.Id == id);
    if (task == null) return Results.NotFound();
    if (current.Role != "specialist" || current.Login != login) return Results.Forbid();
    if (!task.Assignees.Contains(login)) return Results.BadRequest("Исполнитель не назначен на эту задачу.");
    if (task.IsCancelled || !task.Returned.Contains(login) || task.Submitted.Contains(login) || task.Accepted.Contains(login))
        return Results.BadRequest("Заменять вложения можно только после возврата задачи на доработку.");

    if (!task.SubmissionFiles.TryGetValue(login, out var files))
        return Results.NotFound("Вложения не найдены.");

    var file = files.FirstOrDefault(x => x.Id == fileId);
    if (file == null) return Results.NotFound("Файл не найден.");

    var form = await httpRequest.ReadFormAsync();
    if (form.Files.Count != 1) return Results.BadRequest("Выберите один файл для замены.");

    var upload = form.Files[0];
    if (upload.Length <= 0) return Results.BadRequest("Выбран пустой файл.");
    if (upload.Length > 20 * 1024 * 1024) return Results.BadRequest("Размер файла не должен превышать 20 МБ.");

    var extension = Path.GetExtension(Path.GetFileName(upload.FileName));
    var allowedExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".pdf", ".doc", ".docx", ".xls", ".xlsx",
        ".ppt", ".pptx", ".jpg", ".jpeg", ".png", ".txt"
    };
    if (!allowedExtensions.Contains(extension))
        return Results.BadRequest("Недопустимый тип файла.");

    if (string.IsNullOrWhiteSpace(file.StoredName) || Path.GetFileName(file.StoredName) != file.StoredName)
        return Results.BadRequest("Некорректное имя существующего файла.");

    var filesDir = Path.GetFullPath(Path.Combine(dataDir, "TaskFiles", task.Id.ToString("N"), login));
    var oldPath = Path.GetFullPath(Path.Combine(filesDir, file.StoredName));
    if (!oldPath.StartsWith(filesDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        return Results.BadRequest("Недопустимый путь к существующему файлу.");

    Directory.CreateDirectory(filesDir);
    var newStoredName = Guid.NewGuid().ToString("N") + extension;
    var newPath = Path.Combine(filesDir, newStoredName);

    await using (var stream = File.Create(newPath))
        await upload.CopyToAsync(stream);

    var oldName = file.OriginalName;
    try
    {
        if (File.Exists(oldPath)) File.Delete(oldPath);
    }
    catch
    {
        if (File.Exists(newPath)) File.Delete(newPath);
        return Results.Problem("Не удалось заменить существующий файл. Старое вложение сохранено.");
    }

    file.OriginalName = Path.GetFileName(upload.FileName);
    file.StoredName = newStoredName;
    file.ContentType = GetUploadContentType(extension);
    file.Size = upload.Length;
    file.UploadedAt = DateTime.Now;

    AddEvent(task, "file-replaced", current.Login,
        $"Заменил вложение «{oldName}» на «{file.OriginalName}»",
        login);

    Save();
    return Results.Ok(new { message = "Вложение заменено." });
});
app.MapPost("/api/tasks/{id:guid}/accept/{login}", (Guid id, string login, string? user) =>
{
    if (User(user).Role != "manager") return Results.Forbid();
    var task = tasks.FirstOrDefault(x => x.Id == id);
    if (task == null) return Results.NotFound();
    if (task.IsCancelled) return Results.BadRequest("Задача отменена. Действия по ней недоступны.");
    if (!task.Assignees.Contains(login) || !task.Submitted.Contains(login)) return Results.BadRequest("Нет результата этого специалиста, ожидающего проверки.");
    task.Submitted.Remove(login);
    task.Returned.Remove(login);
    if (!task.Accepted.Contains(login)) task.Accepted.Add(login);
    AddEvent(task, "accepted", User(user).Login, $"Принял результат работы специалиста {DisplayName(login)}", login);
    Notify(task, login, "Результат принят", $"Руководитель принял ваш результат по задаче №{task.No}");
    Save();
    Mail(task, "Результат работы принят", $"Руководитель принял результат по задаче №{task.No}.", new[] { users.First(x => x.Login == login).Email });
    return Results.Ok(task);
});

app.MapPost("/api/tasks/{id:guid}/return/{login}", (Guid id, string login, ReviewRequest request, string? user) =>
{
    if (User(user).Role != "manager") return Results.Forbid();
    var task = tasks.FirstOrDefault(x => x.Id == id);
    if (task == null) return Results.NotFound();
    if (task.IsCancelled) return Results.BadRequest("Задача отменена. Действия по ней недоступны.");
    if (!task.Assignees.Contains(login) || !task.Submitted.Contains(login)) return Results.BadRequest("Нет результата этого специалиста, ожидающего проверки.");
    task.Submitted.Remove(login);
    task.Accepted.Remove(login);
    task.Returned.Add(login);
    task.ReviewNotes[login] = request.Comment ?? "";
    AddEvent(task, "returned", User(user).Login, $"Вернул результат специалиста {DisplayName(login)} на доработку. Замечания: {(string.IsNullOrWhiteSpace(request.Comment) ? "не указаны" : request.Comment)}", login);
    Notify(task, login, "Результат возвращён на доработку", $"Задача №{task.No}. Замечания: {(string.IsNullOrWhiteSpace(request.Comment) ? "не указаны" : request.Comment)}");
    Save();
    Mail(task, "Результат возвращён на доработку", $"Результат по задаче №{task.No} возвращён на доработку. Комментарий: {request.Comment}", new[] { users.First(x => x.Login == login).Email });
    return Results.Ok(task);
});

app.MapPost("/api/tasks/{id:guid}/extend", (Guid id, ExtendRequest request, string? user) =>
{
    var task = tasks.FirstOrDefault(x => x.Id == id);
    var current = User(user);
    if (task == null) return Results.NotFound();
    if (task.IsCancelled) return Results.BadRequest("Задача отменена. Действия по ней недоступны.");
    if (!task.Assignees.Contains(current.Login) || current.Role != "specialist") return Results.Forbid();
    if (request.Date == default) return Results.BadRequest("Укажите новую дату.");
    if (task.Submitted.Contains(current.Login) || task.Accepted.Contains(current.Login)) return Results.BadRequest("Нельзя менять срок после передачи результата на проверку или его принятия.");
    var currentDue = task.DueBy.GetValueOrDefault(current.Login, task.Due);
    if (request.Date.Date <= currentDue.Date) return Results.BadRequest("Новая дата должна быть позже текущего срока.");
    if (task.Extensions.Any(x => x.By == current.Login && x.State == "Ожидает решения"))
        return Results.BadRequest("Ваш запрос уже ожидает решения руководителя.");

    var extension = new ExtensionRequest
    {
        Id = Guid.NewGuid(),
        By = current.Login,
        Date = request.Date,
        Reason = request.Reason ?? "",
        State = "Ожидает решения"
    };
    task.Extensions.Add(extension);
    AddEvent(task, "extension-requested", current.Login, $"Запросил продление срока до {request.Date:dd.MM.yyyy}. Причина: {(string.IsNullOrWhiteSpace(extension.Reason) ? "не указана" : extension.Reason)}", current.Login);
    Notify(task, "manager", "Запрос продления срока", $"{current.Name} просит продлить задачу №{task.No} до {request.Date:dd.MM.yyyy}");
    Save();
    Mail(task, "Запрос продления срока", $"{current.Name} просит продлить срок до {request.Date:dd.MM.yyyy}. Причина: {extension.Reason}", new[] { "manager@example.local" });
    return Results.Ok(task);
});

app.MapPost("/api/tasks/{id:guid}/decision/{login}", (Guid id, string login, DecisionRequest request, string? user) =>
{
    if (User(user).Role != "manager") return Results.Forbid();
    var task = tasks.FirstOrDefault(x => x.Id == id);
    if (task == null) return Results.NotFound();
    if (!task.Assignees.Contains(login)) return Results.BadRequest("Специалист не назначен на эту задачу.");
    if (task.IsCancelled) return Results.BadRequest("Задача отменена. Действия по ней недоступны.");
    var extension = task.Extensions.LastOrDefault(x => x.By == login && x.State == "Ожидает решения");
    if (extension == null) return Results.NotFound("Ожидающий запрос этого специалиста не найден.");
    if (request.Approve)
    {
        task.DueBy[login] = extension.Date;
        extension.State = "Согласовано";
    }
    else
    {
        extension.State = "Отклонено";
    }
    AddEvent(task, request.Approve ? "extension-approved" : "extension-rejected", User(user).Login, $"{(request.Approve ? "Согласовал" : "Отклонил")} запрос на продление срока специалиста {DisplayName(login)} до {extension.Date:dd.MM.yyyy}", login);
    Notify(task, login, request.Approve ? "Срок задачи продлён" : "Запрос продления отклонён", request.Approve ? $"Руководитель согласовал новый срок задачи №{task.No}: {extension.Date:dd.MM.yyyy}" : $"Руководитель отклонил запрос на продление задачи №{task.No}");
    Save();
    Mail(task, "Решение по продлению срока", $"{DisplayName(login)}: {extension.State}.", new[] { users.First(x => x.Login == login).Email });
    return Results.Ok(task);
});

app.MapGet("/api/tasks/{id:guid}/history", (Guid id, string? user) =>
{
    var current = User(user);
    var task = tasks.FirstOrDefault(x => x.Id == id);
    if (task == null) return Results.NotFound();
    if (current.Role != "manager" && (current.Role != "specialist" || !task.Assignees.Contains(current.Login))) return Results.Forbid();

    var events = current.Role == "manager"
        ? task.Events.OrderBy(x => x.Date).ToList()
        : task.Events.Where(x => x.TargetLogin == null || x.TargetLogin == current.Login || x.ActorLogin == current.Login).OrderBy(x => x.Date).ToList();
    // Старые текстовые записи доступны руководителю; для специалистов они не показываются,
    // поскольку в них нет данных, позволяющих надёжно определить адресата события.
    return Results.Ok(new { legacy = current.Role == "manager" ? task.History : new List<string>(), events });
});

app.MapGet("/api/analytics", (DateTime? from, DateTime? to, string? assignee, string? status, string? category, string? priority, string? user) =>
{
    if (User(user).Role != "manager") return Results.Forbid();
    if (from.HasValue && to.HasValue && from.Value.Date > to.Value.Date)
        return Results.BadRequest("Начало периода не может быть позже его окончания.");
    return Results.Ok(BuildAnalytics(from, to, assignee, status, category, priority));
});
app.MapGet("/api/analytics/export", (DateTime? from, DateTime? to, string? assignee, string? status, string? category, string? priority, string? user) =>
{
    if (User(user).Role != "manager") return Results.Forbid();
    if (from.HasValue && to.HasValue && from.Value.Date > to.Value.Date)
        return Results.BadRequest("Начало периода не может быть позже его окончания.");
    var report = BuildAnalytics(from, to, assignee, status, category, priority);
    var bytes = BuildExcel(report);
    return Results.File(bytes, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", $"TaskRegistry_report_{DateTime.Now:yyyyMMdd_HHmm}.xlsx");
});
app.MapGet("/api/analytics/export/powerpoint", (DateTime? from, DateTime? to, string? assignee, string? status, string? category, string? priority, string? user) =>
{
    if (User(user).Role != "manager") return Results.Forbid();
    if (from.HasValue && to.HasValue && from.Value.Date > to.Value.Date)
        return Results.BadRequest("Начало периода не может быть позже его окончания.");
    var report = BuildAnalytics(from, to, assignee, status, category, priority);
    var bytes = BuildPowerPoint(report);
    return Results.File(bytes, "application/vnd.openxmlformats-officedocument.presentationml.presentation", $"TaskRegistry_report_{DateTime.Now:yyyyMMdd_HHmm}.pptx");
});
app.MapGet("/api/mail", () => User(null).Role == "manager" ? Results.Text(File.Exists(mailPath) ? File.ReadAllText(mailPath) : "Пока уведомлений нет.") : Results.Forbid());
var recurrenceTimer = new System.Threading.Timer(_ =>
{
    try { ProcessRecurringSchedules(); }
    catch (Exception ex) { app.Logger.LogError(ex, "Ошибка обработки повторяющихся задач"); }
}, null, TimeSpan.Zero, TimeSpan.FromMinutes(1));
app.Lifetime.ApplicationStopping.Register(() => recurrenceTimer.Dispose());

app.Run();

AnalyticsReport BuildAnalytics(DateTime? from, DateTime? to, string? assignee, string? status, string? category = null, string? priority = null)
{
    var today = DateTime.Today;
    var periodFrom = from?.Date ?? new DateTime(today.Year, today.Month, 1);
    var periodTo = to?.Date ?? today;
    var selected = tasks.Where(t => !t.IsCancelled && t.Created.Date >= periodFrom && t.Created.Date <= periodTo).ToList();
    if (!string.IsNullOrWhiteSpace(assignee) && assignee != "all")
        selected = selected.Where(t => t.Assignees.Contains(assignee)).ToList();
    if (!string.IsNullOrWhiteSpace(category) && category != "all")
        selected = selected.Where(t => t.Category == category).ToList();
    if (!string.IsNullOrWhiteSpace(priority) && priority != "all")
        selected = selected.Where(t => t.Priority == priority).ToList();

    string AssignmentState(TaskItem task, string login)
    {
        if (task.Accepted.Contains(login)) return "done";
        if (task.Submitted.Contains(login)) return "review";
        var due = task.DueBy.GetValueOrDefault(login, task.Due);
        if (due != default && due.Date < today) return "overdue";
        return "active";
    }
    string TaskState(TaskItem task)
    {
        if (task.Assignees.Count > 0 && task.Assignees.All(x => task.Accepted.Contains(x))) return "done";
        if (task.Assignees.Any(x => task.Submitted.Contains(x))) return "review";
        if (task.Assignees.Any(x => AssignmentState(task, x) == "overdue")) return "overdue";
        return "active";
    }
    if (!string.IsNullOrWhiteSpace(status) && status != "all")
    {
        selected = selected.Where(t =>
        {
            var state = !string.IsNullOrWhiteSpace(assignee) && assignee != "all" && t.Assignees.Contains(assignee)
                ? AssignmentState(t, assignee) : TaskState(t);
            return state == status;
        }).ToList();
    }

    DateTime? CompletionDate(TaskItem task)
    {
        if (task.Assignees.Count == 0 || !task.Assignees.All(x => task.Accepted.Contains(x))) return null;
        var dates = task.Assignees.Select(login => task.Events
            .Where(e => e.Type == "accepted" && e.TargetLogin == login)
            .OrderByDescending(e => e.Date).Select(e => (DateTime?)e.Date).FirstOrDefault()).ToList();
        if (dates.Any(x => !x.HasValue)) return null;
        return dates.Max();
    }
    double? AssignmentDuration(TaskItem task, string login)
    {
        var acceptedAt = task.Events.Where(e => e.Type == "accepted" && e.TargetLogin == login)
            .OrderByDescending(e => e.Date).Select(e => (DateTime?)e.Date).FirstOrDefault();
        if (!acceptedAt.HasValue) return null;
        var acknowledgedAt = task.Events.Where(e => e.TargetLogin == login && e.Type == "acknowledged")
            .OrderBy(e => e.Date).Select(e => (DateTime?)e.Date).FirstOrDefault();
        var assignedAt = task.Events.Where(e => e.TargetLogin == login && e.Type == "assigned")
            .OrderBy(e => e.Date).Select(e => (DateTime?)e.Date).FirstOrDefault();
        var startedAt = acknowledgedAt ?? assignedAt ?? task.Created;
        return Math.Max(0, (acceptedAt.Value - startedAt).TotalDays);
    }

    var assignmentPairs = selected.SelectMany(t => t.Assignees.Select(login => (Task: t, Login: login))).ToList();
    var acceptedAssignments = assignmentPairs.Count(x => x.Task.Accepted.Contains(x.Login));
    var reviewAssignments = assignmentPairs.Count(x => x.Task.Submitted.Contains(x.Login));
    var overdueAssignments = assignmentPairs.Count(x => AssignmentState(x.Task, x.Login) == "overdue");
    var durations = assignmentPairs.Select(x => AssignmentDuration(x.Task, x.Login)).Where(x => x.HasValue).Select(x => x!.Value).ToList();
    var returnedEvents = selected.SelectMany(t => t.Events.Where(e => e.Type == "returned" && e.Date.Date >= periodFrom && e.Date.Date <= periodTo)).ToList();

    var assigneeRows = assignmentPairs.GroupBy(x => x.Login).Select(group =>
    {
        var pairs = group.ToList();
        var ownDurations = pairs.Select(x => AssignmentDuration(x.Task, x.Login)).Where(x => x.HasValue).Select(x => x!.Value).ToList();
        var accepted = pairs.Count(x => x.Task.Accepted.Contains(x.Login));
        return new AssigneeAnalytics
        {
            Login = group.Key,
            Name = DisplayName(group.Key),
            Assignments = pairs.Count,
            Accepted = accepted,
            OnReview = pairs.Count(x => x.Task.Submitted.Contains(x.Login)),
            Overdue = pairs.Count(x => AssignmentState(x.Task, x.Login) == "overdue"),
            Returns = pairs.Sum(x => x.Task.Events.Count(e => e.Type == "returned" && e.TargetLogin == x.Login && e.Date.Date >= periodFrom && e.Date.Date <= periodTo)),
            CompletionRate = pairs.Count == 0 ? 0 : Math.Round(accepted * 100.0 / pairs.Count, 1),
            AverageDays = ownDurations.Count == 0 ? null : Math.Round(ownDurations.Average(), 1)
        };
    }).OrderByDescending(x => x.Assignments).ThenBy(x => x.Name).ToList();

    var monthRows = new List<MonthlyAnalytics>();
    var month = new DateTime(periodFrom.Year, periodFrom.Month, 1);
    var lastMonth = new DateTime(periodTo.Year, periodTo.Month, 1);
    while (month <= lastMonth)
    {
        var next = month.AddMonths(1);
        monthRows.Add(new MonthlyAnalytics
        {
            Month = month.ToString("MM.yyyy"),
            Created = selected.Count(t => t.Created >= month && t.Created < next),
            Completed = selected.Count(t => CompletionDate(t) is DateTime completed && completed >= month && completed < next)
        });
        month = next;
    }

    var taskRows = selected.OrderBy(x => x.No).Select(t => new TaskAnalyticsRow
    {
        No = t.No,
        Title = t.Title,
        Category = t.Category,
        Priority = t.Priority,
        Created = t.Created,
        Due = !string.IsNullOrWhiteSpace(assignee) && assignee != "all" && t.Assignees.Contains(assignee)
            ? t.DueBy.GetValueOrDefault(assignee, t.Due)
            : t.Assignees.Count == 0 ? t.Due : t.Assignees.Select(login => t.DueBy.GetValueOrDefault(login, t.Due)).DefaultIfEmpty(t.Due).Max(),
        Status = (!string.IsNullOrWhiteSpace(assignee) && assignee != "all" && t.Assignees.Contains(assignee) ? AssignmentState(t, assignee) : TaskState(t)) switch { "done" => "Завершена", "review" => "На проверке", "overdue" => "Просрочена", _ => "В работе" },
        Assignees = string.Join(", ", t.Assignees.Select(DisplayName)),
        AssignmentCount = t.Assignees.Count,
        AcceptedCount = t.Assignees.Count(login => t.Accepted.Contains(login))
    }).ToList();

    return new AnalyticsReport
    {
        From = periodFrom,
        To = periodTo,
        Summary = new AnalyticsSummary
        {
            Tasks = selected.Count,
            CompletedTasks = selected.Count(t => TaskState(t) == "done"),
            ActiveTasks = selected.Count(t => TaskState(t) == "active"),
            OverdueTasks = selected.Count(t => TaskState(t) == "overdue"),
            ReviewTasks = selected.Count(t => TaskState(t) == "review"),
            Assignments = assignmentPairs.Count,
            AcceptedAssignments = acceptedAssignments,
            ReviewAssignments = reviewAssignments,
            OverdueAssignments = overdueAssignments,
            Returns = returnedEvents.Count,
            AverageDays = durations.Count == 0 ? null : Math.Round(durations.Average(), 1)
        },
        Assignees = assigneeRows,
        Monthly = monthRows,
        TaskRows = taskRows
    };
}


byte[] BuildPowerPoint(AnalyticsReport report)
{
    XNamespace p = "http://schemas.openxmlformats.org/presentationml/2006/main";
    XNamespace a = "http://schemas.openxmlformats.org/drawingml/2006/main";
    XNamespace r = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    XNamespace rel = "http://schemas.openxmlformats.org/package/2006/relationships";
    XNamespace ct = "http://schemas.openxmlformats.org/package/2006/content-types";
    const long W = 12192000, H = 6858000;
    int shapeId = 2;
    var shapes = new List<XElement>();
    XElement Text(string value, long x, long y, long cx, long cy, int size, string color = "243247", bool bold = false, string align = "l")
    {
        var id = shapeId++;
        return new XElement(p + "sp",
            new XElement(p + "nvSpPr", new XElement(p + "cNvPr", new XAttribute("id", id), new XAttribute("name", "Text " + id)), new XElement(p + "cNvSpPr"), new XElement(p + "nvPr")),
            new XElement(p + "spPr", new XElement(a + "xfrm", new XElement(a + "off", new XAttribute("x", x), new XAttribute("y", y)), new XElement(a + "ext", new XAttribute("cx", cx), new XAttribute("cy", cy))), new XElement(a + "prstGeom", new XAttribute("prst", "rect"), new XElement(a + "avLst")), new XElement(a + "noFill"), new XElement(a + "ln", new XElement(a + "noFill"))),
            new XElement(p + "txBody", new XElement(a + "bodyPr", new XAttribute("wrap", "square"), new XAttribute("anchor", "ctr")), new XElement(a + "lstStyle"),
                new XElement(a + "p", new XElement(a + "pPr", new XAttribute("algn", align)),
                    new XElement(a + "r", new XElement(a + "rPr", new XAttribute("lang", "ru-RU"), new XAttribute("sz", size), new XAttribute("b", bold ? 1 : 0), new XElement(a + "solidFill", new XElement(a + "srgbClr", new XAttribute("val", color))), new XElement(a + "latin", new XAttribute("typeface", "Arial"))), new XElement(a + "t", value)),
                    new XElement(a + "endParaRPr", new XAttribute("lang", "ru-RU")))));
    }
    XElement Rect(long x, long y, long cx, long cy, string color)
    {
        var id = shapeId++;
        return new XElement(p + "sp",
            new XElement(p + "nvSpPr", new XElement(p + "cNvPr", new XAttribute("id", id), new XAttribute("name", "Shape " + id)), new XElement(p + "cNvSpPr"), new XElement(p + "nvPr")),
            new XElement(p + "spPr", new XElement(a + "xfrm", new XElement(a + "off", new XAttribute("x", x), new XAttribute("y", y)), new XElement(a + "ext", new XAttribute("cx", cx), new XAttribute("cy", cy))), new XElement(a + "prstGeom", new XAttribute("prst", "rect"), new XElement(a + "avLst")), new XElement(a + "solidFill", new XElement(a + "srgbClr", new XAttribute("val", color))), new XElement(a + "ln", new XElement(a + "noFill"))));
    }
    XElement GroupTree(bool includeShapes = true) => new XElement(p + "spTree",
        new XElement(p + "nvGrpSpPr", new XElement(p + "cNvPr", new XAttribute("id", 1), new XAttribute("name", "")), new XElement(p + "cNvGrpSpPr"), new XElement(p + "nvPr")),
        new XElement(p + "grpSpPr", new XElement(a + "xfrm", new XElement(a + "off", new XAttribute("x", 0), new XAttribute("y", 0)), new XElement(a + "ext", new XAttribute("cx", 0), new XAttribute("cy", 0)), new XElement(a + "chOff", new XAttribute("x", 0), new XAttribute("y", 0)), new XElement(a + "chExt", new XAttribute("cx", 0), new XAttribute("cy", 0)))),
        includeShapes ? (object)shapes : Enumerable.Empty<XElement>());
    string F(int n) => n.ToString(System.Globalization.CultureInfo.InvariantCulture);
    var s = report.Summary;
    shapes.Add(Rect(0, 0, W, H, "F5F7FA"));
    shapes.Add(Text("ОТЧЁТ ПО ЗАДАЧАМ СЛУЖБЫ ОТ", 420000, 220000, 11200000, 480000, 2500, "18324B", true));
    shapes.Add(Text($"Период: {report.From:dd.MM.yyyy} — {report.To:dd.MM.yyyy}", 430000, 720000, 11000000, 300000, 1200, "637386"));
    var kpis = new[] {
        ("Всего задач", s.Tasks, "2F6F9F"),
        ("Завершено", s.CompletedTasks, "26966A"),
        ("В работе", s.ActiveTasks, "4388C5"),
        ("На проверке", s.ReviewTasks, "D99A32"),
        ("Просрочено", s.OverdueTasks, "D45B57")
    };
    long cardY = 1250000, cardW = 2110000, cardGap = 110000;
    for (int i = 0; i < kpis.Length; i++)
    {
        long x = 420000 + i * (cardW + cardGap);
        shapes.Add(Rect(x, cardY, cardW, 1050000, "FFFFFF"));
        shapes.Add(Rect(x, cardY, 45000, 1050000, kpis[i].Item3));
        shapes.Add(Text(kpis[i].Item1, x + 150000, cardY + 120000, cardW - 220000, 250000, 1100, "637386"));
        shapes.Add(Text(F(kpis[i].Item2), x + 150000, cardY + 430000, cardW - 220000, 450000, 2500, "243247", true));
    }
    shapes.Add(Text("РАСПРЕДЕЛЕНИЕ ЗАДАЧ", 450000, 2600000, 5300000, 360000, 1500, "18324B", true));
    var statuses = new[] { ("Завершено", s.CompletedTasks, "26966A"), ("В работе", s.ActiveTasks, "4388C5"), ("На проверке", s.ReviewTasks, "D99A32"), ("Просрочено", s.OverdueTasks, "D45B57") };
    int maxStatus = Math.Max(1, statuses.Max(x => x.Item2));
    for (int i = 0; i < statuses.Length; i++)
    {
        long y = 3100000 + i * 570000;
        shapes.Add(Text(statuses[i].Item1, 470000, y, 1500000, 280000, 1050, "39495B"));
        shapes.Add(Rect(2050000, y + 50000, 3000000, 170000, "E4EAF0"));
        if (statuses[i].Item2 > 0) shapes.Add(Rect(2050000, y + 50000, Math.Max(50000, 3000000L * statuses[i].Item2 / maxStatus), 170000, statuses[i].Item3));
        shapes.Add(Text(F(statuses[i].Item2), 5200000, y, 450000, 280000, 1050, "243247", true));
    }
    shapes.Add(Text("ИСПОЛНИТЕЛИ", 7000000, 2600000, 4500000, 360000, 1500, "18324B", true));
    var people = report.Assignees.OrderByDescending(x => x.CompletionRate).Take(5).ToList();
    if (people.Count == 0) shapes.Add(Text("Нет данных по исполнителям", 7050000, 3150000, 4200000, 350000, 1100, "637386"));
    for (int i = 0; i < people.Count; i++)
    {
        var person = people[i];
        long y = 3100000 + i * 620000;
        shapes.Add(Text(person.Name, 7050000, y, 2700000, 250000, 950, "39495B", true));
        shapes.Add(Text($"{person.CompletionRate:0.#}%  ({person.Accepted}/{person.Assignments})", 9900000, y, 1800000, 250000, 900, "637386", false, "r"));
        shapes.Add(Rect(7050000, y + 300000, 4550000, 130000, "E4EAF0"));
        if (person.CompletionRate > 0) shapes.Add(Rect(7050000, y + 300000, (long)(4550000 * Math.Clamp(person.CompletionRate, 0, 100) / 100), 130000, "4388C5"));
    }
    shapes.Add(Text($"Поручений: {s.Assignments}    Принято: {s.AcceptedAssignments}    Возвраты: {s.Returns}    Среднее время: {(s.AverageDays.HasValue ? s.AverageDays.Value.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + " дн." : "—")}", 450000, 6350000, 11200000, 300000, 1000, "637386"));
    var slide = new XDocument(new XElement(p + "sld", new XAttribute(XNamespace.Xmlns + "a", a), new XAttribute(XNamespace.Xmlns + "r", r), new XAttribute("showMasterSp", 1), new XElement(p + "cSld", new XAttribute("name", "Аналитика"), GroupTree()), new XElement(p + "clrMapOvr", new XElement(a + "masterClrMapping"))));
    var master = new XDocument(new XElement(p + "sldMaster", new XAttribute(XNamespace.Xmlns + "a", a), new XAttribute(XNamespace.Xmlns + "r", r),
        new XElement(p + "cSld", GroupTree(false)), new XElement(p + "clrMap", new XAttribute("bg1", "lt1"), new XAttribute("tx1", "dk1"), new XAttribute("bg2", "lt2"), new XAttribute("tx2", "dk2"), new XAttribute("accent1", "accent1"), new XAttribute("accent2", "accent2"), new XAttribute("accent3", "accent3"), new XAttribute("accent4", "accent4"), new XAttribute("accent5", "accent5"), new XAttribute("accent6", "accent6"), new XAttribute("hlink", "hlink"), new XAttribute("folHlink", "folHlink")),
        new XElement(p + "sldLayoutIdLst", new XElement(p + "sldLayoutId", new XAttribute("id", 1), new XAttribute(r + "id", "rId1"))),
        new XElement(p + "txStyles",
            new XElement(p + "titleStyle", new XElement(a + "lvl1pPr", new XElement(a + "defRPr", new XAttribute("lang", "ru-RU"), new XElement(a + "latin", new XAttribute("typeface", "Arial"))))),
            new XElement(p + "bodyStyle", new XElement(a + "lvl1pPr", new XElement(a + "defRPr", new XAttribute("lang", "ru-RU"), new XElement(a + "latin", new XAttribute("typeface", "Arial"))))),
            new XElement(p + "otherStyle", new XElement(a + "lvl1pPr", new XElement(a + "defRPr", new XAttribute("lang", "ru-RU"), new XElement(a + "latin", new XAttribute("typeface", "Arial"))))))));
    var layout = new XDocument(new XElement(p + "sldLayout", new XAttribute(XNamespace.Xmlns + "a", a), new XAttribute(XNamespace.Xmlns + "r", r), new XAttribute("type", "blank"), new XAttribute("preserve", 1), new XElement(p + "cSld", GroupTree(false)), new XElement(p + "clrMapOvr", new XElement(a + "masterClrMapping"))));
    var theme = XDocument.Parse("""<a:theme xmlns:a="http://schemas.openxmlformats.org/drawingml/2006/main" name="TaskRegistry"><a:themeElements><a:clrScheme name="TaskRegistry"><a:dk1><a:srgbClr val="243247"/></a:dk1><a:lt1><a:srgbClr val="FFFFFF"/></a:lt1><a:dk2><a:srgbClr val="18324B"/></a:dk2><a:lt2><a:srgbClr val="F5F7FA"/></a:lt2><a:accent1><a:srgbClr val="4388C5"/></a:accent1><a:accent2><a:srgbClr val="26966A"/></a:accent2><a:accent3><a:srgbClr val="D99A32"/></a:accent3><a:accent4><a:srgbClr val="D45B57"/></a:accent4><a:accent5><a:srgbClr val="637386"/></a:accent5><a:accent6><a:srgbClr val="2F6F9F"/></a:accent6><a:hlink><a:srgbClr val="0000FF"/></a:hlink><a:folHlink><a:srgbClr val="800080"/></a:folHlink></a:clrScheme><a:fontScheme name="Arial"><a:majorFont><a:latin typeface="Arial"/><a:ea typeface=""/><a:cs typeface=""/></a:majorFont><a:minorFont><a:latin typeface="Arial"/><a:ea typeface=""/><a:cs typeface=""/></a:minorFont></a:fontScheme><a:fmtScheme name="Plain"><a:fillStyleLst><a:solidFill><a:schemeClr val="phClr"/></a:solidFill><a:solidFill><a:schemeClr val="phClr"/></a:solidFill><a:solidFill><a:schemeClr val="phClr"/></a:solidFill></a:fillStyleLst><a:lnStyleLst><a:ln w="6350"><a:solidFill><a:schemeClr val="phClr"/></a:solidFill></a:ln><a:ln w="12700"><a:solidFill><a:schemeClr val="phClr"/></a:solidFill></a:ln><a:ln w="19050"><a:solidFill><a:schemeClr val="phClr"/></a:solidFill></a:ln></a:lnStyleLst><a:effectStyleLst><a:effectStyle><a:effectLst/></a:effectStyle><a:effectStyle><a:effectLst/></a:effectStyle><a:effectStyle><a:effectLst/></a:effectStyle></a:effectStyleLst><a:bgFillStyleLst><a:solidFill><a:schemeClr val="phClr"/></a:solidFill><a:solidFill><a:schemeClr val="phClr"/></a:solidFill><a:solidFill><a:schemeClr val="phClr"/></a:solidFill></a:bgFillStyleLst></a:fmtScheme></a:themeElements></a:theme>""");
    using var memory = new MemoryStream();
    using (var archive = new ZipArchive(memory, ZipArchiveMode.Create, true))
    {
        void Add(string path, XDocument doc)
        {
            var entry = archive.CreateEntry(path, CompressionLevel.Optimal);
            using var stream = entry.Open(); doc.Save(stream);
        }
        void AddText(string path, string xml)
        {
            var entry = archive.CreateEntry(path, CompressionLevel.Optimal);
            using var writer = new StreamWriter(entry.Open(), new System.Text.UTF8Encoding(false)); writer.Write(xml);
        }
        Add("[Content_Types].xml", new XDocument(new XElement(ct + "Types",
            new XElement(ct + "Default", new XAttribute("Extension", "rels"), new XAttribute("ContentType", "application/vnd.openxmlformats-package.relationships+xml")),
            new XElement(ct + "Default", new XAttribute("Extension", "xml"), new XAttribute("ContentType", "application/xml")),
            new XElement(ct + "Override", new XAttribute("PartName", "/ppt/presentation.xml"), new XAttribute("ContentType", "application/vnd.openxmlformats-officedocument.presentationml.presentation.main+xml")),
            new XElement(ct + "Override", new XAttribute("PartName", "/ppt/slides/slide1.xml"), new XAttribute("ContentType", "application/vnd.openxmlformats-officedocument.presentationml.slide+xml")),
            new XElement(ct + "Override", new XAttribute("PartName", "/ppt/slideLayouts/slideLayout1.xml"), new XAttribute("ContentType", "application/vnd.openxmlformats-officedocument.presentationml.slideLayout+xml")),
            new XElement(ct + "Override", new XAttribute("PartName", "/ppt/slideMasters/slideMaster1.xml"), new XAttribute("ContentType", "application/vnd.openxmlformats-officedocument.presentationml.slideMaster+xml")),
            new XElement(ct + "Override", new XAttribute("PartName", "/ppt/theme/theme1.xml"), new XAttribute("ContentType", "application/vnd.openxmlformats-officedocument.theme+xml")))));
        AddText("_rels/.rels", """<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="ppt/presentation.xml"/></Relationships>""");
        Add("ppt/presentation.xml", new XDocument(new XElement(p + "presentation", new XAttribute(XNamespace.Xmlns + "r", r), new XElement(p + "sldMasterIdLst", new XElement(p + "sldMasterId", new XAttribute("id", 2147483648L), new XAttribute(r + "id", "rId1"))), new XElement(p + "sldIdLst", new XElement(p + "sldId", new XAttribute("id", 256), new XAttribute(r + "id", "rId2"))), new XElement(p + "sldSz", new XAttribute("cx", W), new XAttribute("cy", H), new XAttribute("type", "screen16x9")), new XElement(p + "notesSz", new XAttribute("cx", 6858000), new XAttribute("cy", 9144000)))));
        AddText("ppt/_rels/presentation.xml.rels", """<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/slideMaster" Target="slideMasters/slideMaster1.xml"/><Relationship Id="rId2" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/slide" Target="slides/slide1.xml"/></Relationships>""");
        Add("ppt/slides/slide1.xml", slide);
        AddText("ppt/slides/_rels/slide1.xml.rels", """<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/slideLayout" Target="../slideLayouts/slideLayout1.xml"/></Relationships>""");
        Add("ppt/slideMasters/slideMaster1.xml", master);
        AddText("ppt/slideMasters/_rels/slideMaster1.xml.rels", """<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/slideLayout" Target="../slideLayouts/slideLayout1.xml"/><Relationship Id="rId2" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/theme" Target="../theme/theme1.xml"/></Relationships>""");
        Add("ppt/slideLayouts/slideLayout1.xml", layout);
        AddText("ppt/slideLayouts/_rels/slideLayout1.xml.rels", """<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/slideMaster" Target="../slideMasters/slideMaster1.xml"/></Relationships>""");
        Add("ppt/theme/theme1.xml", theme);
    }
    return memory.ToArray();
}

byte[] BuildExcel(AnalyticsReport report)
{
    XNamespace main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    XNamespace rel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    XNamespace pkgRel = "http://schemas.openxmlformats.org/package/2006/relationships";
    XNamespace content = "http://schemas.openxmlformats.org/package/2006/content-types";

    string ColumnName(int number)
    {
        var result = "";
        while (number > 0) { number--; result = (char)('A' + number % 26) + result; number /= 26; }
        return result;
    }
    XElement MakeSheet(IEnumerable<object?[]> data)
    {
        var sheetData = new XElement(main + "sheetData");
        var rowIndex = 0;
        foreach (var row in data)
        {
            rowIndex++;
            var cells = new List<XElement>();
            for (var i = 0; i < row.Length; i++)
            {
                var value = row[i];
                var cell = new XElement(main + "c", new XAttribute("r", ColumnName(i + 1) + rowIndex));
                if (value is null) { cell.SetAttributeValue("t", "inlineStr"); cell.Add(new XElement(main + "is", new XElement(main + "t", "—"))); }
                else if (value is int || value is long || value is double || value is decimal)
                { cell.SetAttributeValue("t", "n"); cell.Add(new XElement(main + "v", Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture))); }
                else
                { cell.SetAttributeValue("t", "inlineStr"); cell.Add(new XElement(main + "is", new XElement(main + "t", new XAttribute(XNamespace.Xml + "space", "preserve"), Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? ""))); }
                cells.Add(cell);
            }
            sheetData.Add(new XElement(main + "row", new XAttribute("r", rowIndex), cells));
        }
        return new XElement(main + "worksheet", new XElement(main + "sheetViews", new XElement(main + "sheetView", new XAttribute("workbookViewId", 0))), sheetData);
    }
    var summaryRows = new List<object?[]>
    {
        new object?[] { "Показатель", "Значение" },
        new object?[] { "Период с", report.From.ToString("dd.MM.yyyy") },
        new object?[] { "Период по", report.To.ToString("dd.MM.yyyy") },
        new object?[] { "Всего задач", report.Summary.Tasks },
        new object?[] { "Завершено задач", report.Summary.CompletedTasks },
        new object?[] { "В работе", report.Summary.ActiveTasks },
        new object?[] { "Просрочено задач", report.Summary.OverdueTasks },
        new object?[] { "На проверке", report.Summary.ReviewTasks },
        new object?[] { "Исполнительских поручений", report.Summary.Assignments },
        new object?[] { "Принято поручений", report.Summary.AcceptedAssignments },
        new object?[] { "На проверке (поручения)", report.Summary.ReviewAssignments },
        new object?[] { "Просрочено (поручения)", report.Summary.OverdueAssignments },
        new object?[] { "Возвраты на доработку за период", report.Summary.Returns },
        new object?[] { "Среднее время от принятия к исполнению до приёмки, дней", report.Summary.AverageDays }
    };
    var assigneeRows = new List<object?[]> { new object?[] { "Исполнитель", "Поручений", "Принято", "На проверке", "Просрочено", "Возвраты", "Выполнение, %", "Среднее время, дней" } };
    assigneeRows.AddRange(report.Assignees.Select(x => new object?[] { x.Name, x.Assignments, x.Accepted, x.OnReview, x.Overdue, x.Returns, x.CompletionRate, x.AverageDays }));
    var monthlyRows = new List<object?[]> { new object?[] { "Месяц", "Создано задач", "Завершено задач" } };
    monthlyRows.AddRange(report.Monthly.Select(x => new object?[] { x.Month, x.Created, x.Completed }));
    var taskRows = new List<object?[]> { new object?[] { "№", "Задача", "Категория", "Приоритет", "Создана", "Индивидуальный/максимальный срок", "Статус", "Исполнители", "Поручений", "Принято" } };
    taskRows.AddRange(report.TaskRows.Select(x => new object?[] { x.No, x.Title, x.Category, x.Priority, x.Created.ToString("dd.MM.yyyy"), x.Due.ToString("dd.MM.yyyy"), x.Status, x.Assignees, x.AssignmentCount, x.AcceptedCount }));

    using var memory = new MemoryStream();
    using (var archive = new ZipArchive(memory, ZipArchiveMode.Create, true))
    {
        void Add(string path, XDocument document)
        {
            var entry = archive.CreateEntry(path, CompressionLevel.Optimal);
            using var stream = entry.Open();
            document.Save(stream);
        }
        Add("[Content_Types].xml", new XDocument(new XElement(content + "Types",
            new XElement(content + "Default", new XAttribute("Extension", "rels"), new XAttribute("ContentType", "application/vnd.openxmlformats-package.relationships+xml")),
            new XElement(content + "Default", new XAttribute("Extension", "xml"), new XAttribute("ContentType", "application/xml")),
            new XElement(content + "Override", new XAttribute("PartName", "/xl/workbook.xml"), new XAttribute("ContentType", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml")),
            Enumerable.Range(1, 4).Select(i => new XElement(content + "Override", new XAttribute("PartName", $"/xl/worksheets/sheet{i}.xml"), new XAttribute("ContentType", "application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"))))));
        Add("_rels/.rels", new XDocument(new XElement(pkgRel + "Relationships", new XElement(pkgRel + "Relationship", new XAttribute("Id", "rId1"), new XAttribute("Type", "http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument"), new XAttribute("Target", "xl/workbook.xml")))));
        Add("xl/workbook.xml", new XDocument(new XElement(main + "workbook", new XAttribute(XNamespace.Xmlns + "r", rel), new XElement(main + "sheets",
            new XElement(main + "sheet", new XAttribute("name", "Сводка"), new XAttribute("sheetId", 1), new XAttribute(rel + "id", "rId1")),
            new XElement(main + "sheet", new XAttribute("name", "Исполнители"), new XAttribute("sheetId", 2), new XAttribute(rel + "id", "rId2")),
            new XElement(main + "sheet", new XAttribute("name", "Динамика"), new XAttribute("sheetId", 3), new XAttribute(rel + "id", "rId3")),
            new XElement(main + "sheet", new XAttribute("name", "Задачи"), new XAttribute("sheetId", 4), new XAttribute(rel + "id", "rId4"))))));
        Add("xl/_rels/workbook.xml.rels", new XDocument(new XElement(pkgRel + "Relationships",
            Enumerable.Range(1, 4).Select(i => new XElement(pkgRel + "Relationship", new XAttribute("Id", $"rId{i}"), new XAttribute("Type", "http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet"), new XAttribute("Target", $"worksheets/sheet{i}.xml"))))));
        Add("xl/worksheets/sheet1.xml", new XDocument(MakeSheet(summaryRows)));
        Add("xl/worksheets/sheet2.xml", new XDocument(MakeSheet(assigneeRows)));
        Add("xl/worksheets/sheet3.xml", new XDocument(MakeSheet(monthlyRows)));
        Add("xl/worksheets/sheet4.xml", new XDocument(MakeSheet(taskRows)));
    }
    return memory.ToArray();
}

record UpdateSpecialistRequest(string? Surname, string? FirstName, string? Patronymic, string? Email, string? Enterprise, string? Position, string? Password, bool? IsActive);
record CreateSpecialistRequest(string Surname, string FirstName, string? Patronymic, string Email, string Enterprise, string Position, string Password);
record SetupManagerRequest(string SetupToken, string Name, string Email, string Password);
record LoginRequest(string Login, string Password);
record UpdateProfileRequest(string Surname, string FirstName, string? Patronymic, string Email, string Enterprise, string Position);
record ChangePasswordRequest(string CurrentPassword, string NewPassword, string ConfirmPassword);

class UserAccount
{
    public string Login { get; set; } = "";
    public string Name { get; set; } = "";
    public string Email { get; set; } = "";
    public string Role { get; set; } = "specialist";
    public string PasswordHash { get; set; } = "";
    public bool IsActive { get; set; } = true;
    public string Surname { get; set; } = "";
    public string FirstName { get; set; } = "";
    public string Patronymic { get; set; } = "";
    public string Enterprise { get; set; } = "";
    public string Position { get; set; } = "";
}
record CreateTask(string Title, string? Description, DateTime Due, List<string> Assignees, string? Category = null, string? Priority = null);
record EditTask(string Title, string? Description, DateTime Due, List<string>? Assignees, string? Category = null, string? Priority = null, Dictionary<string, DateTime>? DueBy = null);
record CancelTaskRequest(string? Reason);
record SaveTaskTemplate(string Name, string Title, string? Description, string? Category, string? Priority, int DueDays, List<string>? Assignees, bool RepeatEnabled = false, string RepeatMode = "calendar", string RepeatFrequency = "monthly", DateTime RepeatStart = default, int IntervalDays = 30, DateTime? RepeatEndDate = null, int MaxOccurrences = 0);
class TaskTemplate
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public string Title { get; set; } = "";
    public string Description { get; set; } = "";
    public string Category { get; set; } = "Прочее";
    public string Priority { get; set; } = "Обычный";
    public int DueDays { get; set; } = 7;
    public List<string> Assignees { get; set; } = new();
    public DateTime Created { get; set; }
    public DateTime Updated { get; set; }
    public bool RepeatEnabled { get; set; }
    public bool RepeatPaused { get; set; }
    public string RepeatMode { get; set; } = "calendar";
    public string RepeatFrequency { get; set; } = "monthly";
    public DateTime RepeatStart { get; set; } = DateTime.Today;
    public int IntervalDays { get; set; } = 30;
    public DateTime? RepeatEndDate { get; set; }
    public int MaxOccurrences { get; set; }
    public int OccurrencesCreated { get; set; }
    public bool RepeatStopped { get; set; }
    public bool RepeatCompleted { get; set; }
    public List<RecurrenceHistoryEntry> RecurrenceHistory { get; set; } = new();
    public DateTime? NextRun { get; set; }
    public DateTime? LastRun { get; set; }
}
class RecurrenceHistoryEntry
{
    public DateTime ScheduledFor { get; set; }
    public DateTime ProcessedAt { get; set; }
    public string Action { get; set; } = "";
    public Guid? TaskId { get; set; }
    public int? TaskNo { get; set; }
    public string Details { get; set; } = "";
}
record ExtendRequest(DateTime Date, string? Reason);
record DecisionRequest(bool Approve);
record ReviewRequest(string? Comment);

class SubmissionFile
{
    public Guid Id { get; set; }
    public string OriginalName { get; set; } = "";
    public string StoredName { get; set; } = "";
    public string ContentType { get; set; } = "application/octet-stream";
    public long Size { get; set; }
    public DateTime UploadedAt { get; set; }
}

class TaskItem
{
    public Guid Id { get; set; }
    public string? RecurrenceKey { get; set; }
    public bool IsCancelled { get; set; }
    public DateTime? CancelledAt { get; set; }
    public string? CancelledBy { get; set; }
    public string? CancellationReason { get; set; }
    public int No { get; set; }
    public string Title { get; set; } = "";
    public string Description { get; set; } = "";
    public string Category { get; set; } = "Прочее";
    public string Priority { get; set; } = "Обычный";
    // Due оставлено для совместимости со старыми JSON-файлами.
    public DateTime Due { get; set; }
    public DateTime Created { get; set; }
    public string CreatedBy { get; set; } = "";
    public List<string> Assignees { get; set; } = new();
    // Done — поле прежней версии, сохраняется только для миграции.
    public List<string> Done { get; set; } = new();
    public List<string> Acknowledged { get; set; } = new();
    public List<string> Submitted { get; set; } = new();
    public List<string> Accepted { get; set; } = new();
    public List<string> Returned { get; set; } = new();
    public Dictionary<string, string> ReviewNotes { get; set; } = new();
    public Dictionary<string, List<SubmissionFile>> SubmissionFiles { get; set; } = new();
    public Dictionary<string, DateTime> DueBy { get; set; } = new();
    public List<ExtensionRequest> Extensions { get; set; } = new();
    // Старое поле читается при миграции и больше не используется интерфейсом.
    public LegacyExtension? Extension { get; set; }
    public List<string> History { get; set; } = new();
    public List<TaskEvent> Events { get; set; } = new();
    public string Status => IsCancelled ? "Отменена" : Assignees.Count > 0 && Assignees.All(x => Accepted.Contains(x)) ? "Выполнена" : "В работе";
}
class ExtensionRequest
{
    public Guid Id { get; set; }
    public string By { get; set; } = "";
    public DateTime Date { get; set; }
    public string Reason { get; set; } = "";
    public string State { get; set; } = "";
    public bool LegacyImported { get; set; }
}
class LegacyExtension
{
    public string By { get; set; } = "";
    public DateTime Date { get; set; }
    public string Reason { get; set; } = "";
    public string State { get; set; } = "";
}


class UserNotification
{
    public Guid Id { get; set; }
    public Guid TaskId { get; set; }
    public int TaskNo { get; set; }
    public string RecipientLogin { get; set; } = "";
    public string Title { get; set; } = "";
    public string Message { get; set; } = "";
    public DateTime Created { get; set; }
    public bool Read { get; set; }
    public DateTime? ReadAt { get; set; }
}

class TaskEvent
{
    public Guid Id { get; set; }
    public DateTime Date { get; set; }
    public string Type { get; set; } = "";
    public string ActorLogin { get; set; } = "";
    public string ActorName { get; set; } = "";
    public string? TargetLogin { get; set; }
    public string Description { get; set; } = "";
}


class AnalyticsReport
{
    public DateTime From { get; set; }
    public DateTime To { get; set; }
    public AnalyticsSummary Summary { get; set; } = new();
    public List<AssigneeAnalytics> Assignees { get; set; } = new();
    public List<MonthlyAnalytics> Monthly { get; set; } = new();
    public List<TaskAnalyticsRow> TaskRows { get; set; } = new();
}
class AnalyticsSummary
{
    public int Tasks { get; set; }
    public int CompletedTasks { get; set; }
    public int ActiveTasks { get; set; }
    public int OverdueTasks { get; set; }
    public int ReviewTasks { get; set; }
    public int Assignments { get; set; }
    public int AcceptedAssignments { get; set; }
    public int ReviewAssignments { get; set; }
    public int OverdueAssignments { get; set; }
    public int Returns { get; set; }
    public double? AverageDays { get; set; }
}
class AssigneeAnalytics
{
    public string Login { get; set; } = "";
    public string Name { get; set; } = "";
    public int Assignments { get; set; }
    public int Accepted { get; set; }
    public int OnReview { get; set; }
    public int Overdue { get; set; }
    public int Returns { get; set; }
    public double CompletionRate { get; set; }
    public double? AverageDays { get; set; }
}
class MonthlyAnalytics
{
    public string Month { get; set; } = "";
    public int Created { get; set; }
    public int Completed { get; set; }
}
class TaskAnalyticsRow
{
    public int No { get; set; }
    public string Title { get; set; } = "";
    public string Category { get; set; } = "Прочее";
    public string Priority { get; set; } = "Обычный";
    public DateTime Created { get; set; }
    public DateTime Due { get; set; }
    public string Status { get; set; } = "";
    public string Assignees { get; set; } = "";
    public int AssignmentCount { get; set; }
    public int AcceptedCount { get; set; }
}

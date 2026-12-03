using System.Text.Json;
using System.Text.RegularExpressions;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls("http://localhost:5088");
var app = builder.Build();

var dataDir = Path.Combine(AppContext.BaseDirectory, "App_Data");
Directory.CreateDirectory(dataDir);
var dbPath = Path.Combine(dataDir, "tasks.json");
var notificationsPath = Path.Combine(dataDir, "notifications.json");
var jsonOptions = new JsonSerializerOptions { WriteIndented = true };
var users = new[]
{
    new UserInfo("manager", "Руководитель службы ОТ", "manager@example.local", "manager"),
    new UserInfo("specialist1", "Специалист ОТ №1", "specialist1@example.local", "specialist"),
    new UserInfo("specialist2", "Специалист ОТ №2", "specialist2@example.local", "specialist"),
    new UserInfo("specialist3", "Специалист ОТ №3", "specialist3@example.local", "specialist")
};

var tasks = File.Exists(dbPath)
    ? JsonSerializer.Deserialize<List<TaskItem>>(File.ReadAllText(dbPath)) ?? new()
    : new List<TaskItem>();
var notifications = File.Exists(notificationsPath)
    ? JsonSerializer.Deserialize<List<UserNotification>>(File.ReadAllText(notificationsPath)) ?? new()
    : new List<UserNotification>();

// Миграция данных старой версии: общий срок переносится каждому исполнителю,
// а старый запрос продления привязывается только к автору запроса.
foreach (var task in tasks)
{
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

// В тестовом режиме неизвестный логин не должен автоматически получать права руководителя.
UserInfo User(string? login) => users.FirstOrDefault(x => x.Login == login) ?? users[1];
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
app.MapGet("/api/users", () => users);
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
        .Where(t => current.Role == "manager" || t.Assignees.Contains(current.Login));

    // Специалист получает только собственную часть задачи: без сроков,
    // запросов, отметок и истории других исполнителей.
    if (current.Role == "manager") return Results.Ok(visible);
    var personal = visible.Select(t => new TaskItem
    {
        Id = t.Id, No = t.No, Title = t.Title, Description = t.Description,
        Due = t.DueBy.GetValueOrDefault(current.Login, t.Due), Created = t.Created, CreatedBy = t.CreatedBy,
        Assignees = new List<string> { current.Login },
        Done = new List<string>(),
        Acknowledged = t.Acknowledged.Contains(current.Login) ? new List<string> { current.Login } : new List<string>(),
        Submitted = t.Submitted.Contains(current.Login) ? new List<string> { current.Login } : new List<string>(),
        Accepted = t.Accepted.Contains(current.Login) ? new List<string> { current.Login } : new List<string>(),
        Returned = t.Returned.Contains(current.Login) ? new List<string> { current.Login } : new List<string>(),
        ReviewNotes = t.ReviewNotes.TryGetValue(current.Login, out var ownNote) ? new Dictionary<string, string> { [current.Login] = ownNote } : new Dictionary<string, string>(),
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

app.MapPost("/api/tasks/{id:guid}/acknowledge", (Guid id, string? user) =>
{
    var current = User(user);
    var task = tasks.FirstOrDefault(x => x.Id == id);
    if (task == null) return Results.NotFound();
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
    if (!task.Assignees.Contains(current.Login) || current.Role != "specialist") return Results.Forbid();
    if (!task.Acknowledged.Contains(current.Login)) return Results.BadRequest("Сначала подтвердите получение задачи кнопкой «Принять к исполнению».");
    if (task.Accepted.Contains(current.Login)) return Results.BadRequest("Руководитель уже принял выполнение этой задачи.");
    if (task.Submitted.Contains(current.Login)) return Results.BadRequest("Задача уже передана руководителю на проверку.");

    var form = await httpRequest.ReadFormAsync();
    var comment = form["comment"].ToString();
    var uploads = form.Files;
    if (uploads.Count > 10) return Results.BadRequest("Можно приложить не более 10 файлов за одну передачу.");
    if (uploads.Any(f => f.Length > 20 * 1024 * 1024)) return Results.BadRequest("Размер одного файла не должен превышать 20 МБ.");
    if (uploads.Sum(f => f.Length) > 25 * 1024 * 1024) return Results.BadRequest("Общий размер файлов за одну передачу не должен превышать 25 МБ.");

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
            ContentType = string.IsNullOrWhiteSpace(file.ContentType) ? "application/octet-stream" : file.ContentType,
            Size = file.Length,
            UploadedAt = DateTime.Now
        });
    }

    task.SubmissionFiles[current.Login] = savedFiles;
    task.Submitted.Add(current.Login);
    task.Returned.Remove(current.Login);
    AddEvent(task, "submitted", current.Login, $"Передал результат на проверку. Комментарий: {(string.IsNullOrWhiteSpace(comment) ? "не указан" : comment)}. Приложено файлов: {savedFiles.Count}", current.Login);
    Notify(task, "manager", "Результат ожидает проверки", $"{current.Name} передал результат по задаче №{task.No} на проверку");
    Save();
    Mail(task, "Результат задачи передан на проверку", $"{current.Name} передал задачу на проверку руководителю. Комментарий: {comment}. Приложено файлов: {savedFiles.Count}.", new[] { "manager@example.local" });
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

app.MapPost("/api/tasks/{id:guid}/accept/{login}", (Guid id, string login, string? user) =>
{
    if (User(user).Role != "manager") return Results.Forbid();
    var task = tasks.FirstOrDefault(x => x.Id == id);
    if (task == null) return Results.NotFound();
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

app.MapGet("/api/mail", () => Results.Text(File.Exists(mailPath) ? File.ReadAllText(mailPath) : "Пока уведомлений нет."));
app.Run();

record UserInfo(string Login, string Name, string Email, string Role);
record CreateTask(string Title, string? Description, DateTime Due, List<string> Assignees);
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
    public int No { get; set; }
    public string Title { get; set; } = "";
    public string Description { get; set; } = "";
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
    public string Status => Assignees.Count > 0 && Assignees.All(x => Accepted.Contains(x)) ? "Выполнена" : "В работе";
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

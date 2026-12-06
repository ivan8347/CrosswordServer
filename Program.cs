using CrosswordServer.Storage;
using CrosswordServer.Models;

var builder = WebApplication.CreateBuilder(args);

// Минимальные эндпоинты — без контроллеров
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

// Хранилище игр
builder.Services.AddSingleton<GameStorage>();

// Порт: на Amvera по умолчанию 80, локально — 5270
// (можно задать переменную PORT=5270 в кабинете Amvera или оставить как есть)
var port = Environment.GetEnvironmentVariable("PORT") ?? "5270";

builder.WebHost.ConfigureKestrel(options =>
{
    options.ListenAnyIP(int.Parse(port));
});

var app = builder.Build();

app.MapGet("/health", () => Results.Ok("Healthy"));

// Swagger только в Development
if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

// Маршрут проверки
app.MapGet("/", () => "Server is running!");

// Хранилище
var storage = app.Services.GetRequiredService<GameStorage>();

// ==========================
// АДМИНИСТРИРОВАНИЕ ЧАТА
// ==========================

// Пароли берём из переменных окружения (на Amvera — вкладка «Переменные», тип «Секрет»)
var AdminPasswords = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
{
    ["яся"] = Environment.GetEnvironmentVariable("ADMIN_PASSWORD_YASYA") ?? "",
    ["kit"] = Environment.GetEnvironmentVariable("ADMIN_PASSWORD_KIT") ?? ""
};

var Admins = new HashSet<string>(AdminPasswords.Keys, StringComparer.OrdinalIgnoreCase);

// token -> ник админа (живёт до перезапуска сервера)
var AdminSessions = new Dictionary<string, string>(StringComparer.Ordinal);

// муты: ник -> до какого времени
var Mutes = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
// баны: ник
var Banned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

// после этого времени старые сообщения не отдаём (команда /clear)
DateTime LastChatClearAt = DateTime.MinValue;

object chatSync = new();

bool IsAdmin(string? name) =>
    !string.IsNullOrWhiteSpace(name) && Admins.Contains(name);

// команда только от реального админа: имя из списка + валидный токен
bool IsAuthorizedAdmin(ChatMessage m) =>
    IsAdmin(m.Player) &&
    !string.IsNullOrEmpty(m.Token) &&
    AdminSessions.TryGetValue(m.Token, out var owner) &&
    string.Equals(owner, m.Player, StringComparison.OrdinalIgnoreCase);

bool DeleteMessage(string id)
{
    lock (chatSync)
    {
        var msg = storage.GlobalChat.FirstOrDefault(x => x.Id == id);
        if (msg == null) return false;
        storage.GlobalChat.Remove(msg);
        return true;
    }
}

void AddSystemMessage(string text, string? recipient = null)
{
    lock (chatSync)
    {
        storage.GlobalChat.Add(new ChatMessage
        {
            Id = Guid.NewGuid().ToString("N"),
            Player = "СИСТЕМА",
            Recipient = recipient,
            Time = DateTime.UtcNow,
            Text = text
        });

        if (storage.GlobalChat.Count > 200)
            storage.GlobalChat.RemoveRange(0, storage.GlobalChat.Count - 200);
    }
}

// ==========================
// ЭНДПОИНТЫ
// ==========================

app.MapGet("/games", () =>
{
    var games = storage.GetAllGames();
    return Results.Ok(games.Select(g => new
    {
        gameId = g.GameId,
        creator = g.CreatorName,
        players = g.Players.Select(p => p.PlayerName),
        status = g.Status.ToString(),
        difficulty = g.Difficulty
    }));
});

app.MapPost("/game/create", (CreateGameRequest req) =>
{
    if (Banned.Contains(req.CreatorName))
        return Results.Conflict("Вы заблокированы администратором");

    var game = storage.CreateGame(req.CreatorName, req.Difficulty);
    return Results.Ok(new
    {
        gameId = game.GameId,
        seed = game.Seed,
        creator = game.CreatorName,
        difficulty = game.Difficulty,
        status = game.Status.ToString()
    });
});

app.MapPost("/game/join", (JoinGameRequest req) =>
{
    if (Banned.Contains(req.PlayerName))
        return Results.Conflict("Вы заблокированы администратором");

    var ok = storage.JoinGame(req.GameId, req.PlayerName);
    if (!ok)
        return Results.NotFound("Игра не найдена");

    var g = storage.GetGame(req.GameId)!;
    return Results.Ok(new
    {
        gameId = g.GameId,
        seed = g.Seed,
        creator = g.CreatorName,
        difficulty = g.Difficulty,
        players = g.Players.Select(p => p.PlayerName).ToList(),
        status = g.Status.ToString()
    });
});

app.MapGet("/game/status/{id}", (string id) =>
{
    var game = storage.GetGame(id);
    if (game == null)
        return Results.NotFound("Игра не найдена");

    return Results.Ok(new
    {
        isCompleted = (game.Status == GameStatus.Finished)
    });
});

// ==========================
// ОТПРАВКА РЕЗУЛЬТАТА
// ==========================

app.MapPost("/game/result", (ResultRequest req) =>
{
    var ok = storage.SubmitResult(req.GameId, req.PlayerName, req.Score, req.Time);
    if (!ok)
        return Results.NotFound("Игра не найдена или игрок отсутствует");

    var g = storage.GetGame(req.GameId);

    if (g == null)
        return Results.Ok(new { deleted = true });

    storage.GlobalScores.Add(new GameStorage.ScoreRecord
    {
        PlayerName = req.PlayerName,
        Score = req.Score,
        TimeSeconds = req.Time,
        Difficulty = g.Difficulty,
        Date = DateTime.UtcNow
    });

    bool allPlayersReported = g.Players.All(p => p.HasReported);

    if (allPlayersReported && g.Status != GameStatus.Finished)
    {
        g.Status = GameStatus.Finished;
        storage.DeleteGame(req.GameId);
    }

    return Results.Ok(new
    {
        deleted = false,
        status = g.Status.ToString(),
        players = g.Players.Select(p => new
        {
            name = p.PlayerName,
            score = p.Score,
            time = p.TimeSeconds,
            timeFormatted = p.TimeFormatted
        }).ToList()
    });
});

// ==========================
// ГЛОБАЛЬНЫЙ РЕЙТИНГ
// ==========================

app.MapGet("/rating", () =>
{
    return Results.Ok(storage.GlobalScores
        .OrderByDescending(s => s.Score)
        .ThenBy(s => s.TimeSeconds)
        .Select(s => new
        {
            s.PlayerName,
            s.Score,
            s.TimeSeconds,
            TimeFormatted = $"{s.TimeSeconds / 60:D2}:{s.TimeSeconds % 60:D2}",
            s.Difficulty,
            s.Date
        }));
});

// ==========================
// РЕЗУЛЬТАТЫ ИГРЫ
// ==========================

app.MapGet("/results/{id}", (string id) =>
{
    var game = storage.GetGame(id);
    if (game == null)
        return Results.NotFound("Игра не найдена");

    var results = game.Players
        .OrderByDescending(p => p.Score)
        .ThenBy(p => p.TimeSeconds)
        .Select(p => new
        {
            playerName = p.PlayerName,
            score = p.Score,
            timeSeconds = p.TimeSeconds,
            timeFormatted = p.TimeFormatted
        })
        .ToList();

    game.ResultsRequestsCount++;

    if (game.ResultsRequestsCount >= game.Players.Count)
        storage.DeleteGame(id);

    return Results.Ok(results);
});

// ==========================
// АДМИН-АВТОРИЗАЦИЯ ЧАТА
// ==========================

app.MapPost("/chat/auth", (AuthRequest req) =>
{
    if (string.IsNullOrWhiteSpace(req.Player) ||
        !AdminPasswords.TryGetValue(req.Player, out var pass) ||
        string.IsNullOrEmpty(pass) || pass != req.Password)
        return Results.Unauthorized();

    var token = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
    lock (chatSync) AdminSessions[token] = req.Player;

    return Results.Ok(new { token });
});

// ==========================
// ЧАТ
// ==========================

app.MapPost("/chat", (ChatMessage msg) =>
{
    msg.Time = DateTime.UtcNow;
    msg.Id = Guid.NewGuid().ToString("N");

    msg.Recipient = string.IsNullOrWhiteSpace(msg.Recipient) ? null : msg.Recipient.Trim();

    string text = msg.Text ?? "";

    // забаненным писать нельзя вообще
    if (Banned.Contains(msg.Player))
        return Results.Ok();

    // команды админа: в чат не попадают, обрабатываются сервером
    if (IsAdmin(msg.Player) && text.StartsWith("/"))
    {
        // самозванец без токена: команду тихо съедаем
        if (!IsAuthorizedAdmin(msg))
            return Results.Ok();

        var parts = text.Split(' ', 2);
        var cmd = parts[0].ToLowerInvariant();
        string arg = parts.Length > 1 ? parts[1].Trim() : "";

        switch (cmd)
        {
            case "/mute":   // /mute ник 5 — мут в минутах
                {
                    var a = arg.Split(' ');
                    if (a.Length >= 2 && int.TryParse(a[1], out int minutes) && minutes > 0)
                    {
                        lock (chatSync) Mutes[a[0]] = DateTime.UtcNow.AddMinutes(minutes);
                        AddSystemMessage($"{a[0]} в муте на {minutes} мин (админ: {msg.Player})");
                    }
                    break;
                }

            case "/unmute": // /mute ник
                lock (chatSync) Mutes.Remove(arg);
                break;

            case "/del":    // /del <id сообщения>
                DeleteMessage(arg);
                break;

            case "/clear":  // очистить чат у всех
                LastChatClearAt = DateTime.UtcNow;
                break;

            case "/ban":    // бан: не может писать и заходить в игры
                if (!string.IsNullOrWhiteSpace(arg))
                {
                    Banned.Add(arg);
                    AddSystemMessage($"{arg} забанен (админ: {msg.Player})");
                }
                break;

            case "/unban":
                Banned.Remove(arg);
                break;
        }

        return Results.Ok();
    }

    // мут: игроку уходит личное системное сообщение, остальным — ничего
    lock (chatSync)
    {
        if (Mutes.TryGetValue(msg.Player, out var until) && DateTime.UtcNow < until)
        {
            AddSystemMessage($"Вы в муте до {until.ToLocalTime():HH:mm}", msg.Player);
            return Results.Ok();
        }

        storage.GlobalChat.Add(msg);

        // Не даём чату расти бесконечно — память ограничена
        if (storage.GlobalChat.Count > 200)
            storage.GlobalChat.RemoveRange(0, storage.GlobalChat.Count - 200);
    }

    return Results.Ok();
});

app.MapGet("/chat", (string? player) =>
{
    List<ChatMessage> snapshot;
    DateTime clearAt = LastChatClearAt;

    lock (chatSync)
        snapshot = storage.GlobalChat.ToList();

    IEnumerable<ChatMessage> visible = snapshot
        .Where(m => m.Time >= clearAt)              // после /clear старые не отдаём
        .Where(m => !Banned.Contains(m.Player));    // сообщения забаненных не показываем

    if (!string.IsNullOrWhiteSpace(player))
    {
        // общие + личные этому игроку + его собственные
        visible = visible.Where(m =>
            string.IsNullOrEmpty(m.Recipient) ||
            string.Equals(m.Recipient, player, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(m.Player, player, StringComparison.OrdinalIgnoreCase));
    }
    else
    {
        // Без имени — отдаём только общие сообщения (для совместимости)
        visible = visible.Where(m => string.IsNullOrEmpty(m.Recipient));
    }

    var result = visible.OrderBy(m => m.Time).ToList();

    // токены наружу не уходим
    foreach (var m in result)
        m.Token = null;

    return Results.Ok(result);
});

// ==========================
// PING
// ==========================

app.MapGet("/ping", () => Results.Ok("pong"));

app.Run();

public record AuthRequest(string Player, string Password);

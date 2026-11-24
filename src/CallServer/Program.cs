using CallServer.Hubs;
using CallServer.Services;

var builder = WebApplication.CreateBuilder(args);

// --- SignalR -----------------------------------------------------------------
// Пересылка WebRTC-сигналов. Сервер не хранит состояние звонка,
// поэтому стандартных настроек достаточно; таймауты держим короткими,
// чтобы на телефоне быстро замечать обрыв.
builder.Services.AddSignalR(options =>
{
    options.EnableDetailedErrors = true; // MVP/локальная разработка: ошибки видны клиенту в логе UI.
    options.KeepAliveInterval = TimeSpan.FromSeconds(10);
    options.ClientTimeoutInterval = TimeSpan.FromSeconds(30);
    options.MaximumReceiveMessageSize = 256 * 1024; // SDP с ICE-кандидатами бывает объёмным.
});

builder.Services.AddSingleton<SignalingDirectory>();

// --- CORS --------------------------------------------------------------------
// Разрешаем всё: MVP запускается в локальной сети / эмуляторе, без куки и авторизации.
builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy => policy
        .AllowAnyOrigin()
        .AllowAnyHeader()
        .AllowAnyMethod());
});

var app = builder.Build();

var directory = app.Services.GetRequiredService<SignalingDirectory>();

app.UseCors();

// --- Отладочные HTTP-эндпоинты ----------------------------------------------
// Открываются браузером с телефона: удобно проверить «сервер вообще доступен»
// и «второй пользователь реально зарегистрировался», не подключая logcat.
app.MapGet("/", () => Results.Text(
    $"""
     VoiceBy2k CallServer is running.
     SignalR hub: /signaling
     Health check: /health
     Online users: {FormatUsers(directory)}
     """,
    "text/plain; charset=utf-8"));

app.MapGet("/health", () => Results.Ok(new
{
    status = "ok",
    utc = DateTimeOffset.UtcNow
}));

app.MapGet("/api/users", () => Results.Ok(new
{
    count = directory.OnlineUsers.Count,
    users = directory.OnlineUsers
}));

// --- Хаб сигналинга ----------------------------------------------------------
app.MapHub<SignalingHub>("/signaling");

var startupLogger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("CallServer");
startupLogger.LogInformation("CallServer started. SignalR hub is mapped at /signaling.");

app.Run();

static string FormatUsers(SignalingDirectory directory)
{
    var users = directory.OnlineUsers;
    return users.Count == 0 ? "(none)" : string.Join(", ", users);
}

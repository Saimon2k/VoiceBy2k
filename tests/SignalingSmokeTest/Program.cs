using System.Net.Http.Json;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;

namespace SignalingSmokeTest;

/// <summary>
/// Консольный интеграционный тест для CallServer (Шаг 1).
/// Подключается двумя-тремя SignalR-клиентами и проверяет полный цикл
/// регистрации и пересылки сигналов: Offer, Answer, ICE, HangUp,
/// плюс обработку офлайн-адресата и перехват занятого ID.
///
/// Запуск: см. README (dotnet run --project tests/SignalingSmokeTest).
/// Второй аргумент — базовый URL сервера (по умолчанию http://127.0.0.1:5000).
/// </summary>
internal static class Program
{
    private static readonly TimeSpan EventTimeout = TimeSpan.FromSeconds(5);

    private static readonly List<string> _failures = [];
    private static int _checks;

    private static async Task<int> Main(string[] args)
    {
        var baseUrl = NormalizeBaseUrl(args.Length > 0 ? args[0] : "http://127.0.0.1:5000");
        var hubUrl = baseUrl + "/signaling";

        Console.WriteLine($"=== Signaling smoke test: {hubUrl} ===");
        Console.WriteLine();

        using var http = new HttpClient { BaseAddress = new Uri(baseUrl), Timeout = TimeSpan.FromSeconds(5) };

        await CheckHttpReachableAsync(http);
        await CheckSignalingFlowAsync(hubUrl, http);

        Console.WriteLine();
        Console.WriteLine($"Проверок: {_checks}, провалено: {_failures.Count}");

        if (_failures.Count > 0)
        {
            Console.WriteLine("Проваленные проверки:");
            foreach (var failure in _failures)
            {
                Console.WriteLine($"  - {failure}");
            }

            return 1;
        }

        Console.WriteLine("ВСЕ ПРОВЕРКИ ПРОЙДЕНЫ.");
        return 0;
    }

    private static async Task CheckHttpReachableAsync(HttpClient http)
    {
        try
        {
            var response = await http.GetAsync("/health");
            var body = await response.Content.ReadAsStringAsync();
            Check("/health отвечает 200 и status=ok", response.IsSuccessStatusCode && body.Contains("\"ok\""), body.Trim());
        }
        catch (Exception ex)
        {
            Check("/health доступен", false, ex.Message);
            throw new InvalidOperationException(
                $"Сервер не отвечает по адресу {http.BaseAddress}. Запустите CallServer (см. README).", ex);
        }
    }

    private static async Task CheckSignalingFlowAsync(string hubUrl, HttpClient http)
    {
        await using var alice = await Peer.ConnectAsync("user1", hubUrl);
        await using var bob = await Peer.ConnectAsync("user2", hubUrl);

        Check("Register('user1') вернул true", await alice.Connection.InvokeAsync<bool>("Register", "user1"));

        Check("Register('user2') вернул true", await bob.Connection.InvokeAsync<bool>("Register", "user2"));

        var users = await http.GetFromJsonAsync<OnlineUsers>("/api/users");
        Check("/api/users видит обоих пользователей",
            users is { Count: 2 } && users.Users.Contains("user1") && users.Users.Contains("user2"),
            users is null ? "null" : string.Join(", ", users.Users));

        // --- Полный цикл обмена сигналами -------------------------------------
        const string offer = "{\"type\":\"offer\",\"sdp\":\"v=0 fake-offer\"}";
        const string answer = "{\"type\":\"answer\",\"sdp\":\"v=0 fake-answer\"}";
        const string candidate = "{\"candidate\":\"candidate:1 1 UDP 1 192.168.1.10 50000 typ host\"}";

        Check("SendOffer -> user2 доставлен", await alice.Connection.InvokeAsync<bool>("SendOffer", "user2", "user1", offer));

        var receivedOffer = await bob.WaitForOfferAsync();
        Check("user2 получил OfferReceived с callerId='user1'",
            receivedOffer is { CallerId: "user1", Offer: offer },
            receivedOffer?.ToString() ?? "таймаут");

        Check("SendAnswer -> user1 доставлен", await bob.Connection.InvokeAsync<bool>("SendAnswer", "user1", answer));

        var receivedAnswer = await alice.WaitForAnswerAsync();
        Check("user1 получил AnswerReceived с исходным SDP",
            receivedAnswer == answer,
            receivedAnswer ?? "таймаут");

        Check("SendIceCandidate -> user2 доставлен",
            await alice.Connection.InvokeAsync<bool>("SendIceCandidate", "user2", candidate));

        var receivedCandidate = await bob.WaitForIceCandidateAsync();
        Check("user2 получил IceCandidateReceived с исходным JSON",
            receivedCandidate == candidate,
            receivedCandidate ?? "таймаут");

        // --- Офлайн-адресат ----------------------------------------------------
        Check("SendOffer офлайн-пользователю возвращает false",
            !await alice.Connection.InvokeAsync<bool>("SendOffer", "user3", "user1", offer));

        Check("HangUp офлайн-пользователю возвращает false",
            !await alice.Connection.InvokeAsync<bool>("HangUp", "user3"));

        // --- HangUp ------------------------------------------------------------
        Check("HangUp -> user1 доставлен", await bob.Connection.InvokeAsync<bool>("HangUp", "user1"));
        Check("user1 получил PeerHungUp", await alice.WaitForHangUpAsync());

        // --- Валидация входа ---------------------------------------------------
        Check("Register('') отклонён с HubException",
            await ThrowsHubExceptionAsync(() => alice.Connection.InvokeAsync<bool>("Register", "   ")));

        // carol подключается, но НЕ вызывает Register — такой клиент не имеет права слать сигналы.
        var carol = await Peer.ConnectAsync("user3", hubUrl);
        await using (carol)
        {
            Check("SendAnswer без регистрации отклонён с HubException",
                await ThrowsHubExceptionAsync(() => carol.Connection.InvokeAsync<bool>("SendAnswer", "user2", answer)));
        }

        // --- Перехват занятого ID ---------------------------------------------
        var clone = await Peer.ConnectAsync("user1", hubUrl);
        Check("Второе соединение заняло ID 'user1'", await clone.Connection.InvokeAsync<bool>("Register", "user1"));
        Check("Старое соединение получило RegistrationLost", await alice.WaitForRegistrationLostAsync());

        Check("Перехваченное соединение больше не может отправлять сигналы",
            await ThrowsHubExceptionAsync(() => alice.Connection.InvokeAsync<bool>("SendAnswer", "user2", answer)));

        Check("Новое соединение с тем же ID работает",
            await clone.Connection.InvokeAsync<bool>("SendAnswer", "user2", answer));

        var answerAfterTakeover = await bob.WaitForAnswerAsync();
        Check("user2 получил Answer от нового соединения", answerAfterTakeover == answer, answerAfterTakeover ?? "таймаут");

        // --- Освобождение ID при disconnect -----------------------------------
        await clone.DisposeAsync();
        var released = await WaitUntilAsync(async () =>
        {
            var snapshot = await http.GetFromJsonAsync<OnlineUsers>("/api/users");
            return snapshot is not null && !snapshot.Users.Contains("user1");
        });

        Check("После disconnect ID 'user1' освобождён в /api/users", released);

        Check("Повторный Register('user1') на освободившемся ID работает",
            await alice.Connection.InvokeAsync<bool>("Register", "user1"));
    }

    private static void Check(string name, bool ok, string? detail = null)
    {
        _checks++;

        if (!ok)
        {
            _failures.Add(name);
        }

        var suffix = string.IsNullOrEmpty(detail) ? string.Empty : $"  [{Trim(detail)}]";
        Console.WriteLine($"[{(ok ? "PASS" : "FAIL")}] {name}{suffix}");
    }

    private static string Trim(string value, int max = 120) =>
        value.Length <= max ? value : value[..max] + "...";

    private static async Task<bool> ThrowsHubExceptionAsync(Func<Task> action)
    {
        try
        {
            await action();
            return false;
        }
        catch (HubException)
        {
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static async Task<bool> WaitUntilAsync(Func<Task<bool>> condition, int attempts = 20)
    {
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            if (await condition())
            {
                return true;
            }

            await Task.Delay(150);
        }

        return false;
    }

    private static string NormalizeBaseUrl(string url)
    {
        url = url.Trim().TrimEnd('/');

        if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            url = "http://" + url;
        }

        return url;
    }

    private sealed record OnlineUsers(int Count, string[] Users);

    private sealed record OfferEvent(string CallerId, string Offer);

    /// <summary>
    /// Обёртка над тестовым SignalR-клиентом: хранит последние полученные события
    /// в TaskCompletionSource, чтобы сценарий читался линейно.
    /// </summary>
    private sealed class Peer : IAsyncDisposable
    {
        private readonly TaskCompletionSource<OfferEvent> _offer = NewTcs<OfferEvent>();
        private readonly TaskCompletionSource<string> _answer = NewTcs<string>();
        private readonly TaskCompletionSource<string> _iceCandidate = NewTcs<string>();
        private readonly TaskCompletionSource<bool> _hangUp = NewTcs<bool>();
        private readonly TaskCompletionSource<bool> _registrationLost = NewTcs<bool>();

        private Peer(string name, HubConnection connection)
        {
            Name = name;
            Connection = connection;
        }

        public string Name { get; }

        public HubConnection Connection { get; }

        public static async Task<Peer> ConnectAsync(string name, string hubUrl)
        {
            var connection = new HubConnectionBuilder()
                .WithUrl(hubUrl)
                .Build();

            var peer = new Peer(name, connection);

            connection.On<string, string>("OfferReceived",
                (callerId, offer) => peer._offer.TrySetResult(new OfferEvent(callerId, offer)));
            connection.On<string>("AnswerReceived",
                answer => peer._answer.TrySetResult(answer));
            connection.On<string>("IceCandidateReceived",
                candidate => peer._iceCandidate.TrySetResult(candidate));
            connection.On("PeerHungUp",
                () => peer._hangUp.TrySetResult(true));
            connection.On("RegistrationLost",
                () => peer._registrationLost.TrySetResult(true));
            connection.Reconnecting += error =>
            {
                Console.WriteLine($"[warn] {peer.Name}: reconnecting after {error?.Message}");
                return Task.CompletedTask;
            };
            connection.Closed += error =>
            {
                Console.WriteLine($"[warn] {peer.Name}: connection closed: {error?.Message ?? "no error"}");
                return Task.CompletedTask;
            };

            await connection.StartAsync();
            return peer;
        }

        public Task<OfferEvent?> WaitForOfferAsync() => WaitAsync(_offer);

        public Task<string?> WaitForAnswerAsync() => WaitAsync(_answer);

        public Task<string?> WaitForIceCandidateAsync() => WaitAsync(_iceCandidate);

        public Task<bool> WaitForHangUpAsync() => WaitAsync(_hangUp);

        public Task<bool> WaitForRegistrationLostAsync() => WaitAsync(_registrationLost);

        public ValueTask DisposeAsync() => Connection.DisposeAsync();

        private static TaskCompletionSource<T> NewTcs<T>() =>
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        private static async Task<T?> WaitAsync<T>(TaskCompletionSource<T> source)
        {
            var completed = await Task.WhenAny(source.Task, Task.Delay(EventTimeout));
            return completed == source.Task ? await source.Task : default;
        }
    }
}

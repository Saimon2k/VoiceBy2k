using CallServer.Services;
using Microsoft.AspNetCore.SignalR;

namespace CallServer.Hubs;

/// <summary>
/// Единственный хаб сигналинга. Отвечает только за пересылку WebRTC-сигналов
/// между двумя участниками звонка: SDP Offer/Answer, ICE-кандидаты и HangUp.
/// Никакой регистрации, БД и истории звонков — согласно ограничениям MVP.
/// </summary>
/// <remarks>
/// Контракт сервер -&gt; клиент (имена событий, которые слушает MAUI-клиент):
/// <list type="bullet">
///   <item><c>OfferReceived(string callerId, string sdpOffer)</c></item>
///   <item><c>AnswerReceived(string sdpAnswer)</c></item>
///   <item><c>IceCandidateReceived(string candidateJson)</c></item>
///   <item><c>PeerHungUp()</c></item>
///   <item><c>RegistrationLost()</c> — этот ID перехватило другое соединение.</item>
/// </list>
/// Все методы хаба возвращают <c>bool</c>: <c>true</c> — сигнал доставлен адресату,
/// <c>false</c> — адресат не в сети. Это позволяет клиенту писать в лог понятную причину,
/// а не ловить таймауты.
/// </remarks>
public sealed class SignalingHub : Hub
{
    private const int MaxUserIdLength = 64;

    private readonly SignalingDirectory _directory;
    private readonly ILogger<SignalingHub> _logger;

    public SignalingHub(SignalingDirectory directory, ILogger<SignalingHub> logger)
    {
        _directory = directory;
        _logger = logger;
    }

    public override async Task OnConnectedAsync()
    {
        _logger.LogInformation("SignalR connected: {ConnectionId}", Context.ConnectionId);
        await base.OnConnectedAsync();
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        if (_directory.Unregister(Context.ConnectionId, out var userId))
        {
            _logger.LogInformation(
                "SignalR disconnected: {ConnectionId} (user '{UserId}'), reason: {Reason}",
                Context.ConnectionId,
                userId,
                exception?.Message ?? "client closed connection");
        }
        else
        {
            _logger.LogInformation("SignalR disconnected: {ConnectionId} (not registered)", Context.ConnectionId);
        }

        await base.OnDisconnectedAsync(exception);
    }

    /// <summary>
    /// Привязывает <see cref="Hub.Context"/>.<c>ConnectionId</c> к введённому вручную ID.
    /// Повторная регистрация того же ID с другого устройства вытесняет старую сессию.
    /// </summary>
    public async Task<bool> Register(string userId)
    {
        userId = ValidateUserId(userId);

        var displacedConnectionId = _directory.Register(userId, Context.ConnectionId);

        if (displacedConnectionId is not null)
        {
            _logger.LogWarning(
                "User id '{UserId}' re-registered: {OldConnectionId} -> {NewConnectionId}",
                userId,
                displacedConnectionId,
                Context.ConnectionId);

            await Clients.Client(displacedConnectionId).SendAsync("RegistrationLost");
        }

        _logger.LogInformation("Registered user '{UserId}' -> {ConnectionId}", userId, Context.ConnectionId);
        return true;
    }

    /// <summary>
    /// Пересылает SDP Offer вызываемому абоненту.
    /// </summary>
    /// <param name="targetUserId">ID вызываемого (например, "user2").</param>
    /// <param name="callerId">ID звонящего; если соединение зарегистрировано, используется
    /// серверный ID, чтобы клиент не мог подставить чужое имя по ошибке.</param>
    /// <param name="sdpOffer">SDP Offer в виде JSON-строки (формат SIPSorcery/WebRTC).</param>
    /// <returns><c>false</c>, если адресат не в сети.</returns>
    public async Task<bool> SendOffer(string targetUserId, string callerId, string sdpOffer)
    {
        var target = ValidateUserId(targetUserId);

        if (string.IsNullOrWhiteSpace(sdpOffer))
        {
            throw new HubException("SDP offer не может быть пустым.");
        }

        var effectiveCallerId = ResolveCallerId(callerId);

        if (!_directory.TryGetConnectionId(target, out var targetConnectionId))
        {
            _logger.LogWarning(
                "Offer from '{CallerId}' is not delivered: user '{TargetUserId}' is offline.",
                effectiveCallerId,
                target);

            return false;
        }

        await Clients.Client(targetConnectionId).SendAsync("OfferReceived", effectiveCallerId, sdpOffer);

        _logger.LogInformation(
            "Offer routed '{CallerId}' -> '{TargetUserId}' ({OfferLength} chars)",
            effectiveCallerId,
            target,
            sdpOffer.Length);

        return true;
    }

    /// <summary>
    /// Пересылает SDP Answer инициатору звонка. Отправитель определяется по зарегистрированному
    /// соединению, поэтому в сигнатуре нет callerId (см. план, Шаг 1, п. 3).
    /// </summary>
    public async Task<bool> SendAnswer(string targetUserId, string sdpAnswer)
    {
        var target = ValidateUserId(targetUserId);

        if (string.IsNullOrWhiteSpace(sdpAnswer))
        {
            throw new HubException("SDP answer не может быть пустым.");
        }

        var senderId = ResolveCallerId(null);

        if (!_directory.TryGetConnectionId(target, out var targetConnectionId))
        {
            _logger.LogWarning(
                "Answer from '{SenderId}' is not delivered: user '{TargetUserId}' is offline.",
                senderId,
                target);

            return false;
        }

        await Clients.Client(targetConnectionId).SendAsync("AnswerReceived", sdpAnswer);

        _logger.LogInformation(
            "Answer routed '{SenderId}' -> '{TargetUserId}' ({AnswerLength} chars)",
            senderId,
            target,
            sdpAnswer.Length);

        return true;
    }

    /// <summary>
    /// Пересылает ICE-кандидата собеседнику. Кандидат передаётся как непрозрачная строка
    /// (JSON, сериализованный клиентом), сервер его не разбирает.
    /// </summary>
    public async Task<bool> SendIceCandidate(string targetUserId, string candidateJson)
    {
        var target = ValidateUserId(targetUserId);

        if (string.IsNullOrWhiteSpace(candidateJson))
        {
            throw new HubException("ICE candidate не может быть пустым.");
        }

        var senderId = ResolveCallerId(null);

        if (!_directory.TryGetConnectionId(target, out var targetConnectionId))
        {
            _logger.LogWarning(
                "ICE candidate from '{SenderId}' is not delivered: user '{TargetUserId}' is offline.",
                senderId,
                target);

            return false;
        }

        await Clients.Client(targetConnectionId).SendAsync("IceCandidateReceived", candidateJson);

        _logger.LogDebug("ICE candidate routed '{SenderId}' -> '{TargetUserId}'", senderId, target);

        return true;
    }

    /// <summary>
    /// Уведомляет собеседника о завершении звонка. Сервер не хранит состояние звонка,
    /// поэтому после пересылки события отправитель сам закрывает RTCPeerConnection.
    /// </summary>
    public async Task<bool> HangUp(string targetUserId)
    {
        var target = ValidateUserId(targetUserId);
        var senderId = ResolveCallerId(null);

        if (!_directory.TryGetConnectionId(target, out var targetConnectionId))
        {
            _logger.LogInformation(
                "HangUp from '{SenderId}': user '{TargetUserId}' is already offline.",
                senderId,
                target);

            return false;
        }

        await Clients.Client(targetConnectionId).SendAsync("PeerHungUp");

        _logger.LogInformation("HangUp routed '{SenderId}' -> '{TargetUserId}'", senderId, target);
        return true;
    }

    private static string ValidateUserId(string userId)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            throw new HubException("User ID не может быть пустым.");
        }

        userId = userId.Trim();

        if (userId.Length > MaxUserIdLength)
        {
            throw new HubException($"User ID слишком длинный (максимум {MaxUserIdLength} символов).");
        }

        return userId;
    }

    /// <summary>
    /// Берёт ID отправителя из реестра (надёжнее, чем присланный клиентом параметр).
    /// Если соединение не зарегистрировано — падаем с понятной ошибкой.
    /// </summary>
    private string ResolveCallerId(string? claimedCallerId)
    {
        if (_directory.TryGetUserId(Context.ConnectionId, out var registeredUserId))
        {
            if (!string.IsNullOrWhiteSpace(claimedCallerId) &&
                !string.Equals(claimedCallerId, registeredUserId, StringComparison.Ordinal))
            {
                _logger.LogWarning(
                    "Client {ConnectionId} claimed callerId '{Claimed}', registered as '{Registered}'. Using registered id.",
                    Context.ConnectionId,
                    claimedCallerId,
                    registeredUserId);
            }

            return registeredUserId;
        }

        throw new HubException("Сначала вызовите Register(userId), затем отправляйте сигналы.");
    }
}

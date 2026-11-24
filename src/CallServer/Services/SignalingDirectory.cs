using System.Collections.Concurrent;

namespace CallServer.Services;

/// <summary>
/// Потокобезопасный реестр «пользователь &lt;-&gt; SignalR-соединение».
/// Хранит два <see cref="ConcurrentDictionary{TKey,TValue}"/>: прямой (userId -&gt; connectionId)
/// и обратный (connectionId -&gt; userId), чтобы при обрыве связи можно было корректно
/// удалить привязку и не «утащить» чужую регистрацию.
/// </summary>
public sealed class SignalingDirectory
{
    private readonly ConcurrentDictionary<string, string> _userIdToConnectionId =
        new(StringComparer.Ordinal);

    private readonly ConcurrentDictionary<string, string> _connectionIdToUserId =
        new(StringComparer.Ordinal);

    /// <summary>ID всех пользователей, которые сейчас онлайн.</summary>
    public IReadOnlyList<string> OnlineUsers =>
        _userIdToConnectionId.Keys.OrderBy(static id => id, StringComparer.Ordinal).ToArray();

    /// <summary>Пробует найти активное соединение пользователя.</summary>
    public bool TryGetConnectionId(string userId, out string connectionId) =>
        _userIdToConnectionId.TryGetValue(userId, out connectionId!);

    /// <summary>Пробует определить, под каким userId зарегистрировано соединение.</summary>
    public bool TryGetUserId(string connectionId, out string userId) =>
        _connectionIdToUserId.TryGetValue(connectionId, out userId!);

    /// <summary>
    /// Регистрирует соединение за пользователем.
    /// Если userId уже занят ДРУГИМ соединением, прежняя привязка снимается,
    /// а её connectionId возвращается вызывающему — чтобы тот мог уведомить
    /// старый клиент о потере регистрации (например, после перезапуска приложения).
    /// Если это же соединение регистрируется повторно (в том числе под новым ID),
    /// старая привязка корректно зачищается.
    /// </summary>
    /// <returns>connectionId вытесненного соединения или <c>null</c>, если вытеснения не было.</returns>
    public string? Register(string userId, string connectionId)
    {
        // Соединение могло уже быть зарегистрировано под другим ID (повторный Register).
        if (_connectionIdToUserId.TryGetValue(connectionId, out var previousUserId) &&
            !string.Equals(previousUserId, userId, StringComparison.Ordinal) &&
            _userIdToConnectionId.TryGetValue(previousUserId, out var previousMapping) &&
            string.Equals(previousMapping, connectionId, StringComparison.Ordinal))
        {
            _userIdToConnectionId.TryRemove(previousUserId, out _);
        }

        _connectionIdToUserId[connectionId] = userId;

        string? displacedConnectionId = null;

        while (true)
        {
            if (_userIdToConnectionId.TryAdd(userId, connectionId))
            {
                break;
            }

            if (!_userIdToConnectionId.TryGetValue(userId, out var existingConnectionId))
            {
                // Привязку успели удалить — пробуем ещё раз.
                continue;
            }

            if (string.Equals(existingConnectionId, connectionId, StringComparison.Ordinal))
            {
                // Уже зарегистрированы за этим пользователем.
                break;
            }

            // Атомарно перехватываем привязку у старого соединения.
            if (_userIdToConnectionId.TryUpdate(userId, connectionId, existingConnectionId))
            {
                displacedConnectionId = existingConnectionId;
                break;
            }
        }

        if (displacedConnectionId is not null &&
            _connectionIdToUserId.TryGetValue(displacedConnectionId, out var displacedUserId) &&
            string.Equals(displacedUserId, userId, StringComparison.Ordinal))
        {
            _connectionIdToUserId.TryRemove(displacedConnectionId, out _);
        }

        return displacedConnectionId;
    }

    /// <summary>
    /// Удаляет привязку соединения (вызывается при disconnect).
    /// Прямая привязка удаляется только если она всё ещё указывает на это соединение,
    /// чтобы не снести регистрацию более нового клиента с тем же ID.
    /// </summary>
    /// <returns><c>true</c>, если привязка существовала; <paramref name="userId"/> — освобождённый ID.</returns>
    public bool Unregister(string connectionId, out string? userId)
    {
        userId = null;

        if (!_connectionIdToUserId.TryRemove(connectionId, out var removedUserId))
        {
            return false;
        }

        userId = removedUserId;

        if (_userIdToConnectionId.TryGetValue(removedUserId, out var mappedConnectionId) &&
            string.Equals(mappedConnectionId, connectionId, StringComparison.Ordinal))
        {
            _userIdToConnectionId.TryRemove(removedUserId, out _);
        }

        return true;
    }
}

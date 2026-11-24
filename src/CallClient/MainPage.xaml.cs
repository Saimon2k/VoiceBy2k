using System.Text;
using CallClient.Services;
using Microsoft.Maui.ApplicationModel;
using Microsoft.Maui.Storage;

namespace CallClient;

/// <summary>
/// Шаг 5: единственная страница приложения — адрес сервера, свой ID, ID собеседника,
/// кнопки Connect/Call/Answer/Hang Up и живой лог для отладки прямо на телефоне.
/// </summary>
public partial class MainPage : ContentPage
{
    private const int MaxLogLines = 300;

    private readonly WebRtcCallService _callService;
    private readonly Queue<string> _logLines = new();
    private readonly StringBuilder _logBuilder = new();

    private string? _incomingCaller;

    public MainPage(WebRtcCallService callService)
    {
        InitializeComponent();

        _callService = callService;
        _callService.Log += OnServiceLog;
        _callService.StateChanged += OnServiceStateChanged;
        _callService.IncomingCall += OnIncomingCall;
        _callService.AudioFailed += OnAudioFailed;

        // Последние значения запоминаем между запусками приложения.
        ServerUrlEntry.Text = Preferences.Default.Get("server_url", "http://10.0.2.2:5000");
        MyIdEntry.Text = Preferences.Default.Get("my_id", "user1");
        TargetIdEntry.Text = Preferences.Default.Get("target_id", "user2");
    }

    // --- Обработчики кнопок ---------------------------------------------------

    private async void OnConnectClicked(object? sender, EventArgs e)
    {
        var serverUrl = ServerUrlEntry.Text?.Trim();
        var myId = MyIdEntry.Text?.Trim();

        if (string.IsNullOrWhiteSpace(serverUrl) || string.IsNullOrWhiteSpace(myId))
        {
            AppendLog("Укажите адрес сервера и свой ID.");
            return;
        }

        ConnectButton.IsEnabled = false;
        ConnectButton.Text = "Подключение...";

        try
        {
            // Разрешение на микрофон запрашиваем до подключения (MVP: оба экрана активны).
            var permission = await Permissions.RequestAsync<Permissions.Microphone>();
            AppendLog(permission == PermissionStatus.Granted
                ? "Разрешение на микрофон выдано."
                : $"Нет разрешения на микрофон ({permission}) — звук передаваться не будет.");

            Preferences.Default.Set("server_url", serverUrl);
            Preferences.Default.Set("my_id", myId);

            await _callService.ConnectAsync(serverUrl, myId);

            ConnectButton.Text = "Подключено";
            CallButton.IsEnabled = true;
        }
        catch (Exception ex)
        {
            AppendLog($"Ошибка подключения: {ex.Message}");
            ConnectButton.IsEnabled = true;
            ConnectButton.Text = "Подключиться";
        }
    }

    private async void OnCallClicked(object? sender, EventArgs e)
    {
        var targetId = TargetIdEntry.Text?.Trim();
        if (string.IsNullOrWhiteSpace(targetId))
        {
            AppendLog("Укажите ID собеседника.");
            return;
        }

        try
        {
            Preferences.Default.Set("target_id", targetId);
            CallButton.IsEnabled = false;
            HangUpButton.IsEnabled = true;
            await _callService.StartCallAsync(targetId);
        }
        catch (Exception ex)
        {
            AppendLog($"Ошибка звонка: {ex.Message}");
            CallButton.IsEnabled = _callService.IsSignalRConnected;
            HangUpButton.IsEnabled = false;
        }
    }

    private async void OnAnswerClicked(object? sender, EventArgs e)
    {
        try
        {
            AnswerButton.IsEnabled = false;
            await _callService.AnswerAsync();
        }
        catch (Exception ex)
        {
            AppendLog($"Ошибка ответа: {ex.Message}");
        }
    }

    private async void OnHangUpClicked(object? sender, EventArgs e)
    {
        try
        {
            HangUpButton.IsEnabled = false;
            AnswerButton.IsEnabled = false;
            await _callService.HangUpAsync();
        }
        catch (Exception ex)
        {
            AppendLog($"Ошибка завершения звонка: {ex.Message}");
        }
    }

    // --- События сервиса (всегда через UI-поток) ------------------------------

    private void OnServiceLog(string line) =>
        MainThread.BeginInvokeOnMainThread(() => AppendLog(line));

    private void OnServiceStateChanged(CallState state) =>
        MainThread.BeginInvokeOnMainThread(() => ApplyState(state));

    private void OnAudioFailed(string message) => MainThread.BeginInvokeOnMainThread(() =>
    {
        AppendLog("ВНИМАНИЕ: " + message);
        if (_callService.State == CallState.InCall)
        {
            StatusLabel.Text = "В звонке, но аудио не запущено";
        }
    });

    private void OnIncomingCall(string callerId) => MainThread.BeginInvokeOnMainThread(() =>
    {
        _incomingCaller = callerId;
        StatusLabel.Text = $"Входящий звонок от {callerId}";
        AnswerButton.IsEnabled = true;
        HangUpButton.IsEnabled = true;
    });

    private void ApplyState(CallState state)
    {
        switch (state)
        {
            case CallState.Idle:
                if (_callService.IsSignalRConnected)
                {
                    StatusLabel.Text = "Подключено к серверу, не в звонке";
                    ConnectButton.Text = "Подключено";
                    ConnectButton.IsEnabled = true;
                    CallButton.IsEnabled = true;
                }
                else
                {
                    StatusLabel.Text = "Не подключено";
                    ConnectButton.Text = "Подключиться";
                    ConnectButton.IsEnabled = true;
                    CallButton.IsEnabled = false;
                }

                AnswerButton.IsEnabled = false;
                HangUpButton.IsEnabled = false;
                ConnectButton.IsEnabled = true;
                _incomingCaller = null;
                break;

            case CallState.Connecting:
                StatusLabel.Text = "Установка соединения...";
                CallButton.IsEnabled = false;
                AnswerButton.IsEnabled = false;
                HangUpButton.IsEnabled = true;
                ConnectButton.IsEnabled = false;
                break;

            case CallState.Ringing:
                _incomingCaller ??= _callService.PeerUserId;
                StatusLabel.Text = _incomingCaller is null
                    ? "Входящий звонок"
                    : $"Входящий звонок от {_incomingCaller}";
                AnswerButton.IsEnabled = true;
                HangUpButton.IsEnabled = true;
                CallButton.IsEnabled = false;
                ConnectButton.IsEnabled = false;
                break;

            case CallState.InCall:
                StatusLabel.Text = "В звонке (PCMU, 8 кГц)";
                AnswerButton.IsEnabled = false;
                HangUpButton.IsEnabled = true;
                CallButton.IsEnabled = false;
                ConnectButton.IsEnabled = false;
                _incomingCaller = null;
                break;

            case CallState.Ended:
                StatusLabel.Text = "Звонок завершён";
                AnswerButton.IsEnabled = false;
                HangUpButton.IsEnabled = false;
                CallButton.IsEnabled = _callService.IsSignalRConnected;
                ConnectButton.IsEnabled = true;
                _incomingCaller = null;
                break;
        }
    }

    // --- Лог ------------------------------------------------------------------

    private void AppendLog(string line)
    {
        _logLines.Enqueue(line);
        while (_logLines.Count > MaxLogLines)
        {
            _logLines.Dequeue();
        }

        _logBuilder.Clear();
        foreach (var item in _logLines)
        {
            _logBuilder.AppendLine(item);
        }

        LogLabel.Text = _logBuilder.ToString();

        // Прокручиваем к последней строке после перерасчёта layout.
        Dispatcher.Dispatch(async () =>
        {
            try
            {
                await Task.Delay(30);
                await LogScroll.ScrollToAsync(0, LogScroll.ContentSize.Height, false);
            }
            catch
            {
                // прокрутка — не критично для работы звонка
            }
        });
    }
}

using CallClient.Audio;
using CallClient.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CallClient;

public static class MauiProgram
{
	public static MauiApp CreateMauiApp()
	{
		var builder = MauiApp.CreateBuilder();
		builder
			.UseMauiApp<App>()
			.ConfigureFonts(fonts =>
			{
				fonts.AddFont("OpenSans-Regular.ttf", "OpenSansRegular");
				fonts.AddFont("OpenSans-Semibold.ttf", "OpenSansSemibold");
			});

		// Шаги 3–5: аудио-эндпоинт, сервис звонка и единственная страница.
		builder.Services.AddSingleton<AndroidAudioEndPoint>();
		builder.Services.AddSingleton<WebRtcCallService>();
		builder.Services.AddSingleton<MainPage>();

#if DEBUG
		builder.Logging.AddDebug();
#endif

		var app = builder.Build();

		// SIPSorcery пишет свою диагностику через Microsoft.Extensions.Logging.
		SIPSorcery.LogFactory.Set(app.Services.GetRequiredService<ILoggerFactory>());

		return app;
	}
}

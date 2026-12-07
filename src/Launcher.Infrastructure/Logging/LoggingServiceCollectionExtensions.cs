using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Serilog.Extensions.Logging;

namespace Launcher.Infrastructure.Logging;

public static class LoggingServiceCollectionExtensions
{
    public static IServiceCollection AddLauncherLogging(
        this IServiceCollection services,
        string? directory)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddSingleton(_ => new LauncherLog(directory));
        services.AddSingleton<ILoggingStatus>(provider => provider.GetRequiredService<LauncherLog>());
        services.AddSingleton<ILoggerProvider>(provider =>
            new SerilogLoggerProvider(provider.GetRequiredService<LauncherLog>().Logger, dispose: false));
        services.AddLogging();

        return services;
    }
}

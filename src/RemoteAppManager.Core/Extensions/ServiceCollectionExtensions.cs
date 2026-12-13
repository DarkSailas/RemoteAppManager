using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using RemoteAppManager.Core.Interfaces;
using RemoteAppManager.Core.Models;
using RemoteAppManager.Core.Services;

namespace RemoteAppManager.Core.Extensions;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddRemoteAppManagerCore(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<RdsBrokerConfig>(configuration.GetSection("RdsBroker"));
        services.Configure<ActiveDirectoryConfig>(configuration.GetSection("ActiveDirectory"));
        services.Configure<CacheCleanerConfig>(configuration.GetSection("CacheCleaner"));
        services.Configure<AuditLogConfig>(configuration.GetSection("AuditLog"));

        services.AddSingleton<IAuditLogService, AuditLogService>();
        services.AddSingleton<IActiveDirectoryAuthService, ActiveDirectoryAuthService>();
        services.AddSingleton<IRdsBrokerService, RdsBrokerService>();
        services.AddSingleton<ISessionManagerService, SessionManagerService>();
        services.AddSingleton<IOneSCacheCleanerService, OneSCacheCleanerService>();

        return services;
    }
}

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RemoteAppManager.Core.Interfaces;
using RemoteAppManager.Core.Models;

namespace RemoteAppManager.Web.Workers;

public sealed class RdsRefreshBackgroundWorker : BackgroundService
{
    private readonly ILogger<RdsRefreshBackgroundWorker> _logger;
    private readonly IRdsBrokerService _brokerService;
    private readonly RdsBrokerConfig _config;

    public RdsRefreshBackgroundWorker(
        IRdsBrokerService brokerService,
        IOptions<RdsBrokerConfig> config,
        ILogger<RdsRefreshBackgroundWorker> logger)
    {
        _brokerService = brokerService;
        _config = config.Value;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_config.EnableRemoteMonitoring || _config.ManualRefreshOnly)
        {
            _logger.LogInformation("Remote RDS monitoring is disabled or set to ManualRefreshOnly; serving the saved snapshot without warm-up");
            return;
        }
        _logger.LogInformation("RDS Background Warmup Worker started. Broker: {Broker}", _config.BrokerHost);

        try
        {
            // Only the sessions are warmed up, from the session hosts. The broker is not contacted at startup:
            // its structure is read when someone signs in or presses «Обновить»
            await Task.Delay(2000, stoppingToken);
            if (_brokerService.GetStatus().HostsTotal == 0)
            {
                _logger.LogInformation("No saved farm structure yet; it will be read from the broker at the first sign-in");
                return;
            }

            await _brokerService.RefreshSessionsAsync(stoppingToken);
            _logger.LogInformation("Initial RDS sessions warm-up completed");
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Initial RDS cache warm-up failed");
        }
    }
}

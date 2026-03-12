using SentinelAI.Services;

namespace SentinelAI.Workers
{
    public class MonitoringWorker : BackgroundService
    {
        private readonly IServiceScopeFactory _scopeFactory;
        private readonly MonitoringService _monitoringService;
        private readonly AnomalyDetectionService _anomalyDetectionService;
        private readonly ILogger<MonitoringWorker> _logger;

        public MonitoringWorker(
            IServiceScopeFactory scopeFactory,
            MonitoringService monitoringService,
            AnomalyDetectionService anomalyDetectionService,
            ILogger<MonitoringWorker> logger)
        {
            _scopeFactory = scopeFactory;
            _monitoringService = monitoringService;
            _anomalyDetectionService = anomalyDetectionService;
            _logger = logger;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            _logger.LogInformation("MonitoringWorker started. Waiting 5s for app warmup...");
            await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);

            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    var apis = await _monitoringService.GetActiveApisAsync();
                    _logger.LogInformation("Checking {Count} active APIs...", apis.Count);

                    foreach (var api in apis)
                    {
                        if (stoppingToken.IsCancellationRequested) break;

                        try
                        {
                            var log = await _monitoringService.CheckApiAsync(api);
                            await _monitoringService.SaveLogAsync(log);

                            _logger.LogInformation(
                                "API '{Name}' → {StatusCode} in {ResponseTime:F0}ms",
                                api.Name, log.StatusCode, log.ResponseTime);

                            // Run anomaly detection
                            var isAnomaly = await _anomalyDetectionService.AnalyzeAsync(log);
                            if (isAnomaly)
                            {
                                _logger.LogWarning("⚠ Anomaly detected for API '{Name}'", api.Name);
                            }
                        }
                        catch (Exception ex)
                        {
                            _logger.LogError(ex, "Error monitoring API '{Name}'", api.Name);
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error in monitoring cycle");
                }

                // Wait 30 seconds before next cycle
                await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);
            }

            _logger.LogInformation("MonitoringWorker stopped.");
        }
    }
}

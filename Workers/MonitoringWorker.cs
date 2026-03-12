using Microsoft.EntityFrameworkCore;
using SentinelAI.Data;
using SentinelAI.Services;
using System.Collections.Concurrent;

namespace SentinelAI.Workers
{
    public class MonitoringWorker : BackgroundService
    {
        private readonly IServiceScopeFactory _scopeFactory;
        private readonly MonitoringService _monitoringService;
        private readonly AnomalyDetectionService _anomalyDetectionService;
        private readonly ILogger<MonitoringWorker> _logger;

        // Track last check time per API for per-API interval support
        private readonly ConcurrentDictionary<int, DateTime> _lastChecked = new();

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

                    foreach (var api in apis)
                    {
                        if (stoppingToken.IsCancellationRequested) break;

                        // ── Per-API interval check ────────────────────────
                        var now = DateTime.UtcNow;
                        var lastCheck = _lastChecked.GetValueOrDefault(api.Id, DateTime.MinValue);
                        var intervalSeconds = api.CheckInterval > 0 ? api.CheckInterval : 30;

                        if ((now - lastCheck).TotalSeconds < intervalSeconds)
                            continue; // Not time yet for this API

                        _lastChecked[api.Id] = now;

                        try
                        {
                            var log = await _monitoringService.CheckApiAsync(api);
                            await _monitoringService.SaveLogAsync(log);

                            _logger.LogInformation(
                                "API '{Name}' → {StatusCode} in {ResponseTime:F0}ms (interval: {Interval}s)",
                                api.Name, log.StatusCode, log.ResponseTime, intervalSeconds);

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

                // Tick every 1 second to allow fine-grained per-API intervals
                await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
            }

            _logger.LogInformation("MonitoringWorker stopped.");
        }
    }
}

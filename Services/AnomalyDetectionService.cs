using Microsoft.EntityFrameworkCore;
using Microsoft.ML;
using Microsoft.ML.Data;
using Microsoft.ML.Transforms.TimeSeries;
using SentinelAI.Data;
using SentinelAI.Models;

namespace SentinelAI.Services
{
    /// <summary>
    /// ML.NET-powered anomaly detection using IID Spike Detection
    /// and weighted failure probability prediction.
    /// </summary>
    public class AnomalyDetectionService
    {
        private readonly IServiceScopeFactory _scopeFactory;
        private readonly ILogger<AnomalyDetectionService> _logger;
        private readonly MLContext _mlContext;

        private const int RollingWindowSize = 20;
        private const double SpikeConfidence = 95.0;

        // ML.NET data class for time-series spike detection
        public class LatencyData
        {
            public float ResponseTime { get; set; }
        }

        public class LatencyPrediction
        {
            [VectorType(3)]
            public double[] Prediction { get; set; } = Array.Empty<double>();
        }

        public AnomalyDetectionService(
            IServiceScopeFactory scopeFactory,
            ILogger<AnomalyDetectionService> logger)
        {
            _scopeFactory = scopeFactory;
            _logger = logger;
            _mlContext = new MLContext(seed: 0);
        }

        /// <summary>
        /// Analyze a log entry using ML.NET IID Spike Detection.
        /// Returns true if an anomaly was detected and an incident was created.
        /// </summary>
        public async Task<bool> AnalyzeAsync(ApiLog log)
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<SentinelDbContext>();

            // Get recent logs for ML analysis
            var recentLogs = await db.api_logs
                .Where(l => l.ApiId == log.ApiId && l.Id != log.Id)
                .OrderByDescending(l => l.Timestamp)
                .Take(RollingWindowSize)
                .ToListAsync();

            bool isAnomaly = false;
            string incidentType = "";
            string severity = "medium";
            double rollingAvg = recentLogs.Count > 0 ? recentLogs.Average(l => l.ResponseTime) : log.ResponseTime;

            // ── ML.NET Spike Detection ────────────────────────────────
            if (recentLogs.Count >= 8)
            {
                isAnomaly = DetectSpikeWithMlNet(recentLogs, log);
                if (isAnomaly)
                {
                    incidentType = "high_latency";
                    severity = log.ResponseTime > rollingAvg * 5 ? "critical" : "high";
                    _logger.LogWarning(
                        "ML.NET spike detected for API {ApiId}: {ResponseTime}ms (avg: {Average}ms)",
                        log.ApiId, log.ResponseTime, rollingAvg);
                }
            }

            // ── HTTP error detection ──────────────────────────────────
            if (log.StatusCode >= 500)
            {
                isAnomaly = true;
                incidentType = "failure";
                severity = "critical";
                _logger.LogWarning(
                    "Server error detected for API {ApiId}: HTTP {StatusCode}",
                    log.ApiId, log.StatusCode);
            }
            else if (log.StatusCode >= 400)
            {
                isAnomaly = true;
                incidentType = "failure";
                severity = "high";
            }
            else if (log.StatusCode == 0)
            {
                isAnomaly = true;
                incidentType = "failure";
                severity = "critical";
            }

            if (isAnomaly)
            {
                // Mark the log
                var logEntry = await db.api_logs.FindAsync(log.Id);
                if (logEntry != null) logEntry.IsAnomaly = true;

                // ── Deduplication: skip if same API already has an unresolved incident ──
                var existingIncident = await db.incidents
                    .AnyAsync(i => i.ApiId == log.ApiId && i.IncidentType == incidentType && !i.IsResolved);

                if (!existingIncident)
                {
                    var api = await db.apis.FindAsync(log.ApiId);
                    var incident = new Incident
                    {
                        ApiId = log.ApiId,
                        IncidentType = incidentType,
                        Severity = severity,
                        Timestamp = DateTime.UtcNow,
                        AiSummary = GenerateSummary(api?.Name ?? "Unknown", log, rollingAvg, incidentType)
                    };

                    db.incidents.Add(incident);
                    _logger.LogWarning("New incident created for API {ApiId}: {Type}", log.ApiId, incidentType);
                }
                else
                {
                    _logger.LogInformation("Skipped duplicate incident for API {ApiId}: {Type} (unresolved exists)", log.ApiId, incidentType);
                }

                await db.SaveChangesAsync();
            }

            return isAnomaly;
        }

        /// <summary>
        /// Uses ML.NET IID Spike Estimator to detect latency spikes.
        /// </summary>
        private bool DetectSpikeWithMlNet(List<ApiLog> recentLogs, ApiLog currentLog)
        {
            try
            {
                // Build data: historical + current (oldest first)
                var data = recentLogs
                    .OrderBy(l => l.Timestamp)
                    .Select(l => new LatencyData { ResponseTime = (float)l.ResponseTime })
                    .Append(new LatencyData { ResponseTime = (float)currentLog.ResponseTime })
                    .ToList();

                var dataView = _mlContext.Data.LoadFromEnumerable(data);

                // IID Spike Detection pipeline
                int pvalueHistoryLength = Math.Max(data.Count / 2, 4);
                var pipeline = _mlContext.Transforms.DetectIidSpike(
                    outputColumnName: nameof(LatencyPrediction.Prediction),
                    inputColumnName: nameof(LatencyData.ResponseTime),
                    confidence: SpikeConfidence,
                    pvalueHistoryLength: pvalueHistoryLength,
                    side: AnomalySide.Positive);

                var model = pipeline.Fit(dataView);
                var transformed = model.Transform(dataView);
                var predictions = _mlContext.Data.CreateEnumerable<LatencyPrediction>(transformed, reuseRowObject: false).ToList();

                // Check the last prediction (current log's entry)
                if (predictions.Count > 0)
                {
                    var lastPrediction = predictions.Last();
                    // Prediction[0] = alert (1 = spike), Prediction[1] = score, Prediction[2] = p-value
                    if (lastPrediction.Prediction.Length >= 3 && lastPrediction.Prediction[0] == 1)
                    {
                        _logger.LogInformation(
                            "ML.NET spike alert: score={Score}, p-value={PValue}",
                            lastPrediction.Prediction[1], lastPrediction.Prediction[2]);
                        return true;
                    }
                }

                return false;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "ML.NET spike detection failed, falling back to threshold");
                // Fallback: simple threshold
                double avg = recentLogs.Average(l => l.ResponseTime);
                return currentLog.ResponseTime > avg * 3 && currentLog.ResponseTime > 500;
            }
        }

        /// <summary>
        /// Predict failure probability using weighted scoring of recent trends.
        /// </summary>
        public async Task<double> PredictFailureProbabilityAsync(int apiId)
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<SentinelDbContext>();

            var recentLogs = await db.api_logs
                .Where(l => l.ApiId == apiId)
                .OrderByDescending(l => l.Timestamp)
                .Take(50)
                .ToListAsync();

            if (recentLogs.Count < 5)
                return 0.0;

            double errorRate = recentLogs.Count(l => l.StatusCode >= 400 || l.StatusCode == 0) / (double)recentLogs.Count;
            double anomalyRate = recentLogs.Count(l => l.IsAnomaly) / (double)recentLogs.Count;
            double avgLatency = recentLogs.Average(l => l.ResponseTime);

            // Weighted failure score
            double probability = (errorRate * 0.5) + (anomalyRate * 0.3) + (Math.Min(avgLatency / 5000.0, 1.0) * 0.2);
            return Math.Clamp(probability, 0.0, 1.0);
        }

        private string GenerateSummary(string apiName, ApiLog log, double rollingAvg, string type)
        {
            return type switch
            {
                "high_latency" =>
                    $"ML.NET spike detection flagged {apiName}. Response time {log.ResponseTime:F0}ms " +
                    $"is {log.ResponseTime / rollingAvg:F1}× the rolling average of {rollingAvg:F0}ms. " +
                    $"This may indicate backend congestion or downstream service degradation.",
                "failure" when log.StatusCode >= 500 =>
                    $"Server error (HTTP {log.StatusCode}) detected on {apiName}. " +
                    $"The target server returned an internal error, suggesting backend instability.",
                "failure" when log.StatusCode == 0 =>
                    $"Connection failure detected on {apiName}. The service could not be reached. " +
                    $"This may indicate a DNS resolution failure, network issue, or complete service outage.",
                _ =>
                    $"Anomaly detected on {apiName}: HTTP {log.StatusCode}, latency {log.ResponseTime:F0}ms."
            };
        }
    }
}

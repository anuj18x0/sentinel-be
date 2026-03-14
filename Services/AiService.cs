using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using SentinelAI.Data;

namespace SentinelAI.Services
{
    /// <summary>
    /// AI service with optimized RAG pipeline.
    /// - Caches monitoring context for 30 seconds to avoid redundant DB queries.
    /// - Caches LLM responses for 60 seconds for identical questions.
    /// - Fixes N+1 query pattern in context building.
    /// - Graceful fallback: RAG → Gemini → Built-in.
    /// </summary>
    public class AiService
    {
        private readonly IServiceScopeFactory _scopeFactory;
        private readonly ILogger<AiService> _logger;
        private readonly IConfiguration _configuration;
        private readonly IHttpClientFactory _httpClientFactory;

        // ── Caches ────────────────────────────────────────────────────
        private string? _cachedContext;
        private DateTime _contextCacheExpiry = DateTime.MinValue;
        private static readonly TimeSpan ContextCacheTtl = TimeSpan.FromSeconds(30);

        private static readonly ConcurrentDictionary<string, (string answer, DateTime expiry)> _responseCache = new();
        private static readonly TimeSpan ResponseCacheTtl = TimeSpan.FromSeconds(60);

        public AiService(
            IServiceScopeFactory scopeFactory,
            ILogger<AiService> logger,
            IConfiguration configuration,
            IHttpClientFactory httpClientFactory)
        {
            _scopeFactory = scopeFactory;
            _logger = logger;
            _configuration = configuration;
            _httpClientFactory = httpClientFactory;
        }

        public async Task<string> AskAsync(string question)
        {
            // ── 1. Check response cache first ─────────────────────────
            var cacheKey = question.Trim().ToLowerInvariant();
            if (_responseCache.TryGetValue(cacheKey, out var cached) && cached.expiry > DateTime.UtcNow)
            {
                _logger.LogInformation("Cache hit for question: {Question}", question);
                return cached.answer;
            }

            // Read API key from env var first, then fall back to appsettings
            var apiKey = Environment.GetEnvironmentVariable("GEMINI_API_KEY")
                         ?? _configuration["AiService:GeminiApiKey"];
            var provider = _configuration["AiService:Provider"] ?? "builtin";
            var ragUrl = _configuration["AiService:RagServiceUrl"];

            // ── 2. Build or reuse cached monitoring context ───────────
            var context = await GetCachedContextAsync();

            string answer;

            // ── 3. Try RAG → Gemini → Built-in ───────────────────────
            if (!string.IsNullOrEmpty(ragUrl))
            {
                var ragResponse = await CallRagServiceAsync(question, context, ragUrl);
                if (ragResponse != null && 
                    !ragResponse.Trim().Equals("insufficient data", StringComparison.OrdinalIgnoreCase) &&
                    !ragResponse.Contains("No related incidents", StringComparison.OrdinalIgnoreCase)) 
                { 
                    answer = ragResponse; 
                    goto CacheAndReturn; 
                }
            }

            if (provider == "gemini" && !string.IsNullOrEmpty(apiKey) && apiKey != "PASTE_YOUR_GEMINI_API_KEY_HERE")
            {
                answer = await AskGeminiAsync(question, context, apiKey);
                goto CacheAndReturn;
            }

            answer = await BuiltInAnalysisAsync(question);

        CacheAndReturn:
            _responseCache[cacheKey] = (answer, DateTime.UtcNow.Add(ResponseCacheTtl));
            // Evict stale cache entries periodically
            if (_responseCache.Count > 100)
            {
                foreach (var key in _responseCache.Keys.ToList())
                    if (_responseCache.TryGetValue(key, out var v) && v.expiry < DateTime.UtcNow)
                        _responseCache.TryRemove(key, out _);
            }
            return answer;
        }

        // ── Cached context builder ────────────────────────────────────
        private async Task<string> GetCachedContextAsync()
        {
            if (_cachedContext != null && _contextCacheExpiry > DateTime.UtcNow)
                return _cachedContext;

            _cachedContext = await BuildMonitoringContextAsync();
            _contextCacheExpiry = DateTime.UtcNow.Add(ContextCacheTtl);
            return _cachedContext;
        }

        private async Task<string?> CallRagServiceAsync(string question, string context, string ragUrl)
        {
            try
            {
                using var client = _httpClientFactory.CreateClient();
                client.Timeout = TimeSpan.FromSeconds(15);

                var payload = new
                {
                    session_id = "default-session",
                    question = question,
                    context = context
                };

                var json = JsonSerializer.Serialize(payload);
                var content = new StringContent(json, Encoding.UTF8, "application/json");

                var response = await client.PostAsync(ragUrl + "/query", content);

                if (response.IsSuccessStatusCode)
                {
                    var responseBody = await response.Content.ReadAsStringAsync();
                    using var doc = JsonDocument.Parse(responseBody);
                    return doc.RootElement.GetProperty("answer").GetString();
                }

                _logger.LogWarning("RAG service returned error: {StatusCode}", response.StatusCode);
                return null;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error calling Python RAG service");
                return null;
            }
        }

        /// <summary>
        /// Optimized context builder — uses batch queries instead of N+1 per-API loops.
        /// </summary>
        private async Task<string> BuildMonitoringContextAsync()
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<SentinelDbContext>();

            var utcNow = DateTime.UtcNow;
            var todayStart = utcNow.Date;
            var last24h = utcNow.AddHours(-24);
            var last1h = utcNow.AddHours(-1);

            // ── Single batch: all APIs ────────────────────────────────
            var apis = await db.apis.AsNoTracking().ToListAsync();

            // ── Single query: today's counts ──────────────────────────
            var todayStats = await db.api_logs
                .Where(l => l.Timestamp >= todayStart)
                .GroupBy(l => 1)
                .Select(g => new
                {
                    TotalLogs = g.Count(),
                    Anomalies = g.Count(l => l.IsAnomaly)
                })
                .FirstOrDefaultAsync();

            var activeIncidents = await db.incidents.CountAsync(i => !i.IsResolved);

            // ── Single query: latest log per API (replaces N+1) ──────
            var latestLogs = await db.api_logs
                .AsNoTracking()
                .GroupBy(l => l.ApiId)
                .Select(g => g.OrderByDescending(l => l.Timestamp).First())
                .ToListAsync();

            // ── Single query: avg latency per API in last hour ───────
            var avgLatencies = await db.api_logs
                .Where(l => l.Timestamp >= last1h)
                .GroupBy(l => l.ApiId)
                .Select(g => new { ApiId = g.Key, AvgLatency = g.Average(l => l.ResponseTime) })
                .ToDictionaryAsync(x => x.ApiId, x => x.AvgLatency);

            // ── Single query: recent anomalies (24h) ─────────────────
            var recentAnomalies = await db.api_logs
                .Include(l => l.Api)
                .AsNoTracking()
                .Where(l => l.IsAnomaly && l.Timestamp >= last24h)
                .OrderByDescending(l => l.Timestamp)
                .Take(10)
                .ToListAsync();

            // ── Single query: recent incidents (24h) ─────────────────
            var recentIncidents = await db.incidents
                .Include(i => i.Api)
                .AsNoTracking()
                .Where(i => i.Timestamp >= last24h)
                .OrderByDescending(i => i.Timestamp)
                .Take(10)
                .ToListAsync();

            // ── Build context string ──────────────────────────────────
            var sb = new StringBuilder(1024);
            sb.AppendLine("=== SENTINEL AI MONITORING DATA (LIVE) ===");
            sb.AppendLine($"Timestamp: {utcNow:yyyy-MM-dd HH:mm:ss} UTC");
            sb.AppendLine($"Total monitored APIs: {apis.Count} ({apis.Count(a => a.IsActive)} active)");
            sb.AppendLine($"Total checks today: {todayStats?.TotalLogs ?? 0}");
            sb.AppendLine($"Anomalies today: {todayStats?.Anomalies ?? 0}");
            sb.AppendLine($"Active incidents: {activeIncidents}");
            sb.AppendLine();
            sb.AppendLine("── Current API Status ──");

            foreach (var api in apis)
            {
                var lastLog = latestLogs.FirstOrDefault(l => l.ApiId == api.Id);
                avgLatencies.TryGetValue(api.Id, out var avgLat);
                sb.AppendLine(
                    $"  - {api.Name} ({api.Url}): " +
                    $"Last status={lastLog?.StatusCode.ToString() ?? "N/A"}, " +
                    $"Last latency={lastLog?.ResponseTime.ToString("F0") ?? "N/A"}ms, " +
                    $"1h avg={avgLat:F0}ms, Active={api.IsActive}");
            }

            if (recentAnomalies.Any())
            {
                sb.AppendLine();
                sb.AppendLine("── Recent Anomalies (24h) ──");
                foreach (var a in recentAnomalies)
                {
                    sb.AppendLine($"  - [{a.Timestamp:HH:mm:ss}] {a.Api.Name}: HTTP {a.StatusCode}, {a.ResponseTime:F0}ms{(a.ErrorMessage != null ? $" — {a.ErrorMessage}" : "")}");
                }
            }

            if (recentIncidents.Any())
            {
                sb.AppendLine();
                sb.AppendLine("── Recent Incidents (24h) ──");
                foreach (var i in recentIncidents)
                {
                    sb.AppendLine($"  - [{i.Severity.ToUpper()}] {i.Api.Name}: {i.AiSummary} (Resolved: {i.IsResolved})");
                }
            }

            return sb.ToString();
        }

        private async Task<string> AskGeminiAsync(string question, string context, string apiKey)
        {
            try
            {
                var model = _configuration["AiService:GeminiModel"] ?? "gemini-2.5-flash";
                var url = $"https://generativelanguage.googleapis.com/v1beta/models/{model}:generateContent?key={apiKey}";

                var systemPrompt =
                    "You are SentinelAI DevOps Assistant, an expert AI embedded in an API monitoring platform. " +
                    "You analyze real-time monitoring data to answer questions about system health, API performance, " +
                    "anomalies, and incidents. Be concise, technical, and actionable. " +
                    "Use markdown formatting (bold, bullet points) for readability. " +
                    "If data shows issues, suggest possible root causes and remediation steps. " +
                    "Base ALL your answers on the monitoring data provided below — do not make up data.\n\n" +
                    context;

                var payload = new
                {
                    system_instruction = new { parts = new[] { new { text = systemPrompt } } },
                    contents = new[]
                    {
                        new { role = "user", parts = new[] { new { text = question } } }
                    },
                    generationConfig = new
                    {
                        temperature = 0.3,
                        maxOutputTokens = 1024,
                        topP = 0.8
                    }
                };

                var client = _httpClientFactory.CreateClient();
                var json = JsonSerializer.Serialize(payload);
                var content = new StringContent(json, Encoding.UTF8, "application/json");

                var response = await client.PostAsync(url, content);
                var responseBody = await response.Content.ReadAsStringAsync();

                if (!response.IsSuccessStatusCode)
                {
                    _logger.LogWarning("Gemini API error: {StatusCode} — {Body}", response.StatusCode, responseBody);
                    return await BuiltInAnalysisAsync(question);
                }

                using var doc = JsonDocument.Parse(responseBody);
                var candidates = doc.RootElement.GetProperty("candidates");
                var firstCandidate = candidates[0];
                var parts = firstCandidate.GetProperty("content").GetProperty("parts");
                var text = parts[0].GetProperty("text").GetString();

                return text ?? "I received an empty response from the AI model.";
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Gemini API call failed, falling back to built-in analysis");
                return await BuiltInAnalysisAsync(question);
            }
        }

        private async Task<string> BuiltInAnalysisAsync(string question)
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<SentinelDbContext>();
            var questionLower = question.ToLowerInvariant();

            if (questionLower.Contains("highest latency") || questionLower.Contains("slowest"))
            {
                var todayLogs = await db.api_logs
                    .Include(l => l.Api)
                    .Where(l => l.Timestamp >= DateTime.UtcNow.Date)
                    .OrderByDescending(l => l.ResponseTime)
                    .Take(5)
                    .ToListAsync();

                if (!todayLogs.Any())
                    return "No monitoring data is available for today yet.";

                var worst = todayLogs.First();
                return $"The API with the highest latency today is **{worst.Api.Name}** " +
                       $"with a response time of {worst.ResponseTime:F0}ms at {worst.Timestamp:HH:mm:ss} UTC. " +
                       $"The top 5 slowest responses range from {todayLogs.Last().ResponseTime:F0}ms to {worst.ResponseTime:F0}ms.";
            }

            if (questionLower.Contains("anomal"))
            {
                var since = questionLower.Contains("week") ? DateTime.UtcNow.AddDays(-7) : DateTime.UtcNow.Date;
                var label = questionLower.Contains("week") ? "this week" : "today";

                var anomalies = await db.api_logs
                    .Include(l => l.Api)
                    .Where(l => l.IsAnomaly && l.Timestamp >= since)
                    .OrderByDescending(l => l.Timestamp)
                    .ToListAsync();

                if (!anomalies.Any())
                    return $"No anomalies detected {label}. All APIs operating normally.";

                var grouped = anomalies.GroupBy(a => a.Api.Name);
                var summary = string.Join("\n", grouped.Select(g =>
                    $"• **{g.Key}**: {g.Count()} anomalies (max latency {g.Max(l => l.ResponseTime):F0}ms)"));

                return $"**{anomalies.Count} anomalies detected {label}:**\n{summary}";
            }

            if (questionLower.Contains("fail") || questionLower.Contains("error") || questionLower.Contains("down"))
            {
                var incidents = await db.incidents
                    .Include(i => i.Api)
                    .Where(i => i.Timestamp >= DateTime.UtcNow.AddDays(-1))
                    .OrderByDescending(i => i.Timestamp)
                    .ToListAsync();

                if (!incidents.Any())
                    return "No failures or errors in the last 24 hours. All systems healthy.";

                var summaries = incidents.Take(10).Select(i => $"• [{i.Severity.ToUpper()}] **{i.Api.Name}** — {i.AiSummary}");
                return $"**{incidents.Count} incidents in the last 24 hours:**\n{string.Join("\n", summaries)}";
            }

            if (questionLower.Contains("status") || questionLower.Contains("health") || questionLower.Contains("overview"))
            {
                var apis = await db.apis.ToListAsync();
                var totalLogs = await db.api_logs.CountAsync(l => l.Timestamp >= DateTime.UtcNow.Date);
                var totalAnomalies = await db.api_logs.CountAsync(l => l.IsAnomaly && l.Timestamp >= DateTime.UtcNow.Date);
                var activeIncidents = await db.incidents.CountAsync(i => !i.IsResolved);

                return $"**System Overview:**\n" +
                       $"• Monitored APIs: {apis.Count} ({apis.Count(a => a.IsActive)} active)\n" +
                       $"• Checks today: {totalLogs}\n" +
                       $"• Anomalies today: {totalAnomalies}\n" +
                       $"• Active incidents: {activeIncidents}";
            }

            return "I can help you with:\n" +
                   "• **API latency** — \"Which API had the highest latency today?\"\n" +
                   "• **Anomalies** — \"Show anomalies detected this week\"\n" +
                   "• **Failures** — \"Explain today's API failures\"\n" +
                   "• **System health** — \"Give me a status overview\"\n\n" +
                   "Try asking one of these questions!";
        }
    }
}

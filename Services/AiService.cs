using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SentinelAI.Data;

namespace SentinelAI.Services
{
    /// <summary>
    /// AI service powered by Google Gemini API.
    /// Uses RAG-style context injection: gathers real monitoring data from the database,
    /// builds a context prompt, and sends it to Gemini for analysis.
    /// Falls back to built-in rule-based analysis if API key is not configured.
    /// </summary>
    public class AiService
    {
        private readonly IServiceScopeFactory _scopeFactory;
        private readonly ILogger<AiService> _logger;
        private readonly IConfiguration _configuration;
        private readonly IHttpClientFactory _httpClientFactory;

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

        /// <summary>
        /// Process a natural language question about system health.
        /// Uses Gemini API with RAG context from monitoring data.
        /// </summary>
        public async Task<string> AskAsync(string question)
        {
            var apiKey = _configuration["AiService:GeminiApiKey"];
            var provider = _configuration["AiService:Provider"] ?? "builtin";

            // Build monitoring context from database (RAG)
            var context = await BuildMonitoringContextAsync();

            // If Gemini is configured and has a valid key, use it
            if (provider == "gemini" && !string.IsNullOrEmpty(apiKey) && apiKey != "PASTE_YOUR_GEMINI_API_KEY_HERE")
            {
                return await AskGeminiAsync(question, context, apiKey);
            }

            // Fallback to built-in rule-based analysis
            return await BuiltInAnalysisAsync(question);
        }

        /// <summary>
        /// Builds a RAG context string from real-time monitoring data.
        /// This is injected into the Gemini prompt so the LLM has full visibility into system state.
        /// </summary>
        private async Task<string> BuildMonitoringContextAsync()
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<SentinelDbContext>();

            var apis = await db.Apis.ToListAsync();
            var totalLogsToday = await db.ApiLogs.CountAsync(l => l.Timestamp >= DateTime.UtcNow.Date);
            var anomaliesToday = await db.ApiLogs.CountAsync(l => l.IsAnomaly && l.Timestamp >= DateTime.UtcNow.Date);
            var activeIncidents = await db.Incidents.Where(i => !i.IsResolved).CountAsync();

            // Recent anomalies (last 24h)
            var recentAnomalies = await db.ApiLogs
                .Include(l => l.Api)
                .Where(l => l.IsAnomaly && l.Timestamp >= DateTime.UtcNow.AddHours(-24))
                .OrderByDescending(l => l.Timestamp)
                .Take(20)
                .ToListAsync();

            // Recent incidents (last 24h)
            var recentIncidents = await db.Incidents
                .Include(i => i.Api)
                .Where(i => i.Timestamp >= DateTime.UtcNow.AddHours(-24))
                .OrderByDescending(i => i.Timestamp)
                .Take(10)
                .ToListAsync();

            // Latest log per API for current status
            var latestPerApi = new List<string>();
            foreach (var api in apis)
            {
                var lastLog = await db.ApiLogs
                    .Where(l => l.ApiId == api.Id)
                    .OrderByDescending(l => l.Timestamp)
                    .FirstOrDefaultAsync();

                var avgLatency = await db.ApiLogs
                    .Where(l => l.ApiId == api.Id && l.Timestamp >= DateTime.UtcNow.AddHours(-1))
                    .AverageAsync(l => (double?)l.ResponseTime) ?? 0;

                latestPerApi.Add(
                    $"  - {api.Name} ({api.Url}): " +
                    $"Last status={lastLog?.StatusCode.ToString() ?? "N/A"}, " +
                    $"Last latency={lastLog?.ResponseTime.ToString("F0") ?? "N/A"}ms, " +
                    $"1h avg={avgLatency:F0}ms, " +
                    $"Active={api.IsActive}");
            }

            var sb = new StringBuilder();
            sb.AppendLine("=== SENTINEL AI MONITORING DATA (LIVE) ===");
            sb.AppendLine($"Timestamp: {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss} UTC");
            sb.AppendLine($"Total monitored APIs: {apis.Count} ({apis.Count(a => a.IsActive)} active)");
            sb.AppendLine($"Total checks today: {totalLogsToday}");
            sb.AppendLine($"Anomalies today: {anomaliesToday}");
            sb.AppendLine($"Active incidents: {activeIncidents}");
            sb.AppendLine();
            sb.AppendLine("── Current API Status ──");
            sb.AppendLine(string.Join("\n", latestPerApi));

            if (recentAnomalies.Any())
            {
                sb.AppendLine();
                sb.AppendLine("── Recent Anomalies (24h) ──");
                foreach (var a in recentAnomalies.Take(10))
                {
                    sb.AppendLine($"  - [{a.Timestamp:HH:mm:ss}] {a.Api.Name}: HTTP {a.StatusCode}, {a.ResponseTime:F0}ms{(a.ErrorMessage != null ? $" — {a.ErrorMessage}" : "")}");
                }
                if (recentAnomalies.Count > 10)
                    sb.AppendLine($"  ... and {recentAnomalies.Count - 10} more");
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

        /// <summary>
        /// Sends the question + RAG context to Google Gemini API.
        /// </summary>
        private async Task<string> AskGeminiAsync(string question, string context, string apiKey)
        {
            try
            {
                var model = _configuration["AiService:GeminiModel"] ?? "gemini-2.0-flash";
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

                // Parse Gemini response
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

        /// <summary>
        /// Built-in rule-based analysis as fallback when Gemini is unavailable.
        /// </summary>
        private async Task<string> BuiltInAnalysisAsync(string question)
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<SentinelDbContext>();
            var questionLower = question.ToLowerInvariant();

            if (questionLower.Contains("highest latency") || questionLower.Contains("slowest"))
            {
                var todayLogs = await db.ApiLogs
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

                var anomalies = await db.ApiLogs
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
                var incidents = await db.Incidents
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
                var apis = await db.Apis.ToListAsync();
                var totalLogs = await db.ApiLogs.CountAsync(l => l.Timestamp >= DateTime.UtcNow.Date);
                var totalAnomalies = await db.ApiLogs.CountAsync(l => l.IsAnomaly && l.Timestamp >= DateTime.UtcNow.Date);
                var activeIncidents = await db.Incidents.CountAsync(i => !i.IsResolved);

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

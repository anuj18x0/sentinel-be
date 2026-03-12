namespace SentinelAI.Models
{
    // ── Request DTOs ──────────────────────────────────────────────

    public class CreateApiRequest
    {
        public string Name { get; set; } = string.Empty;
        public string Url { get; set; } = string.Empty;
        public int CheckInterval { get; set; } = 60;
    }

    public class UpdateApiRequest
    {
        public string? Name { get; set; }
        public string? Url { get; set; }
        public int? CheckInterval { get; set; }
        public bool? IsActive { get; set; }
    }

    public class AskAiRequest
    {
        public string Question { get; set; } = string.Empty;
    }

    // ── Response DTOs ─────────────────────────────────────────────

    public class ApiResponse
    {
        public int Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public string Url { get; set; } = string.Empty;
        public int CheckInterval { get; set; }
        public DateTime CreatedAt { get; set; }
        public bool IsActive { get; set; }
        public string Status { get; set; } = "unknown"; // "healthy", "unhealthy", "unknown"
        public double? LastResponseTime { get; set; }
    }

    public class DashboardStats
    {
        public int TotalApis { get; set; }
        public int HealthyApis { get; set; }
        public int UnhealthyApis { get; set; }
        public int AnomaliesDetectedToday { get; set; }
        public int ActiveIncidents { get; set; }
        public double AverageLatency { get; set; }
    }

    public class AiInsightResponse
    {
        public string Answer { get; set; } = string.Empty;
        public DateTime Timestamp { get; set; } = DateTime.UtcNow;
    }

    public class AnomalyResponse
    {
        public int LogId { get; set; }
        public string ApiName { get; set; } = string.Empty;
        public double ResponseTime { get; set; }
        public int StatusCode { get; set; }
        public DateTime Timestamp { get; set; }
    }
}

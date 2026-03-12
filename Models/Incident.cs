using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace SentinelAI.Models
{
    public class Incident
    {
        [Key]
        public int Id { get; set; }

        [ForeignKey(nameof(Api))]
        public int ApiId { get; set; }

        [MaxLength(100)]
        public string IncidentType { get; set; } = string.Empty; // "anomaly", "failure", "high_latency"

        [MaxLength(50)]
        public string Severity { get; set; } = "medium"; // "low", "medium", "high", "critical"

        public string? AiSummary { get; set; }

        public DateTime Timestamp { get; set; } = DateTime.UtcNow;

        public bool IsResolved { get; set; } = false;

        // Navigation
        public Api Api { get; set; } = null!;
    }
}

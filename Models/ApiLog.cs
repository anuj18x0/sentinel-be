using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace SentinelAI.Models
{
    public class ApiLog
    {
        [Key]
        public int Id { get; set; }

        [ForeignKey(nameof(Api))]
        public int ApiId { get; set; }

        /// <summary>
        /// Response time in milliseconds.
        /// </summary>
        public double ResponseTime { get; set; }

        public int StatusCode { get; set; }

        public DateTime Timestamp { get; set; } = DateTime.UtcNow;

        public bool IsAnomaly { get; set; } = false;

        public string? ErrorMessage { get; set; }

        // Navigation
        public Api Api { get; set; } = null!;
    }
}

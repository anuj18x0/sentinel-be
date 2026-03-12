using System.ComponentModel.DataAnnotations;

namespace SentinelAI.Models
{
    public class Api
    {
        [Key]
        public int Id { get; set; }

        [Required]
        [MaxLength(200)]
        public string Name { get; set; } = string.Empty;

        [Required]
        [MaxLength(500)]
        public string Url { get; set; } = string.Empty;

        /// <summary>
        /// Check interval in seconds (default 60).
        /// </summary>
        public int CheckInterval { get; set; } = 60;

        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

        public bool IsActive { get; set; } = true;

        // Navigation
        public ICollection<ApiLog> Logs { get; set; } = new List<ApiLog>();
        public ICollection<Incident> Incidents { get; set; } = new List<Incident>();
    }
}

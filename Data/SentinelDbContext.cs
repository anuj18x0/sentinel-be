using Microsoft.EntityFrameworkCore;
using SentinelAI.Models;

namespace SentinelAI.Data
{
    public class SentinelDbContext : DbContext
    {
        public SentinelDbContext(DbContextOptions<SentinelDbContext> options) : base(options) { }

        public DbSet<Api> Apis => Set<Api>();
        public DbSet<ApiLog> ApiLogs => Set<ApiLog>();
        public DbSet<Incident> Incidents => Set<Incident>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);

            modelBuilder.Entity<Api>(entity =>
            {
                entity.HasIndex(a => a.Url);
                entity.HasMany(a => a.Logs)
                      .WithOne(l => l.Api)
                      .HasForeignKey(l => l.ApiId)
                      .OnDelete(DeleteBehavior.Cascade);
                entity.HasMany(a => a.Incidents)
                      .WithOne(i => i.Api)
                      .HasForeignKey(i => i.ApiId)
                      .OnDelete(DeleteBehavior.Cascade);
            });

            modelBuilder.Entity<ApiLog>(entity =>
            {
                entity.HasIndex(l => l.Timestamp);
                entity.HasIndex(l => l.IsAnomaly);
            });

            modelBuilder.Entity<Incident>(entity =>
            {
                entity.HasIndex(i => i.Timestamp);
                entity.HasIndex(i => i.Severity);
            });

            // Seed example APIs with a fixed date for PostgreSQL compatibility
            var seedDate = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            modelBuilder.Entity<Api>().HasData(
                new Api { Id = 1, Name = "HTTPBin GET", Url = "https://httpbin.org/get", CheckInterval = 30, CreatedAt = seedDate },
                new Api { Id = 2, Name = "JSONPlaceholder Posts", Url = "https://jsonplaceholder.typicode.com/posts/1", CheckInterval = 60, CreatedAt = seedDate },
                new Api { Id = 3, Name = "GitHub API Status", Url = "https://api.github.com", CheckInterval = 120, CreatedAt = seedDate }
            );
        }
    }
}

using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SentinelAI.Data;
using SentinelAI.Models;

namespace SentinelAI.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    public class ApisController : ControllerBase
    {
        private readonly SentinelDbContext _db;

        public ApisController(SentinelDbContext db)
        {
            _db = db;
        }

        [HttpGet]
        public async Task<ActionResult<List<ApiResponse>>> GetAll()
        {
            var apis = await _db.apis.ToListAsync();
            var responses = new List<ApiResponse>();

            foreach (var api in apis)
            {
                var lastLog = await _db.api_logs
                    .Where(l => l.ApiId == api.Id)
                    .OrderByDescending(l => l.Timestamp)
                    .FirstOrDefaultAsync();

                responses.Add(new ApiResponse
                {
                    Id = api.Id,
                    Name = api.Name,
                    Url = api.Url,
                    CheckInterval = api.CheckInterval,
                    CreatedAt = api.CreatedAt,
                    IsActive = api.IsActive,
                    Status = lastLog == null ? "unknown" :
                             lastLog.StatusCode >= 200 && lastLog.StatusCode < 300 ? "healthy" : "unhealthy",
                    LastResponseTime = lastLog?.ResponseTime
                });
            }

            return Ok(responses);
        }

        [HttpGet("{id}")]
        public async Task<ActionResult<ApiResponse>> GetById(int id)
        {
            var api = await _db.apis.FindAsync(id);
            if (api == null) return NotFound();

            var lastLog = await _db.api_logs
                .Where(l => l.ApiId == api.Id)
                .OrderByDescending(l => l.Timestamp)
                .FirstOrDefaultAsync();

            return Ok(new ApiResponse
            {
                Id = api.Id,
                Name = api.Name,
                Url = api.Url,
                CheckInterval = api.CheckInterval,
                CreatedAt = api.CreatedAt,
                IsActive = api.IsActive,
                Status = lastLog == null ? "unknown" :
                         lastLog.StatusCode >= 200 && lastLog.StatusCode < 300 ? "healthy" : "unhealthy",
                LastResponseTime = lastLog?.ResponseTime
            });
        }

        [HttpPost]
        public async Task<ActionResult<ApiResponse>> Create([FromBody] CreateApiRequest request)
        {
            var api = new Api
            {
                Name = request.Name,
                Url = request.Url,
                CheckInterval = request.CheckInterval > 0 ? request.CheckInterval : 60,
                CreatedAt = DateTime.UtcNow
            };

            _db.apis.Add(api);
            await _db.SaveChangesAsync();

            return CreatedAtAction(nameof(GetById), new { id = api.Id }, new ApiResponse
            {
                Id = api.Id,
                Name = api.Name,
                Url = api.Url,
                CheckInterval = api.CheckInterval,
                CreatedAt = api.CreatedAt,
                IsActive = api.IsActive,
                Status = "unknown"
            });
        }

        [HttpPut("{id}")]
        public async Task<ActionResult<ApiResponse>> Update(int id, [FromBody] UpdateApiRequest request)
        {
            var api = await _db.apis.FindAsync(id);
            if (api == null) return NotFound();

            if (request.Name != null) api.Name = request.Name;
            if (request.Url != null) api.Url = request.Url;
            if (request.CheckInterval.HasValue) api.CheckInterval = request.CheckInterval.Value;
            if (request.IsActive.HasValue) api.IsActive = request.IsActive.Value;

            await _db.SaveChangesAsync();

            return Ok(new ApiResponse
            {
                Id = api.Id,
                Name = api.Name,
                Url = api.Url,
                CheckInterval = api.CheckInterval,
                CreatedAt = api.CreatedAt,
                IsActive = api.IsActive,
                Status = "unknown"
            });
        }

        [HttpDelete("{id}")]
        public async Task<IActionResult> Delete(int id)
        {
            var api = await _db.apis.FindAsync(id);
            if (api == null) return NotFound();

            _db.apis.Remove(api);
            await _db.SaveChangesAsync();

            return NoContent();
        }

        [HttpGet("dashboard")]
        public async Task<ActionResult<DashboardStats>> GetDashboardStats()
        {
            var today = DateTime.UtcNow.Date;
            var apis = await _db.apis.ToListAsync();
            var todayLogs = await _db.api_logs.Where(l => l.Timestamp >= today).ToListAsync();

            int healthy = 0, unhealthy = 0;
            foreach (var api in apis)
            {
                var lastLog = todayLogs
                    .Where(l => l.ApiId == api.Id)
                    .OrderByDescending(l => l.Timestamp)
                    .FirstOrDefault();

                if (lastLog == null) continue;
                if (lastLog.StatusCode >= 200 && lastLog.StatusCode < 300) healthy++;
                else unhealthy++;
            }

            return Ok(new DashboardStats
            {
                TotalApis = apis.Count,
                HealthyApis = healthy,
                UnhealthyApis = unhealthy,
                AnomaliesDetectedToday = todayLogs.Count(l => l.IsAnomaly),
                ActiveIncidents = await _db.incidents.CountAsync(i => !i.IsResolved),
                AverageLatency = todayLogs.Any() ? todayLogs.Average(l => l.ResponseTime) : 0
            });
        }
    }
}

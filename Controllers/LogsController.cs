using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SentinelAI.Data;
using SentinelAI.Models;

namespace SentinelAI.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    public class LogsController : ControllerBase
    {
        private readonly SentinelDbContext _db;

        public LogsController(SentinelDbContext db)
        {
            _db = db;
        }

        [HttpGet]
        public async Task<ActionResult<List<ApiLog>>> GetAll(
            [FromQuery] int? apiId,
            [FromQuery] bool? anomalyOnly,
            [FromQuery] DateTime? from,
            [FromQuery] DateTime? to,
            [FromQuery] int page = 1,
            [FromQuery] int pageSize = 50)
        {
            var query = _db.api_logs.Include(l => l.Api).AsQueryable();

            if (apiId.HasValue)
                query = query.Where(l => l.ApiId == apiId.Value);

            if (anomalyOnly == true)
                query = query.Where(l => l.IsAnomaly);

            if (from.HasValue)
                query = query.Where(l => l.Timestamp >= from.Value);

            if (to.HasValue)
                query = query.Where(l => l.Timestamp <= to.Value);

            var total = await query.CountAsync();
            var logs = await query
                .OrderByDescending(l => l.Timestamp)
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .ToListAsync();

            Response.Headers.Append("X-Total-Count", total.ToString());
            Response.Headers.Append("X-Page", page.ToString());
            Response.Headers.Append("X-Page-Size", pageSize.ToString());

            return Ok(logs);
        }

        [HttpGet("chart/{apiId}")]
        public async Task<ActionResult> GetChartData(int apiId, [FromQuery] int hours = 24)
        {
            var since = DateTime.UtcNow.AddHours(-hours);
            var logs = await _db.api_logs
                .Where(l => l.ApiId == apiId && l.Timestamp >= since)
                .OrderBy(l => l.Timestamp)
                .Select(l => new
                {
                    l.Timestamp,
                    l.ResponseTime,
                    l.StatusCode,
                    l.IsAnomaly
                })
                .ToListAsync();

            return Ok(logs);
        }

        [HttpGet("latency-overview")]
        public async Task<ActionResult> GetLatencyOverview([FromQuery] int hours = 24)
        {
            var since = DateTime.UtcNow.AddHours(-hours);
            var logs = await _db.api_logs
                .Include(l => l.Api)
                .Where(l => l.Timestamp >= since)
                .OrderBy(l => l.Timestamp)
                .Select(l => new
                {
                    l.Api.Name,
                    l.Timestamp,
                    l.ResponseTime,
                    l.IsAnomaly
                })
                .ToListAsync();

            return Ok(logs);
        }
    }
}

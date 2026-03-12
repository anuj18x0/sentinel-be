using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SentinelAI.Data;
using SentinelAI.Models;

namespace SentinelAI.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    public class IncidentsController : ControllerBase
    {
        private readonly SentinelDbContext _db;

        public IncidentsController(SentinelDbContext db)
        {
            _db = db;
        }

        [HttpGet]
        public async Task<ActionResult<List<Incident>>> GetAll(
            [FromQuery] int? apiId,
            [FromQuery] string? severity,
            [FromQuery] bool? unresolvedOnly,
            [FromQuery] int page = 1,
            [FromQuery] int pageSize = 20)
        {
            var query = _db.Incidents.Include(i => i.Api).AsQueryable();

            if (apiId.HasValue)
                query = query.Where(i => i.ApiId == apiId.Value);

            if (!string.IsNullOrEmpty(severity))
                query = query.Where(i => i.Severity == severity);

            if (unresolvedOnly == true)
                query = query.Where(i => !i.IsResolved);

            var incidents = await query
                .OrderByDescending(i => i.Timestamp)
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .ToListAsync();

            return Ok(incidents);
        }

        [HttpPatch("{id}/resolve")]
        public async Task<IActionResult> Resolve(int id)
        {
            var incident = await _db.Incidents.FindAsync(id);
            if (incident == null) return NotFound();

            incident.IsResolved = true;
            await _db.SaveChangesAsync();

            return Ok(incident);
        }
    }
}

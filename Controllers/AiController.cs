using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SentinelAI.Data;
using SentinelAI.Models;
using SentinelAI.Services;

namespace SentinelAI.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    public class AiController : ControllerBase
    {
        private readonly AiService _aiService;
        private readonly AnomalyDetectionService _anomalyDetectionService;
        private readonly SentinelDbContext _db;

        public AiController(
            AiService aiService,
            AnomalyDetectionService anomalyDetectionService,
            SentinelDbContext db)
        {
            _aiService = aiService;
            _anomalyDetectionService = anomalyDetectionService;
            _db = db;
        }

        [HttpPost("ask")]
        public async Task<ActionResult<AiInsightResponse>> Ask([FromBody] AskAiRequest request)
        {
            if (string.IsNullOrWhiteSpace(request.Question))
                return BadRequest(new { error = "Question is required." });

            var answer = await _aiService.AskAsync(request.Question);

            return Ok(new AiInsightResponse
            {
                Answer = answer,
                Timestamp = DateTime.UtcNow
            });
        }

        [HttpGet("anomalies")]
        public async Task<ActionResult<List<AnomalyResponse>>> GetAnomalies(
            [FromQuery] int hours = 24)
        {
            var since = DateTime.UtcNow.AddHours(-hours);
            var anomalies = await _db.api_logs
                .Include(l => l.Api)
                .Where(l => l.IsAnomaly && l.Timestamp >= since)
                .OrderByDescending(l => l.Timestamp)
                .Select(l => new AnomalyResponse
                {
                    LogId = l.Id,
                    ApiName = l.Api.Name,
                    ResponseTime = l.ResponseTime,
                    StatusCode = l.StatusCode,
                    Timestamp = l.Timestamp
                })
                .ToListAsync();

            return Ok(anomalies);
        }

        [HttpGet("predictions")]
        public async Task<ActionResult> GetFailurePredictions()
        {
            var apis = await _db.apis.Where(a => a.IsActive).ToListAsync();
            var predictions = new List<object>();

            foreach (var api in apis)
            {
                var probability = await _anomalyDetectionService.PredictFailureProbabilityAsync(api.Id);
                predictions.Add(new
                {
                    ApiId = api.Id,
                    ApiName = api.Name,
                    FailureProbability = Math.Round(probability, 3),
                    RiskLevel = probability switch
                    {
                        > 0.7 => "critical",
                        > 0.4 => "high",
                        > 0.2 => "medium",
                        _ => "low"
                    }
                });
            }

            return Ok(predictions);
        }
    }
}

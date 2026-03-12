using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using SentinelAI.Data;
using SentinelAI.Models;

namespace SentinelAI.Services
{
    public class MonitoringService
    {
        private readonly IServiceScopeFactory _scopeFactory;
        private readonly IHttpClientFactory _httpClientFactory;
        private readonly ILogger<MonitoringService> _logger;

        public MonitoringService(
            IServiceScopeFactory scopeFactory,
            IHttpClientFactory httpClientFactory,
            ILogger<MonitoringService> logger)
        {
            _scopeFactory = scopeFactory;
            _httpClientFactory = httpClientFactory;
            _logger = logger;
        }

        public async Task<ApiLog> CheckApiAsync(Api api)
        {
            var client = _httpClientFactory.CreateClient("MonitoringClient");
            client.Timeout = TimeSpan.FromSeconds(30);

            var log = new ApiLog
            {
                ApiId = api.Id,
                Timestamp = DateTime.UtcNow
            };

            var stopwatch = Stopwatch.StartNew();

            try
            {
                var response = await client.GetAsync(api.Url);
                stopwatch.Stop();

                log.ResponseTime = stopwatch.Elapsed.TotalMilliseconds;
                log.StatusCode = (int)response.StatusCode;

                if (!response.IsSuccessStatusCode)
                {
                    log.ErrorMessage = $"HTTP {log.StatusCode}: {response.ReasonPhrase}";
                }
            }
            catch (TaskCanceledException)
            {
                stopwatch.Stop();
                log.ResponseTime = stopwatch.Elapsed.TotalMilliseconds;
                log.StatusCode = 408; // Request Timeout
                log.ErrorMessage = "Request timed out";
            }
            catch (HttpRequestException ex)
            {
                stopwatch.Stop();
                log.ResponseTime = stopwatch.Elapsed.TotalMilliseconds;
                log.StatusCode = 0;
                log.ErrorMessage = $"Connection error: {ex.Message}";
            }
            catch (Exception ex)
            {
                stopwatch.Stop();
                log.ResponseTime = stopwatch.Elapsed.TotalMilliseconds;
                log.StatusCode = 0;
                log.ErrorMessage = $"Unexpected error: {ex.Message}";
                _logger.LogError(ex, "Error monitoring API {ApiName} ({Url})", api.Name, api.Url);
            }

            return log;
        }

        public async Task<List<Api>> GetActiveApisAsync()
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<SentinelDbContext>();
            return await db.apis.Where(a => a.IsActive).ToListAsync();
        }

        public async Task SaveLogAsync(ApiLog log)
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<SentinelDbContext>();
            db.api_logs.Add(log);
            await db.SaveChangesAsync();
        }
    }
}

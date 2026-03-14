using Microsoft.EntityFrameworkCore;
using SentinelAI.Data;
using SentinelAI.Services;
using SentinelAI.Workers;
using System.Text.Json.Serialization;

// Load .env file (for secrets like GEMINI_API_KEY)
DotNetEnv.Env.Load();

var builder = WebApplication.CreateBuilder(args);

// ── Database (PostgreSQL) ─────────────────────────────────────────
builder.Services.AddDbContext<SentinelDbContext>(options =>
    options.UseNpgsql(builder.Configuration.GetConnectionString("DefaultConnection")));

// ── Services ──────────────────────────────────────────────────────
builder.Services.AddSingleton<MonitoringService>();
builder.Services.AddSingleton<AnomalyDetectionService>();
builder.Services.AddSingleton<AiService>();
builder.Services.AddHttpClient("MonitoringClient");

// ── Background Worker ─────────────────────────────────────────────
builder.Services.AddHostedService<MonitoringWorker>();

// ── Controllers ───────────────────────────────────────────────────
builder.Services.AddControllers()
    .AddJsonOptions(options =>
    {
        options.JsonSerializerOptions.ReferenceHandler = ReferenceHandler.IgnoreCycles;
        options.JsonSerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
    });

// ── Swagger ───────────────────────────────────────────────────────
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(c =>
{
    c.SwaggerDoc("v1", new() { Title = "SentinelAI API", Version = "v1" });
});

// ── CORS ──────────────────────────────────────────────────────────
builder.Services.AddCors(options =>
{
    options.AddPolicy("AllowAngular", policy =>
    {
        policy.WithOrigins("http://localhost:4200")
              .AllowAnyHeader()
              .AllowAnyMethod()
              .WithExposedHeaders("X-Total-Count", "X-Page", "X-Page-Size");
    });
});

var app = builder.Build();

// ── Ensure DB created + seed ──────────────────────────────────────
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<SentinelDbContext>();
    db.Database.EnsureCreated();
}

// ── Pipeline ──────────────────────────────────────────────────────
if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.UseCors("AllowAngular");
app.MapControllers();

app.Run();

using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.RateLimiting;
using Tessera.Api.Actors;
using Tessera.Api.Data;
using Tessera.Api.Domain;
using Tessera.Api.Hubs;
using Tessera.Api.Simulator;

var builder = WebApplication.CreateBuilder(args);

bool hasConfiguredUrls =
    !string.IsNullOrWhiteSpace(builder.Configuration[WebHostDefaults.ServerUrlsKey]) ||
    !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ASPNETCORE_URLS")) ||
    !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DOTNET_URLS")) ||
    !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ASPNETCORE_HTTP_PORTS")) ||
    !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ASPNETCORE_HTTPS_PORTS"));

if (!hasConfiguredUrls)
{
    builder.WebHost.UseUrls("http://0.0.0.0:5080");
}

builder.WebHost.ConfigureKestrel(kestrel =>
{
    kestrel.AddServerHeader = false;
    kestrel.Limits.MaxRequestBodySize = 64 * 1024;
    kestrel.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(15);
});

builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.MaxDepth = 32;
});

string[] allowedOrigins = ResolveAllowedOrigins(builder.Configuration);
var allowedOriginSet = new HashSet<string>(allowedOrigins, StringComparer.OrdinalIgnoreCase);

builder.Services.AddCors(options =>
{
    options.AddPolicy("TesseraCors", policy =>
    {
        if (allowedOrigins.Length > 0)
        {
            policy.WithOrigins(allowedOrigins)
                  .AllowAnyHeader()
                  .WithMethods("GET", "POST", "OPTIONS")
                  .AllowCredentials();
        }
    });
});

int writeLimitPerMin = ParsePositiveLimit(Environment.GetEnvironmentVariable("TESSERA_RATE_LIMIT_WRITE_PER_MIN"), 120);
int readLimitPerMin = ParsePositiveLimit(Environment.GetEnvironmentVariable("TESSERA_RATE_LIMIT_READ_PER_MIN"), 300);

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.OnRejected = async (context, cancellationToken) =>
    {
        ApplySecurityHeaders(context.HttpContext.Response.Headers);
        context.HttpContext.Response.ContentType = "application/json";
        await context.HttpContext.Response.WriteAsJsonAsync(
            new { error = "Rate limit exceeded. Please retry later." },
            cancellationToken);
    };

    options.AddPolicy("write", httpContext =>
    {
        string ip = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        return RateLimitPartition.GetFixedWindowLimiter(
            $"write:{ip}",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = writeLimitPerMin,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true
            });
    });

    options.AddPolicy("read", httpContext =>
    {
        string ip = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        return RateLimitPartition.GetFixedWindowLimiter(
            $"read:{ip}",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = readLimitPerMin,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true
            });
    });
});

builder.Services.AddSingleton(_ =>
{
    var dbPath = Environment.GetEnvironmentVariable("TESSERA_DB_PATH") ?? "tessera.db";
    return new SqliteCityStore(dbPath);
});
builder.Services.AddSingleton<UrbanMeshActorSystem>();
builder.Services.AddHostedService<CitySimulationBackgroundService>();
builder.Services.AddSignalR(options =>
{
    options.MaximumReceiveMessageSize = 16 * 1024;
    options.HandshakeTimeout = TimeSpan.FromSeconds(10);
    options.EnableDetailedErrors = false;
}).AddJsonProtocol(options =>
{
    options.PayloadSerializerOptions.MaxDepth = 32;
});

var app = builder.Build();

var store = app.Services.GetRequiredService<SqliteCityStore>();
store.InitializeAndSeed();

var actorSystem = app.Services.GetRequiredService<UrbanMeshActorSystem>();
actorSystem.SeedInfrastructure(store.LoadPois(), store.LoadInitialVehicles());

app.UseExceptionHandler(errorApp =>
{
    errorApp.Run(async context =>
    {
        ApplySecurityHeaders(context.Response.Headers);

        ICorsPolicyProvider? corsPolicyProvider = context.RequestServices.GetService<ICorsPolicyProvider>();
        ICorsService? corsService = context.RequestServices.GetService<ICorsService>();
        if (corsPolicyProvider is not null && corsService is not null)
        {
            CorsPolicy? corsPolicy = await corsPolicyProvider.GetPolicyAsync(context, "TesseraCors");
            if (corsPolicy is not null)
            {
                CorsResult corsResult = corsService.EvaluatePolicy(context, corsPolicy);
                corsService.ApplyResult(corsResult, context.Response);
            }
        }

        Exception? ex = context.Features.Get<IExceptionHandlerFeature>()?.Error;
        if (ex is BadHttpRequestException badRequest)
        {
            context.Response.StatusCode = badRequest.StatusCode;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsJsonAsync(new
            {
                error = badRequest.StatusCode == StatusCodes.Status413PayloadTooLarge
                    ? "Request payload exceeds maximum allowed size."
                    : "Malformed request payload."
            });
            return;
        }

        ILogger logger = context.RequestServices
            .GetRequiredService<ILoggerFactory>()
            .CreateLogger("Tessera.GlobalExceptionHandler");
        logger.LogError(ex, "Unhandled exception processing {Method} {Path}", context.Request.Method, context.Request.Path);

        context.Response.StatusCode = StatusCodes.Status500InternalServerError;
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsJsonAsync(new
        {
            error = "An unexpected server error occurred."
        });
    });
});

app.Use(async (context, next) =>
{
    ApplySecurityHeaders(context.Response.Headers);
    await next();
});

app.UseCors("TesseraCors");

app.UseWebSockets();

app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/hubs", StringComparison.OrdinalIgnoreCase) &&
        (context.WebSockets.IsWebSocketRequest ||
         string.Equals(context.Request.Headers.Upgrade, "websocket", StringComparison.OrdinalIgnoreCase)) &&
        context.Request.Headers.TryGetValue("Origin", out var originValues))
    {
        string? rawOrigin = originValues.Count == 1 ? originValues[0] : null;
        string? normalizedOrigin = NormalizeOrigin(rawOrigin);
        if (normalizedOrigin is null || !allowedOriginSet.Contains(normalizedOrigin))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsJsonAsync(new { error = "WebSocket origin not allowed." });
            return;
        }
    }

    await next();
});

app.UseRateLimiter();

app.MapHub<UrbanPulseHub>("/hubs/pulse");

app.MapGet("/health", () =>
    Results.Ok(new
    {
        status = "ok",
        timestampUtc = DateTime.UtcNow
    }));

app.MapGet("/api/v1/city/bootstrap", (UrbanMeshActorSystem actors) =>
    Results.Ok(actors.GetBootstrapSnapshot()))
    .RequireRateLimiting("read");

app.MapPost("/api/v1/telemetry/ingest", (
    TelemetryPacketDto packet,
    UrbanMeshActorSystem actors,
    SqliteCityStore cityStore) =>
{
    if (packet is null || packet.Proof is null)
    {
        return Results.BadRequest(new
        {
            accepted = false,
            reason = "Telemetry packet or Schnorr proof is missing."
        });
    }

    var result = actors.ProcessTelemetry(
        packet,
        (nullifier, epochBucket, hexId) => cityStore.TryRecordNullifier(nullifier, epochBucket, hexId));

    if (!result.Accepted)
    {
        return Results.BadRequest(result);
    }

    return Results.Ok(result);
})
    .RequireRateLimiting("write");

app.MapPost("/api/v1/simulation/shockwave", (
    ShockwaveRequestDto req,
    UrbanMeshActorSystem actors) =>
{
    if (!actors.TryApplyShockwave(req, out string? error, out int statusCode))
    {
        return statusCode == StatusCodes.Status404NotFound
            ? Results.NotFound(new { error })
            : Results.BadRequest(new { error });
    }

    return Results.Ok(new
    {
        status = "applied",
        hexId = req.HexId.Trim(),
        scenarioType = req.ScenarioType.Trim(),
        snapshot = actors.GetBootstrapSnapshot()
    });
})
    .RequireRateLimiting("write");

app.MapGet("/api/v1/pois/{id}/history", (
    string id,
    int? limit,
    SqliteCityStore cityStore) =>
{
    if (string.IsNullOrWhiteSpace(id) || !cityStore.PoiExists(id))
    {
        return Results.NotFound(new { error = $"POI '{id}' not found." });
    }

    return Results.Ok(new
    {
        poiId = id.Trim(),
        history = cityStore.GetPoiHistory(id.Trim(), Math.Clamp(limit ?? 60, 1, 500))
    });
})
    .RequireRateLimiting("read");

app.Run();

static void ApplySecurityHeaders(IHeaderDictionary headers)
{
    headers["X-Content-Type-Options"] = "nosniff";
    headers["X-Frame-Options"] = "DENY";
    headers["Referrer-Policy"] = "no-referrer";
    headers["Content-Security-Policy"] = "default-src 'none'; frame-ancestors 'none'";
    headers["Permissions-Policy"] = "geolocation=(), microphone=(), camera=()";
    headers["Cache-Control"] = "no-store";
}

static int ParsePositiveLimit(string? raw, int defaultValue)
{
    if (int.TryParse(raw, out int parsed) && parsed > 0)
    {
        return Math.Clamp(parsed, 1, 100_000);
    }

    return defaultValue;
}

static string[] ResolveAllowedOrigins(IConfiguration configuration)
{
    string? envRaw = Environment.GetEnvironmentVariable("TESSERA_CORS_ORIGINS");
    if (!string.IsNullOrWhiteSpace(envRaw))
    {
        return ParseOriginList(envRaw.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries));
    }

    string[]? configArray = configuration.GetSection("Cors:AllowedOrigins").Get<string[]>();
    if (configArray is { Length: > 0 })
    {
        return ParseOriginList(configArray);
    }

    string? configSingle = configuration["Cors:AllowedOrigins"];
    if (!string.IsNullOrWhiteSpace(configSingle))
    {
        return ParseOriginList(configSingle.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries));
    }

    return new[]
    {
        "http://localhost:3000",
        "http://127.0.0.1:3000",
        "http://localhost:5091",
        "http://127.0.0.1:5091"
    };
}

static string[] ParseOriginList(IEnumerable<string> candidates)
{
    var results = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    foreach (string candidate in candidates)
    {
        string? normalized = NormalizeOrigin(candidate);
        if (normalized is not null)
        {
            results.Add(normalized);
        }
    }

    return results.ToArray();
}

static string? NormalizeOrigin(string? raw)
{
    if (string.IsNullOrWhiteSpace(raw))
    {
        return null;
    }

    string trimmed = raw.Trim();
    if (trimmed.Contains('*'))
    {
        return null;
    }

    if (!Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri))
    {
        return null;
    }

    if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
        !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
    {
        return null;
    }

    if (uri.AbsolutePath != "/" || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
    {
        return null;
    }

    return uri.GetLeftPart(UriPartial.Authority).TrimEnd('/');
}

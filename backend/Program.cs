using Tessera.Api.Actors;
using Tessera.Api.Data;
using Tessera.Api.Domain;
using Tessera.Api.Hubs;
using Tessera.Api.Simulator;

var builder = WebApplication.CreateBuilder(args);

builder.WebHost.UseUrls("http://0.0.0.0:5080");

builder.Services.AddCors(options =>
{
    options.AddPolicy("OpenCors", policy =>
        policy.AllowAnyOrigin()
              .AllowAnyHeader()
              .AllowAnyMethod());
});

builder.Services.AddSingleton(_ =>
{
    var dbPath = Environment.GetEnvironmentVariable("TESSERA_DB_PATH") ?? "tessera.db";
    return new SqliteCityStore(dbPath);
});
builder.Services.AddSingleton<UrbanMeshActorSystem>();
builder.Services.AddHostedService<CitySimulationBackgroundService>();
builder.Services.AddSignalR();

var app = builder.Build();

var store = app.Services.GetRequiredService<SqliteCityStore>();
store.InitializeAndSeed();

var actorSystem = app.Services.GetRequiredService<UrbanMeshActorSystem>();
actorSystem.SeedInfrastructure(store.LoadPois(), store.LoadInitialVehicles());

app.UseCors("OpenCors");

app.MapHub<UrbanPulseHub>("/hubs/pulse");

app.MapGet("/health", () =>
    Results.Ok(new
    {
        status = "ok",
        timestampUtc = DateTime.UtcNow
    }));

app.MapGet("/api/v1/city/bootstrap", (UrbanMeshActorSystem actors) =>
    Results.Ok(actors.GetBootstrapSnapshot()));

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

    var result = actors.ProcessTelemetry(packet);
    if (!result.Accepted)
    {
        return Results.BadRequest(result);
    }

    var nullifier = result.NullifierHash ?? packet.Proof.NullifierHash;
    if (!cityStore.TryRecordNullifier(nullifier, packet.Proof.EpochBucket, packet.HexId))
    {
        return Results.BadRequest(new TelemetryProcessResult(
            Accepted: false,
            Reason: "Duplicate nullifier replay detected in persistent store.",
            NullifierHash: nullifier,
            ServerClassifiedState: result.ServerClassifiedState,
            Features: result.Features));
    }

    return Results.Ok(result);
});

app.MapPost("/api/v1/simulation/shockwave", (
    ShockwaveRequestDto req,
    UrbanMeshActorSystem actors) =>
{
    if (req is null || string.IsNullOrWhiteSpace(req.HexId))
    {
        return Results.BadRequest(new { error = "HexId is required." });
    }

    actors.ApplyShockwave(req);
    return Results.Ok(new
    {
        status = "applied",
        hexId = req.HexId,
        scenarioType = req.ScenarioType,
        snapshot = actors.GetBootstrapSnapshot()
    });
});

app.MapGet("/api/v1/pois/{id}/history", (
    string id,
    int? limit,
    SqliteCityStore cityStore) =>
    Results.Ok(new
    {
        poiId = id,
        history = cityStore.GetPoiHistory(id, Math.Clamp(limit ?? 60, 1, 500))
    }));

app.Run();

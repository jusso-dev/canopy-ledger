using Canopy.Core.Auth;
using Canopy.Core.Cloud;
using Canopy.Core.Config;
using Canopy.Core.Data;
using Canopy.Core.Domain;
using Canopy.Core.ThreatIntel;
using Canopy.Functions;
using Canopy.Functions.Helpers;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

var builder = FunctionsApplication.CreateBuilder(args);
builder.ConfigureFunctionsWebApplication();
builder.Services.AddCanopyOpenTelemetry();

var cfg = SettingsLoader.Load();
var repository = LedgerRepositoryFactory.Create(cfg);
repository.Initialise(cfg);
var sessionKey = repository.GetOrCreateSessionKey();

ICloudAdapter cloudAdapter = cfg.Mode == "demo"
    ? new DemoCloudAdapter(repository, cfg)
    : new AzureCloudAdapter(cfg);
var threatIntel = ThreatIntelFactory.Create(cfg.Mode, repository);
var ledgerService = new LedgerService(repository, cfg, threatIntel: threatIntel);
var notificationService = new NotificationService(repository, cfg, ledgerService);
var preflightService = new PreflightService(cfg, repository, threatIntel: threatIntel);

// Auto-seed demo inventory on fresh start when requested (default enabled in container demo).
var autoSeed = Environment.GetEnvironmentVariable("CANOPY_AUTO_SEED_DEMO");
if (cfg.Mode == "demo" && (string.Equals(autoSeed, "true", StringComparison.OrdinalIgnoreCase) || autoSeed == "1"))
{
    var existingCount = repository.GetWorkloadCount();
    if (existingCount == 0)
    {
        await ledgerService.ScanAsync(cloudAdapter);
    }
}

builder.Services.AddSingleton(cfg);
builder.Services.AddSingleton<ILedgerRepository>(repository);
if (repository is SqliteLedgerRepository sqliteRepo)
{
    builder.Services.AddSingleton(sqliteRepo.Database);
}
builder.Services.AddSingleton(cloudAdapter);
builder.Services.AddSingleton(ledgerService);
builder.Services.AddSingleton(notificationService);
builder.Services.AddSingleton<ScheduledSyncRunner>();
builder.Services.AddSingleton(preflightService);
builder.Services.AddSingleton<IGraphGroupResolver>(sp =>
{
    var logger = sp.GetRequiredService<ILogger<MicrosoftGraphGroupResolver>>();
    return new MicrosoftGraphGroupResolver(cfg, onWarning: msg => logger.LogWarning("{GraphWarning}", msg));
});
builder.Services.AddSingleton(sp =>
{
    var resolver = cfg.Mode == "azure" ? sp.GetRequiredService<IGraphGroupResolver>() : null;
    return new IdentityService(cfg, sessionKey, resolver);
});
builder.Services.AddSingleton<FunctionHttpHelper>();

await builder.Build().RunAsync();

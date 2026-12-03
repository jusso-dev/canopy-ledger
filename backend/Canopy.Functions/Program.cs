using Canopy.Core.Auth;
using Canopy.Core.Cloud;
using Canopy.Core.Config;
using Canopy.Core.Data;
using Canopy.Core.Domain;
using Canopy.Core.ThreatIntel;
using Canopy.Functions;
using Canopy.Functions.Helpers;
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

ICloudAdapter cloudAdapter = cfg.Mode == "demo" ? new DemoCloudAdapter(repository, cfg) : new AzureCloudAdapter(cfg);
var threatIntel = ThreatIntelFactory.Create(cfg.Mode, repository);
var ledgerService = new LedgerService(repository, cfg, threatIntel: threatIntel);
var notificationService = new NotificationService(repository, cfg, ledgerService);
var preflightService = new PreflightService(cfg, repository, threatIntel: threatIntel);

var autoSeed = Environment.GetEnvironmentVariable("CANOPY_AUTO_SEED_DEMO");
if (cfg.Mode == "demo" && (string.Equals(autoSeed, "true", StringComparison.OrdinalIgnoreCase) || autoSeed == "1") && repository.GetWorkloadCount() == 0)
    await ledgerService.ScanAsync(cloudAdapter);

builder.Services.AddSingleton(cfg).AddSingleton<ILedgerRepository>(repository).AddSingleton(cloudAdapter)
    .AddSingleton(ledgerService).AddSingleton(notificationService).AddSingleton<ScheduledSyncRunner>()
    .AddSingleton(preflightService).AddSingleton<FunctionHttpHelper>()
    .AddSingleton<IGraphGroupResolver>(sp => new MicrosoftGraphGroupResolver(cfg,
        onWarning: msg => sp.GetRequiredService<ILogger<MicrosoftGraphGroupResolver>>().LogWarning("{GraphWarning}", msg)))
    .AddSingleton(sp => new IdentityService(cfg, sessionKey, cfg.Mode == "azure" ? sp.GetRequiredService<IGraphGroupResolver>() : null));

if (repository is SqliteLedgerRepository sqliteRepo) builder.Services.AddSingleton(sqliteRepo.Database);

await builder.Build().RunAsync();

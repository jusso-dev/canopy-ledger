using Canopy.Core.Config;

namespace Canopy.Core.Data;

public static class LedgerRepositoryFactory
{
    public static ILedgerRepository Create(CanopyConfig cfg)
    {
        ArgumentNullException.ThrowIfNull(cfg);

        var provider = string.IsNullOrWhiteSpace(cfg.DbProvider)
            ? "sqlite"
            : cfg.DbProvider.Trim().ToLowerInvariant();

        return provider switch
        {
            "sqlite" => new SqliteLedgerRepository(cfg.DbPath),
            "postgres" => CreatePostgres(cfg),
            _ => throw new ArgumentException(
                $"Unsupported database provider: '{cfg.DbProvider}'. Supported providers are 'sqlite' and 'postgres'.",
                nameof(cfg))
        };
    }

    private static PostgresLedgerRepository CreatePostgres(CanopyConfig cfg)
    {
        if (string.IsNullOrWhiteSpace(cfg.DbConnectionString))
        {
            throw new ArgumentException(
                "PostgreSQL provider requires CANOPY_DB_CONNECTION_STRING (CanopyConfig.DbConnectionString).",
                nameof(cfg));
        }

        return new PostgresLedgerRepository(
            cfg.DbConnectionString,
            cfg.DbUseManagedIdentity,
            cfg.ManagedIdentityClientId);
    }
}

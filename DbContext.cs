using System;
using System.Data;
using System.Data.Common;
using System.Linq;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Npgsql.EntityFrameworkCore.PostgreSQL.Infrastructure;
using NpgsqlTypes;

/// <summary>PostgreSQL counterpart of _DbContextOracle and _DbContextSql.</summary>
public abstract class _DbContextPostgreSql : _DbContext
{
    protected _DbContextPostgreSql(DbContextOptions options) : base(options)
    {
        // Scalar EF queries composed with FirstAsync must expose the quoted Value alias.
        sql["now"] = """SELECT CAST(clock_timestamp() AS timestamp without time zone) AS "Value" """;
        sql["utcNow"] = """SELECT clock_timestamp() AS "Value" """;
        sql["user"] = """SELECT current_user::text AS "Value" """;
        sql["dbName"] = """SELECT current_database()::text AS "Value" """;
        sql["schema"] = """SELECT COALESCE(current_schema()::text, '') AS "Value" """;
        sql["server"] = """SELECT COALESCE(host(inet_server_addr()), 'local') AS "Value" """;
        sql["dbInfo"] = """SELECT concat(current_user, '@', current_database(), '/', current_schema()) AS "Value" """;
        sql["dbInfoFull"] = """SELECT concat(current_user, '@', current_database(), '/', current_schema(), ' (', COALESCE(host(inet_server_addr()), 'local'), ')') AS "Value" """;
    }

    /// <summary>EF default schema; empty leaves names unqualified (server search_path applies).</summary>
    public string Schema { get; protected set; } = "";

    /// <summary>Opt in/out in DbContextOptions or override in an application context.</summary>
    protected virtual bool TranslateOracleMappings { get; set; } = true;
    protected virtual bool LowercaseIdentifiers { get; set; }

    // Include any additional model-affecting per-instance settings in an overridden key.
    protected virtual object? AdditionalModelCacheKey => null;

    internal object GetPostgreSqlModelCacheKey(bool designTime) =>
        (GetType(), Schema, TranslateOracleMappings, LowercaseIdentifiers, AdditionalModelCacheKey, designTime);

    /// <summary>Identical self-configuration pattern to the existing Oracle context.</summary>
    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
    {
        base.OnConfiguring(optionsBuilder);
        var settings = GetDbContextOptions(ConnectionId, ".postgresql");
        TranslateOracleMappings = settings.TranslateOracleMappings ?? TranslateOracleMappings;
        LowercaseIdentifiers = settings.LowercaseIdentifiers ?? LowercaseIdentifiers;

        if (!optionsBuilder.IsConfigured)
        {
            if (string.IsNullOrWhiteSpace(ConnectionId))
                throw new InvalidOperationException("Set ConnectionId or configure UseNpgsql before creating the context.");

            var raw = Share.Configuration.GetConnectionString(ConnectionId);
            if (string.IsNullOrWhiteSpace(raw))
                throw new InvalidOperationException($"ConnectionStrings:{ConnectionId} is not configured.");

            // Configuration schema has priority over the legacy Schema= alias.
            var clean = NormalizeConnectionString(raw, settings.Schema ?? Schema, out var schema);
            Schema = schema;
            optionsBuilder.UseNpgsql(clean, pg => ConfigureSettings(pg, settings));
        }
        else
        {
            // DI-supplied connection, data source and provider options remain authoritative.
            var provider = optionsBuilder.Options.Extensions.SingleOrDefault(e => e.Info.IsDatabaseProvider);
            if (provider?.GetType().Assembly.GetName().Name != "Npgsql.EntityFrameworkCore.PostgreSQL")
                throw new InvalidOperationException("_DbContextPostgreSql requires UseNpgsql, not Oracle or SQL Server.");

            // For externally supplied connections use explicit configuration or the
            // derived Schema property; never silently modify a DI-owned connection.
            Schema = SelectSchema(settings.Schema, Schema);
        }

        optionsBuilder.ReplaceService<IModelCacheKeyFactory, PostgreSqlModelCacheKeyFactory>();
    }

    private void ConfigureSettings(NpgsqlDbContextOptionsBuilder options, DbContextSettings settings)
    {
        if (settings.MinBatchSize is int min) options.MinBatchSize(min);
        if (settings.MaxBatchSize is int max) options.MaxBatchSize(max);
        if (settings.CommandTimeout is int seconds) options.CommandTimeout(seconds);

        // SQLSTATE values are five-character strings, not Oracle/SQL Server integer codes.
        var states = settings.SqlStatesToAdd;
        if (states is not null && states.Any(s => s.Length != 5 ||
                s.Any(c => !(c >= '0' && c <= '9') && !(c >= 'A' && c <= 'Z'))))
            throw new InvalidOperationException("PostgreSQL SqlStatesToAdd must contain five-character SQLSTATE codes.");
        if (settings.RetryCount is > 0 || (states?.Count > 0 && settings.RetryCount != 0))
            options.EnableRetryOnFailure(settings.RetryCount ?? 3,
                TimeSpan.FromSeconds(settings.MaxRetryDelay ?? 30), states);
        if (settings.RetryCount is < 0)
            throw new InvalidOperationException("RetryCount must be nonnegative.");

        if (!string.IsNullOrWhiteSpace(settings.PostgreSqlVersion))
        {
            var value = settings.PostgreSqlVersion;
            if (int.TryParse(value, out var major) && major > 0)
                options.SetPostgresVersion(major, 0);
            else if (Version.TryParse(value, out var version) && version.Major > 0)
                options.SetPostgresVersion(version.Major, version.Minor);
            else
                throw new InvalidOperationException("PostgreSqlVersion must be a major or major.minor version.");
        }

        if (settings.QuerySplittingBehavior is int split)
        {
            if (!Enum.IsDefined(typeof(QuerySplittingBehavior), split))
                throw new InvalidOperationException("Invalid QuerySplittingBehavior.");
            options.UseQuerySplittingBehavior((QuerySplittingBehavior)split);
        }
        if (settings.RelationalNulls is bool nulls) options.UseRelationalNulls(nulls);
        ConfigurePostgreSqlOptions(options);
    }

    /// <summary>Additional provider options when this context configures its own connection.</summary>
    protected virtual void ConfigurePostgreSqlOptions(NpgsqlDbContextOptionsBuilder options) { }

    /// <summary>Accept legacy Schema=, but preserve Database= and all Npgsql connection fields.</summary>
    public static string FixConnectionString(string connectionString) =>
        NormalizeConnectionString(connectionString, null, out _);

    /// <summary>Compatibility with the Oracle protected hook; recognizes legacy Schema= only.</summary>
    protected bool setSchema(string? connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString)) return false;
        var builder = new DbConnectionStringBuilder { ConnectionString = connectionString };
        if (!builder.TryGetValue("Schema", out var value)) return false;
        var schema = SelectSchema(value?.ToString(), "");
        if (schema.Length == 0) return false;
        Schema = schema;
        return true;
    }

    private static string SelectSchema(string? preferred, string? fallback) =>
        !string.IsNullOrWhiteSpace(preferred) ? preferred.Trim() : fallback?.Trim() ?? "";

    private static string NormalizeConnectionString(string connectionString, string? preferredSchema, out string schema)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        // A real connection-string parser handles quoted passwords containing semicolons.
        // Never reuse Share.ConnStrSchema(), which also strips PostgreSQL's Database= field.
        var raw = new DbConnectionStringBuilder { ConnectionString = connectionString };
        raw.TryGetValue("Schema", out var legacy);
        raw.Remove("Schema");
        schema = SelectSchema(preferredSchema, legacy?.ToString());
        var pg = new NpgsqlConnectionStringBuilder(raw.ConnectionString);
        if (schema.Length != 0 && string.IsNullOrWhiteSpace(pg.SearchPath))
            pg.SearchPath = PostgreSqlModelMapping.QuoteIdentifier(schema);
        // Explicit Search Path is respected even when distinct from the EF default schema.
        return pg.ConnectionString;
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        if (!string.IsNullOrWhiteSpace(Schema)) modelBuilder.HasDefaultSchema(Schema);
        // _DbContext calls the existing application onModelCreatingPartial override.
        base.OnModelCreating(modelBuilder);
        if (TranslateOracleMappings)
            PostgreSqlModelMapping.TranslateOracleTypes(modelBuilder, LowercaseIdentifiers);
        if (LowercaseIdentifiers)
            PostgreSqlModelMapping.LowercaseSimpleIdentifiers(modelBuilder);
        // The application's final PostgreSQL mapping has the last word.
        OnPostgreSqlModelCreating(modelBuilder);
    }

    /// <summary>Final overrides for database-specific mappings after the legacy model hook.</summary>
    protected virtual void OnPostgreSqlModelCreating(ModelBuilder modelBuilder) { }

    /// <summary>Same signature as the inherited parameter factory; handles database NULL correctly.</summary>
    public new static DbParameter CreateParam(DbCommand dbCommand, string paramName,
        object? value, DbType dbType = DbType.String, int size = 32767,
        ParameterDirection direction = ParameterDirection.Input)
    {
        ArgumentNullException.ThrowIfNull(dbCommand);
        var parameter = dbCommand.CreateParameter();
        parameter.ParameterName = paramName;
        parameter.DbType = dbType;
        parameter.Direction = direction;
        parameter.IsNullable = true;
        if (dbType is DbType.String or DbType.AnsiString or DbType.StringFixedLength
            or DbType.AnsiStringFixedLength or DbType.Binary)
            parameter.Size = size;
        parameter.Value = value ?? DBNull.Value;
        return parameter;
    }

    /// <summary>Native PostgreSQL types (jsonb, arrays, UUID, timestamps, etc.).</summary>
    public static NpgsqlParameter CreateParam(string paramName, object? value,
        NpgsqlDbType dbType, ParameterDirection direction = ParameterDirection.Input) =>
        new(paramName, dbType) { Value = value ?? DBNull.Value, Direction = direction, IsNullable = true };
}

/// <summary>EF normally caches by context CLR type only; include schema and mapping flags.</summary>
public sealed class PostgreSqlModelCacheKeyFactory : IModelCacheKeyFactory
{
    public object Create(DbContext context, bool designTime) =>
        context is _DbContextPostgreSql pg
            ? pg.GetPostgreSqlModelCacheKey(designTime)
            : (object)(context.GetType(), designTime);

    public object Create(DbContext context) => Create(context, false);
}

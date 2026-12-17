using System;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

/// <summary>
/// Conservative translation of common Oracle scaffold metadata. This does not
/// translate arbitrary SQL, operate on a live database, or change CLR entities.
/// PostgreSQL-specific overrides should be applied in OnPostgreSqlModelCreating.
/// </summary>
public static class PostgreSqlModelMapping
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(1);

    public static string QuoteIdentifier(string value) =>
        "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    public static void TranslateOracleTypes(ModelBuilder modelBuilder, bool lowercaseIdentifiers = false)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        if (string.Equals(modelBuilder.Model.GetCollation(), "USING_NLS_COMP", StringComparison.OrdinalIgnoreCase))
            modelBuilder.UseCollation(null);

        foreach (var entity in modelBuilder.Model.GetEntityTypes().ToList())
        {
            foreach (var property in entity.GetDeclaredProperties().ToList())
            {
                // Read explicit store-type metadata, not Npgsql's inferred default mapping.
                var configuredType = property.FindAnnotation(RelationalAnnotationNames.ColumnType)?.Value as string;
                var clr = property.GetValueConverter()?.ProviderClrType ?? property.GetProviderClrType() ?? property.ClrType;
                clr = Nullable.GetUnderlyingType(clr) ?? clr;
                if (!string.IsNullOrWhiteSpace(configuredType))
                {
                    var mapped = MapOracleColumnType(configuredType, clr);
                    if (mapped is not null) property.SetColumnType(mapped);
                }

                if (string.Equals(property.GetCollation(), "USING_NLS_COMP", StringComparison.OrdinalIgnoreCase))
                    property.SetCollation(null);
                // Defaults are translated only for well-known exact expressions.
                var defaultSql = property.GetDefaultValueSql();
                if (defaultSql is not null)
                {
                    var mappedSql = MapOracleDefault(defaultSql, lowercaseIdentifiers);
                    if (mappedSql is not null) property.SetDefaultValueSql(mappedSql);
                }
            }
        }
    }

    /// <summary>
    /// Returns a PostgreSQL store type for recognized Oracle metadata; null leaves the mapping alone.
    /// CLR/provider type determines NUMBER mapping; confirm against the migrated column definition.
    /// </summary>
    public static string? MapOracleColumnType(string oracleType, Type providerClrType)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(oracleType);
        ArgumentNullException.ThrowIfNull(providerClrType);
        var raw = oracleType.Trim();
        var type = Regex.Replace(raw.ToUpperInvariant(), @"\s+", " ", RegexOptions.CultureInvariant, RegexTimeout);
        var clr = Nullable.GetUnderlyingType(providerClrType) ?? providerClrType;
        if (clr.IsEnum) clr = Enum.GetUnderlyingType(clr);

        // PostgreSQL DATE is date-only; Oracle DATE includes hours, minutes and seconds.
        // Lowercase "date" is intentionally treated as an explicit PostgreSQL mapping.
        if (raw == "DATE") return clr == typeof(DateOnly) ? "date" : "timestamp without time zone";
        if (type is "CLOB" or "NCLOB" or "LONG") return "text";
        if (type is "BLOB" or "LONG RAW" || Matches(type, @"^RAW(?:\s*\(\s*\d+\s*\))?$"))
            return "bytea";
        if (type == "BINARY_FLOAT") return "real";
        if (type == "BINARY_DOUBLE") return "double precision";

        var varchar = Match(type, @"^(?:VARCHAR2|NVARCHAR2)\s*(?:\(\s*(\d+)\s*(?:BYTE|CHAR)?\s*\))?$");
        if (varchar.Success) return varchar.Groups[1].Success ? $"varchar({varchar.Groups[1].Value})" : "varchar";

        // CHAR(n BYTE) is Oracle-specific; CHAR(n) itself already works in PostgreSQL.
        var character = Match(type, @"^(?:NCHAR|CHAR)\s*\(\s*(\d+)\s+(?:BYTE|CHAR)\s*\)$|^NCHAR\s*\(\s*(\d+)\s*\)$");
        if (character.Success)
            return $"character({(character.Groups[1].Success ? character.Groups[1].Value : character.Groups[2].Value)})";

        var number = Match(type, @"^NUMBER\s*(?:\(\s*(\*|\d+)\s*(?:,\s*(-?\d+)\s*)?\))?$");
        if (number.Success)
        {
            // Integral CLR types use corresponding PG integer types, matching a
            // common migration schema. Fractional values remain numeric for decimal.
            // A different target type must be explicitly mapped by the application.
            if (clr == typeof(short) || clr == typeof(byte) || clr == typeof(sbyte)) return "smallint";
            if (clr == typeof(int)) return "integer";
            if (clr == typeof(long)) return "bigint";
            if (clr == typeof(float)) return "real";
            if (clr == typeof(double)) return "double precision";
            if (clr == typeof(bool)) return "boolean";
            if (clr != typeof(decimal)) return null;
            if (!number.Groups[1].Success || number.Groups[1].Value == "*") return "numeric";
            var precision = number.Groups[1].Value;
            var scale = number.Groups[2].Success ? number.Groups[2].Value : "0";
            return $"numeric({precision},{scale})";
        }

        // PostgreSQL supports at most six fractional-second digits. Retaining Oracle
        // precision above six is impossible with the built-in timestamp type.
        // Leave native PostgreSQL timestamp types alone; only translate uppercase
        // Oracle scaffold syntax (and Oracle-specific LOCAL TIME ZONE).
        var timestamp = Match(type, @"^TIMESTAMP(?:\s*\(\s*(\d+)\s*\))?(?:\s+(WITH LOCAL TIME ZONE|WITH TIME ZONE))?$");
        if (timestamp.Success && (raw == raw.ToUpperInvariant() || type.Contains("LOCAL TIME ZONE", StringComparison.Ordinal)))
        {
            var precision = timestamp.Groups[1].Success
                ? $"({Math.Min(6, int.Parse(timestamp.Groups[1].Value, CultureInfo.InvariantCulture))})"
                : "";
            return $"timestamp{precision} {(timestamp.Groups[2].Success ? "with" : "without")} time zone";
        }
        return null;
    }

    /// <summary>Translate only known defaults; all other SQL is left for project review.</summary>
    public static string? MapOracleDefault(string sql, bool lowercaseIdentifiers = false)
    {
        var expression = sql.Trim();
        var upper = expression.ToUpperInvariant();
        if (upper is "SYSDATE" or "SYSDATE()") return "LOCALTIMESTAMP";
        if (upper is "SYSTIMESTAMP" or "SYSTIMESTAMP()") return "CURRENT_TIMESTAMP";
        if (Matches(upper, @"^SYS_EXTRACT_UTC\s*\(\s*SYSTIMESTAMP\s*\)$"))
            return "(CURRENT_TIMESTAMP AT TIME ZONE 'UTC')";

        // Handle ordinary unquoted Oracle identifiers, not arbitrary expressions.
        var sequence = Match(expression, @"^(?:([A-Za-z_][A-Za-z_0-9$#]*)\.)?([A-Za-z_][A-Za-z_0-9$#]*)\.NEXTVAL$", RegexOptions.IgnoreCase);
        if (!sequence.Success) return null;
        string Normalize(string name) => QuoteIdentifier(lowercaseIdentifiers
            ? name.ToLowerInvariant() : name.ToUpperInvariant());
        var qualified = (sequence.Groups[1].Success ? Normalize(sequence.Groups[1].Value) + "." : "")
            + Normalize(sequence.Groups[2].Value);
        return $"nextval('{qualified}'::regclass)";
    }

    /// <summary>
    /// Opt-in lower-case physical table/view/column names, preserving underscores.
    /// Explicit schemas, sequence definitions, constraint/index names and
    /// per-store-object column overrides are intentionally not renamed.
    /// Best suited to ordinary reverse-engineered entities, not table splitting.
    /// </summary>
    public static void LowercaseSimpleIdentifiers(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        foreach (var entity in modelBuilder.Model.GetEntityTypes().ToList())
        {
            var table = entity.GetTableName();
            if (table is not null) entity.SetTableName(table.ToLowerInvariant());
            var view = entity.GetViewName();
            if (view is not null) entity.SetViewName(view.ToLowerInvariant());
            foreach (var property in entity.GetDeclaredProperties())
            {
                var name = property.GetColumnName();
                if (name is not null) property.SetColumnName(name.ToLowerInvariant());
            }
        }
    }

    private static Match Match(string value, string pattern, RegexOptions options = RegexOptions.None) =>
        Regex.Match(value, pattern, options | RegexOptions.CultureInvariant, RegexTimeout);

    private static bool Matches(string value, string pattern) => Match(value, pattern).Success;
}

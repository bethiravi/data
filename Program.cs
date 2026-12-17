using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Npgsql;
using NpgsqlTypes;

static void Assert(bool condition, string test)
{
    if (!condition) throw new InvalidOperationException($"FAILED: {test}");
    Console.WriteLine($"PASS: {test}");
}

var clean = _DbContextPostgreSql.FixConnectionString(
    """Host=localhost;Database=migrated;Username=demo;Password="s;ec=ret";Schema=APP""");
var parsed = new NpgsqlConnectionStringBuilder(clean);
Assert(parsed.Database == "migrated", "Database keyword preserved");
Assert(parsed.Password == "s;ec=ret", "Quoted semicolon password preserved");
Assert(parsed.SearchPath == "\"APP\"", "Legacy schema becomes quoted search path");
var withPath = new NpgsqlConnectionStringBuilder(_DbContextPostgreSql.FixConnectionString(
    "Host=localhost;Database=db;Username=demo;Schema=app;Search Path=app,public"));
Assert(withPath.SearchPath == "app,public", "Explicit search path preserved");

Assert(PostgreSqlModelMapping.MapOracleColumnType("DATE", typeof(DateTime)) == "timestamp without time zone", "Oracle DATE preserves time");
Assert(PostgreSqlModelMapping.MapOracleColumnType("date", typeof(DateOnly)) is null, "Explicit PostgreSQL date left unchanged");
Assert(PostgreSqlModelMapping.MapOracleColumnType("VARCHAR2(60 CHAR)", typeof(string)) == "varchar(60)", "VARCHAR2 mapping");
Assert(PostgreSqlModelMapping.MapOracleColumnType("NUMBER(12,2)", typeof(decimal)) == "numeric(12,2)", "Decimal precision preserved");
Assert(PostgreSqlModelMapping.MapOracleColumnType("NUMBER(10)", typeof(int)) == "integer", "Integer target mapping");
Assert(PostgreSqlModelMapping.MapOracleColumnType("NUMBER(1)", typeof(bool)) == "boolean", "Native boolean target mapping");
Assert(PostgreSqlModelMapping.MapOracleColumnType("TIMESTAMP(9) WITH LOCAL TIME ZONE", typeof(DateTime)) == "timestamp(6) with time zone", "Timestamp precision bounded");
Assert(PostgreSqlModelMapping.MapOracleDefault("APP.SEQ_ID.NEXTVAL", true) == "nextval('\"app\".\"seq_id\"'::regclass)", "Sequence default translated");
Assert(PostgreSqlModelMapping.MapOracleDefault("SYSDATE") == "LOCALTIMESTAMP", "SYSDATE translated");
Assert(PostgreSqlModelMapping.MapOracleDefault("NVL(X,Y)") is null, "Arbitrary SQL not guessed");

using (var cmd = new NpgsqlCommand())
{
    var param = _DbContextPostgreSql.CreateParam(cmd, "value", null, DbType.String);
    Assert(param.Value is DBNull, "Provider-neutral parameter uses DBNull");
    var json = _DbContextPostgreSql.CreateParam("json", "{}", NpgsqlDbType.Jsonb);
    Assert(json.NpgsqlDbType == NpgsqlDbType.Jsonb, "Native jsonb parameter");
}

var settings = new Dictionary<string, string?>
{
    ["ConnectionStrings:A"] = "Host=localhost;Database=demo;Username=demo;Schema=app_a",
    ["ConnectionStrings:B"] = "Host=localhost;Database=demo;Username=demo;Schema=app_b",
    ["DbContextOptions:.postgresql:CommandTimeout"] = "55",
    ["DbContextOptions:.postgresql:TranslateOracleMappings"] = "true",
    ["DbContextOptions:.postgresql:LowercaseIdentifiers"] = "true",
    ["DbContextOptions:A:CommandTimeout"] = "25"
};
Share.Configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
_DbContext.SetDbContextOptions(Share.Configuration);
using (var a = new DemoContext(new DbContextOptions<DemoContext>(), "A"))
using (var b = new DemoContext(new DbContextOptions<DemoContext>(), "B"))
{
    // Build and inspect models without connecting to a database.
    var am = a.Model.FindEntityType(typeof(Customer))!;
    var bm = b.Model.FindEntityType(typeof(Customer))!;
    Assert(am.GetSchema() == "app_a" && bm.GetSchema() == "app_b", "Model cache isolated by schema");
    Assert(am.GetTableName() == "customer", "Lowercase table mapping");
    Assert(am.FindProperty(nameof(Customer.Name))!.GetColumnType() == "varchar(60)", "Legacy fluent type applied");
    Assert(am.FindProperty(nameof(Customer.IsActive))!.GetValueConverter() is not null, "Legacy Y/N converter retained");
    Assert(am.FindProperty(nameof(Customer.OverrideValue))!.GetColumnType() == "text", "Final PostgreSQL override wins");
    Assert(a.Database.GetCommandTimeout() == 25 && b.Database.GetCommandTimeout() == 55, "Per-connection settings override shared settings");
    var sql = a.Customers.Where(c => c.Id == 42).ToQueryString();
    Assert(sql.Replace("\"", "").Contains("app_a.customer"), "PostgreSQL query generated");
}

var external = new DbContextOptionsBuilder<DemoContext>()
    .UseNpgsql("Host=localhost;Database=external;Username=demo", o => o.CommandTimeout(17))
    .Options;
using (var di = new DemoContext(external, "External"))
{
    Assert(di.Database.GetCommandTimeout() == 17, "Externally configured provider options preserved");
    Assert(new NpgsqlConnectionStringBuilder(di.Database.GetConnectionString()).Database == "external", "DI connection retained");
}

// Optional, read-only live tests; no schema creation or application table access.
string? live = Environment.GetEnvironmentVariable("PEC_POSTGRES_TEST_CONNECTION");
if (!string.IsNullOrWhiteSpace(live))
{
    var opts = new DbContextOptionsBuilder<DemoContext>().UseNpgsql(live).Options;
    await using var context = new DemoContext(opts, "Live");
    Assert(await context.Database.CanConnectAsync(), "Live connection");
    var utc = await context.UtcNowAsync();
    Assert(utc.Kind == DateTimeKind.Utc && (DateTime.UtcNow - utc).Duration() < TimeSpan.FromMinutes(5), "Live database UTC clock");
    Console.WriteLine($"DB clock (session time): {await context.NowAsync():O}");
    Assert(!string.IsNullOrWhiteSpace(await context.DbUserAsync()), "Live user query");
    Assert(!string.IsNullOrWhiteSpace(await context.DbNameAsync()), "Live database name query");
    _ = await context.DbSchemaAsync();
    Assert(!string.IsNullOrWhiteSpace(await context.DbServerAsync()), "Live server address query");
    Assert(!string.IsNullOrWhiteSpace(await context.DbInfoAsync()), "Live info query");
    Assert(!string.IsNullOrWhiteSpace(await context.DbInfoFullAsync()), "Live full info query");
}
else
{
    Console.WriteLine("Live tests skipped: set PEC_POSTGRES_TEST_CONNECTION to run them.");
}

Console.WriteLine("All selected smoke tests passed.");

sealed class DemoContext : _DbContextPostgreSql
{
    public DemoContext(DbContextOptions<DemoContext> options, string id) : base(options) => ConnectionId = id;

    public DbSet<Customer> Customers => Set<Customer>();

    protected override void onModelCreatingPartial(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Customer>(entity =>
        {
            entity.ToTable("CUSTOMER");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).HasColumnName("CUSTOMER_ID").HasColumnType("NUMBER(10)");
            entity.Property(e => e.Name).HasColumnName("NAME").HasColumnType("VARCHAR2(60 CHAR)");
            entity.Property(e => e.Created).HasColumnName("CREATED").HasColumnType("DATE").HasDefaultValueSql("SYSDATE");
            entity.Property(e => e.IsActive).HasColumnName("ACTIVE").HasColumnType("CHAR(1 BYTE)").HasConversion(new BoolToYNConverter());
            entity.Property(e => e.OverrideValue).HasColumnName("OVERRIDE_VALUE").HasColumnType("VARCHAR2(20)");
        });
    }

    protected override void OnPostgreSqlModelCreating(ModelBuilder modelBuilder) =>
        modelBuilder.Entity<Customer>().Property(e => e.OverrideValue).HasColumnType("text");
}

sealed class Customer
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public DateTime Created { get; set; }
    public bool IsActive { get; set; }
    public string OverrideValue { get; set; } = "";
}

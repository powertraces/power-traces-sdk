using System.Diagnostics;
using Microsoft.Data.SqlClient;
using OpenTelemetry.Logs;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using PowerTraces;

var builder = WebApplication.CreateBuilder(args);

// This is the whole point of the library: point it at a SQL Server database and every span/log the
// app emits gets written straight there — no collector, no EF Core, no migrations. Every setting
// (connection string, schema, the dashboard's title, login and allowed networks) comes from the
// "PowerTraces" section of appsettings*.json; set the connection string in
// appsettings.Development.json or via `dotnet user-secrets set PowerTraces:SqlServer "..."`.
// The sample's own /work endpoint queries the same database.
var connectionString = builder.Configuration["PowerTraces:SqlServer"] is { Length: > 0 } configured
    ? configured
    : throw new InvalidOperationException("Missing PowerTraces:SqlServer.");

var resourceBuilder = ResourceBuilder.CreateDefault().AddService("powertraces-exporter-sample-app");

builder.Services.AddOpenTelemetry()
    .WithTracing(tracing => tracing
        .SetResourceBuilder(resourceBuilder)
        .AddAspNetCoreInstrumentation()
        .AddHttpClientInstrumentation()
        // Lets you see for yourself that the exporter's own schema-init/writer traffic never
        // shows up in the dashboard — even with every SQL statement this app issues instrumented,
        // including the ones PowerTraces.MSSQL makes to its own tables.
        .AddSqlClientInstrumentation(o => o.RecordException = true)
        .AddSource(SampleActivitySource.Name))
    .WithLogging(logging => logging
        .SetResourceBuilder(resourceBuilder));

// PowerTraces, all from the "PowerTraces" section of the app's configuration (read when first
// needed, so nothing is passed here): the SQL Server database (PowerTraces:SqlServer), this app's
// own traces and logs written to it (the dashboard's own requests left out), and the dashboard over
// it. The exporter joins the OpenTelemetry setup above by itself.
builder.Services.AddPowerTraces()
    .AddSqlServer()
    .AddExporter()
    .AddDashboard();

var app = builder.Build();

app.MapGet("/", () => Results.Redirect(PowerTracesConfiguration.GetDashboardPath(app.Configuration)));

// A few endpoints that generate varied spans/logs, purely so there's something to look at in the
// dashboard right after startup.
app.MapGet("/hello/{name}", (string name, ILogger<Program> logger) =>
{
    using var activity = SampleActivitySource.Source.StartActivity("greet");
    activity?.SetTag("greet.name", name);

    logger.LogInformation("Greeting {Name}", name);
    return Results.Ok(new { message = $"Hello, {name}!" });
});

app.MapGet("/work", async (ILogger<Program> logger) =>
{
    using var activity = SampleActivitySource.Source.StartActivity("do-work");
    logger.LogInformation("Starting simulated work");

    await SimulateStepAsync("step-1", logger);
    // A genuine DB call the HOST app makes — deliberately against no particular table (just
    // @@VERSION), so with AddSqlClientInstrumentation() enabled above you get a real, visible SQL
    // span here to contrast against PowerTraces.MSSQL's own internal writes, which never show up.
    await QueryDatabaseAsync(connectionString, logger);
    await SimulateStepAsync("step-2", logger);

    logger.LogInformation("Work complete");
    return Results.Ok(new { status = "done" });
});

app.MapGet("/fail", (ILogger<Program> logger) =>
{
    using var activity = SampleActivitySource.Source.StartActivity("fail-on-purpose");
    try
    {
        throw new InvalidOperationException("Simulated failure — this is what an error trace looks like.");
    }
    catch (Exception ex)
    {
        // Records the exception with its stack and the code around each line of this app that it
        // passed through (sources come from the PDB — see <EmbedAllSources> in the .csproj).
        activity.RecordExceptionWithSource(ex);
        logger.LogError(ex, "Something went wrong handling the request");
        return Results.Problem(ex.Message, statusCode: StatusCodes.Status500InternalServerError);
    }
});

// The dashboard: traces/logs UI + its query API, mounted at PowerTraces:Dashboard:Path (default
// /otel), over the database added above. Creates its own tables if they don't exist yet. Its title
// and allowed networks come from PowerTraces:Dashboard in configuration (Disabled: true turns it
// off), the admin accounts from PowerTraces:Security; leave Admins out for an open dashboard (e.g.
// when the host already puts it behind its own auth/network boundary).
app.MapPowerTraces();

app.Run();

static async Task SimulateStepAsync(string stepName, ILogger logger)
{
    using var activity = SampleActivitySource.Source.StartActivity(stepName);
    logger.LogDebug("Running {Step}", stepName);
    await Task.Delay(Random.Shared.Next(20, 150));
}

static async Task QueryDatabaseAsync(string connectionString, ILogger logger)
{
    await using var connection = new SqlConnection(connectionString);
    await connection.OpenAsync();

    await using var command = connection.CreateCommand();
    command.CommandText = "SELECT @@VERSION;";
    var version = (string)(await command.ExecuteScalarAsync())!;

    logger.LogDebug("SQL Server version: {Version}", version);
}

internal static class SampleActivitySource
{
    public const string Name = "PowerTraces.SampleApp";
    public static readonly ActivitySource Source = new(Name);
}

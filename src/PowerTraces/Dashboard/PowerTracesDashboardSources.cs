using Microsoft.Extensions.DependencyInjection;
using PowerTraces.Dashboard.Query;
using PowerTraces.Storage;

namespace PowerTraces.Dashboard;

/// <summary>One registered store: what <c>MapPowerTracesDashboard</c> finds in DI and lists in
/// its source picker, and what <c>MapPowerTracesCollector</c> (PowerTraces.Collector) writes
/// received telemetry to. Registered by <see cref="PowerTracesDashboardSources.AddPowerTracesDashboardStore"/>.</summary>
public sealed record PowerTracesDashboardSource(string Name, PowerTracesDatabaseProvider Provider);

/// <summary>Registers dashboard stores so a dashboard mount can find them all by itself. Each
/// provider package's <c>AddPowerTracesXxxDashboard(...)</c> calls this; a custom
/// <see cref="IDashboardStore"/> can call it too, to show up in the same picker.</summary>
public static class PowerTracesDashboardSources
{
    /// <summary>Registers <paramref name="create"/>'s store under <see cref="PowerTracesDashboardOptions.Name"/>
    /// (default: the database's name) for <c>MapPowerTracesDashboard</c> to discover, and also
    /// under <paramref name="provider"/> for mounts that still name a provider. With
    /// <paramref name="createWriter"/>, the same database can also be written to under that name,
    /// which is how <c>MapPowerTracesCollector</c> stores the telemetry it receives.</summary>
    public static IServiceCollection AddPowerTracesDashboardStore(
        this IServiceCollection services, PowerTracesDatabaseProvider provider, PowerTracesDashboardOptions options,
        Func<PowerTracesDashboardOptions, IDashboardStore> create,
        Func<PowerTracesExporterOptions, IStorageWriter>? createWriter = null,
        Func<string, bool>? parsesConnectionString = null)
    {
        var problems = PowerTracesProblems.For(services);
        var name = string.IsNullOrWhiteSpace(options.Name) ? DefaultName(provider) : options.Name!.Trim();
        if (!string.IsNullOrWhiteSpace(options.ConnectionString))
        {
            var badShape = PowerTracesConnectionStrings.Check(provider, options.ConnectionString)
                ?? (parsesConnectionString is not null && !parsesConnectionString(options.ConnectionString) ? PowerTracesConnectionStrings.DriverRejected(provider) : null);
            if (badShape is not null)
            {
                problems.Report("Stores", PowerTracesProblemSeverity.Error, $"Store \"{name}\" is left out: {badShape}");
                return services;
            }
        }

        try
        {
            options.Validate();
        }
        catch (InvalidOperationException ex)
        {
            problems.Report("Stores", PowerTracesProblemSeverity.Error, $"Store \"{name}\" is left out: {ex.Message}");
            return services;
        }

        var taken = services.Select(d => d.ImplementationInstance).OfType<PowerTracesDashboardSource>()
            .FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));
        if (taken is not null)
        {
            problems.Report("Stores", PowerTracesProblemSeverity.Error,
                $"Two stores are named \"{name}\"; only the first ({taken.Provider}) is used. Give each its own name " +
                "(PowerTraces:Stores:<name>, .AddSqlServer(\"<name>\", connectionString), or PowerTracesDashboardOptions.Name).");
            return services;
        }

        var key = StoreKey(name);

        services.AddKeyedSingleton<IDashboardStore>(key, (_, _) => create(options));
        // The same instance, for MapPowerTracesDashboard(prefix, provider). With two stores of one
        // provider the later one wins this key, as before; the picker shows both.
        services.AddKeyedSingleton<IDashboardStore>(provider, (sp, _) => sp.GetRequiredKeyedService<IDashboardStore>(key));
        services.AddSingleton(new PowerTracesDashboardSource(name, provider));
        services.AddSingleton(new PowerTracesStoreRegistration(name, provider, options, createWriter));

        if (createWriter is not null)
        {
            services.AddKeyedSingleton<IStorageWriter>(key, (_, _) => createWriter(new PowerTracesExporterOptions
            {
                ConnectionString = options.ConnectionString,
                Schema = options.Schema,
            }));
        }

        return services;
    }

    /// <summary>Every registered store, in registration order — what the dashboard, the collector
    /// and <c>AddPowerTraces().AddExporter()</c> work with. A store listed under
    /// <c>PowerTraces:Stores</c> whose database wasn't added to <c>AddPowerTraces(...)</c> (e.g.
    /// <c>.AddPostgreSql()</c>) is reported (see <see cref="PowerTracesProblems"/>), so it isn't
    /// silently missing.</summary>
    public static IReadOnlyList<PowerTracesDashboardSource> GetSources(IServiceProvider services)
    {
        services.GetService<PowerTracesBuilderState>()?.ReportStoresLeftOver();
        return services.GetServices<PowerTracesDashboardSource>().ToList();
    }

    /// <summary>The DI key a store named <paramref name="name"/> is registered under.</summary>
    public static string StoreKey(string name) => "PowerTraces.Dashboard.Source:" + name;

    /// <summary>"SQL Server", "PostgreSQL", "MongoDB", "MySQL", "SQLite" or "ClickHouse".</summary>
    public static string DefaultName(PowerTracesDatabaseProvider provider) => provider switch
    {
        PowerTracesDatabaseProvider.SqlServer => "SQL Server",
        PowerTracesDatabaseProvider.PostgreSql => "PostgreSQL",
        PowerTracesDatabaseProvider.MongoDb => "MongoDB",
        PowerTracesDatabaseProvider.MySql => "MySQL",
        PowerTracesDatabaseProvider.Sqlite => "SQLite",
        PowerTracesDatabaseProvider.ClickHouse => "ClickHouse",
        _ => provider.ToString(),
    };
}

/// <summary>What the exporter needs to write to a registered store with its own settings.</summary>
internal sealed record PowerTracesStoreRegistration(
    string Name, PowerTracesDatabaseProvider Provider, PowerTracesDashboardOptions Options,
    Func<PowerTracesExporterOptions, IStorageWriter>? CreateWriter);

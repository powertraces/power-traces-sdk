using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PowerTraces.Dashboard;
using PowerTraces.Dashboard.Query;
using PowerTraces.Storage;

namespace PowerTraces;

/// <summary>What <c>services.AddPowerTraces(...)</c> returns: the place every PowerTraces part is
/// added from. Each package adds its own methods to it — the database packages
/// <c>.AddSqlServer()</c>, <c>.AddPostgreSql()</c>, ...; this one <c>.AddExporter()</c>;
/// PowerTraces.Dashboard <c>.AddDashboard()</c>; PowerTraces.Collector <c>.AddCollector()</c> —
/// so only the parts you installed show up.</summary>
public sealed class PowerTracesBuilder
{
    internal PowerTracesBuilder(IServiceCollection services, IConfiguration? configuration, string sectionName)
    {
        Services = services;
        Configuration = configuration;
        SectionName = sectionName;
        Section = configuration?.GetSection(sectionName);
        Problems = PowerTracesProblems.For(services);
        State = PowerTracesBuilderState.GetOrAdd(services, Problems);
        State.ReadConfiguredStores(Section);
    }

    public IServiceCollection Services { get; }

    /// <summary>The configuration passed to <c>AddPowerTraces</c>, if any.</summary>
    public IConfiguration? Configuration { get; }

    /// <summary>The section PowerTraces' settings are read from (default <c>"PowerTraces"</c>).</summary>
    public string SectionName { get; }

    /// <summary>That section, or <see langword="null"/> without configuration. Each part reads its
    /// own child: <c>Stores</c>, <c>Exporter</c>, <c>Dashboard</c>, <c>Collector</c>.</summary>
    public IConfigurationSection? Section { get; }

    /// <summary>Where setup problems are reported instead of stopping the app (see
    /// <see cref="PowerTracesProblems"/>).</summary>
    public PowerTracesProblems Problems { get; }

    internal PowerTracesBuilderState State { get; }

    /// <summary>Makes <paramref name="provider"/>'s kind of database usable: registers every store
    /// of that kind listed under <c>Stores</c> in configuration. With
    /// <paramref name="useDefaultConnectionString"/> and no <c>Stores</c> section, it registers one
    /// store from <c>ConnectionString</c> (or <c>ConnectionStrings:PowerTraces</c>), for the common
    /// one-database setup. Database packages call this from their <c>AddXxx()</c>; a custom store
    /// can too.</summary>
    public PowerTracesBuilder UseStoreProvider(PowerTracesStoreProvider provider, bool useDefaultConnectionString = false)
    {
        State.UseProvider(this, provider, useDefaultConnectionString);
        return this;
    }

    /// <summary>Registers one store of <paramref name="provider"/>'s kind under
    /// <paramref name="name"/>, set up in code.</summary>
    public PowerTracesBuilder AddStore(PowerTracesStoreProvider provider, string name, string connectionString, Action<PowerTracesDashboardOptions>? configure = null)
    {
        State.UseProvider(this, provider, useDefaultConnectionString: false);
        var options = new PowerTracesDashboardOptions { Name = name, ConnectionString = connectionString };
        if (Section?["Schema"] is { Length: > 0 } schema)
        {
            options.Schema = schema;
        }

        configure?.Invoke(options);
        RegisterStore(provider, options);
        return this;
    }

    internal void RegisterStore(PowerTracesStoreProvider provider, PowerTracesDashboardOptions options)
    {
        if (provider.NormalizeConnectionString is { } normalize)
        {
            options.ConnectionString = normalize(options.ConnectionString);
        }

        Services.AddPowerTracesDashboardStore(provider.Provider, options, provider.CreateStore, provider.CreateWriter, provider.ParsesConnectionString);
    }
}

/// <summary>How a database package builds stores of its kind: what each <c>.AddXxx()</c> on
/// <see cref="PowerTracesBuilder"/> hands to <see cref="PowerTracesBuilder.UseStoreProvider"/>.</summary>
/// <param name="Provider">The kind of database.</param>
/// <param name="CreateStore">Builds the store the dashboard reads.</param>
/// <param name="CreateWriter">Builds the writer the exporter and the collector write with.</param>
/// <param name="NormalizeConnectionString">Turns a configured value into a connection string
/// (SQLite takes a plain file path).</param>
/// <param name="DefaultConnectionString">Used by the parameterless <c>.AddXxx()</c> when nothing is
/// configured (SQLite: a local file); <see langword="null"/> means a connection string is required.</param>
/// <param name="ParsesConnectionString">Whether the database's own driver can read a connection
/// string, checked at startup so a bad one is reported clearly instead of failing at the first
/// query.</param>
public sealed record PowerTracesStoreProvider(
    PowerTracesDatabaseProvider Provider,
    Func<PowerTracesDashboardOptions, IDashboardStore> CreateStore,
    Func<PowerTracesExporterOptions, IStorageWriter> CreateWriter,
    Func<string, string>? NormalizeConnectionString = null,
    string? DefaultConnectionString = null,
    Func<string, bool>? ParsesConnectionString = null);

/// <summary>A request path an app serves for PowerTraces itself (the dashboard, the collector),
/// as a regular expression. <c>.AddExporter()</c> leaves requests matching it out of the app's own
/// telemetry, so browsing the dashboard or receiving OTLP doesn't fill the trace list.</summary>
public sealed record PowerTracesOwnEndpoint(string PathPattern);

public static class PowerTracesServiceCollectionExtensions
{
    /// <summary>Starts setting up PowerTraces. Add the parts you use to what this returns:</summary>
    /// <example><code>
    /// builder.Services.AddPowerTraces(builder.Configuration)
    ///     .AddSqlServer()        // PowerTraces.MSSQL: the stores (from PowerTraces:Stores)
    ///     .AddExporter()         // this app's own traces and logs
    ///     .AddDashboard()        // PowerTraces.Dashboard
    ///     .AddCollector();       // PowerTraces.Collector
    /// ...
    /// app.MapPowerTraces();
    /// </code></example>
    /// <param name="services">The app's services.</param>
    /// <param name="configuration">Where settings are read from (usually <c>builder.Configuration</c>);
    /// <see langword="null"/> to set everything in code.</param>
    /// <param name="sectionName">The section holding PowerTraces' settings.</param>
    public static PowerTracesBuilder AddPowerTraces(
        this IServiceCollection services, IConfiguration? configuration = null,
        string sectionName = PowerTracesConfiguration.DefaultSectionName) =>
        new(services, configuration, sectionName);
}

/// <summary>What the builder has seen so far, shared by every <c>AddPowerTraces</c> call on one
/// service collection: the stores configured under <c>Stores</c>, and which have been registered.</summary>
internal sealed class PowerTracesBuilderState(PowerTracesProblems problems)
{
    private const string Part = "Stores";
    private readonly List<ConfiguredStore> _configured = [];
    private readonly HashSet<PowerTracesDatabaseProvider> _providers = [];
    private PowerTracesDatabaseProvider? _defaultConnectionStringUsedBy;
    private bool _readConfiguration;

    /// <summary>The settings of <c>.AddExporter()</c>; the last call's win, so calling it again
    /// never adds a second exporter.</summary>
    public PowerTracesExporterOptions? ExporterTemplate { get; set; }

    public static PowerTracesBuilderState GetOrAdd(IServiceCollection services, PowerTracesProblems problems)
    {
        if (services.FirstOrDefault(d => d.ServiceType == typeof(PowerTracesBuilderState))?.ImplementationInstance is PowerTracesBuilderState existing)
        {
            return existing;
        }

        var state = new PowerTracesBuilderState(problems);
        services.AddSingleton(state);
        return state;
    }

    public void ReadConfiguredStores(IConfigurationSection? section)
    {
        if (_readConfiguration || section is null)
        {
            return;
        }

        _readConfiguration = true;
        foreach (var store in section.GetSection("Stores").GetChildren())
        {
            var providerName = store["Provider"];
            if (string.IsNullOrWhiteSpace(providerName) || !TryParseProvider(providerName!, out var provider))
            {
                problems.Report(Part, PowerTracesProblemSeverity.Error,
                    $"Store \"{store.Key}\" is left out: its Provider must be one of {string.Join(", ", Enum.GetNames(typeof(PowerTracesDatabaseProvider)))} " +
                    $"(found \"{providerName}\").");
                continue;
            }

            _configured.Add(new ConfiguredStore(store.Key, provider, store));
        }
    }

    public void UseProvider(PowerTracesBuilder builder, PowerTracesStoreProvider provider, bool useDefaultConnectionString)
    {
        _providers.Add(provider.Provider);
        var section = builder.Section;

        foreach (var store in _configured.Where(s => s.Provider == provider.Provider && !s.Registered))
        {
            store.Registered = true;
            var options = new PowerTracesDashboardOptions { Name = store.Name };
            if (section?["Schema"] is { Length: > 0 } schema)
            {
                options.Schema = schema;
            }

            store.Section.Bind(options);
            options.Name = store.Name;
            if (string.IsNullOrWhiteSpace(options.ConnectionString))
            {
                options.ConnectionString = builder.Configuration?.GetConnectionString(store.Name) ?? "";
            }

            if (string.IsNullOrWhiteSpace(options.ConnectionString))
            {
                problems.Report(Part, PowerTracesProblemSeverity.Error,
                    $"Store \"{store.Name}\" is left out: it has no connection string. Set {builder.SectionName}:Stores:{store.Name}:ConnectionString " +
                    $"or ConnectionStrings:{store.Name} (appsettings, user secrets or an environment variable).");
                continue;
            }

            builder.RegisterStore(provider, options);
        }

        // The one-database shortcut: no Stores section, just a connection string.
        if (useDefaultConnectionString && _configured.Count == 0 && section?.GetSection("Stores").Exists() != true)
        {
            var connectionString = FirstSet(section?["ConnectionString"], builder.Configuration?.GetConnectionString(section?.Key ?? PowerTracesConfiguration.DefaultSectionName))
                ?? provider.DefaultConnectionString;
            if (connectionString is null)
            {
                return;
            }

            if (_defaultConnectionStringUsedBy is { } other && other != provider.Provider)
            {
                problems.Report(Part, PowerTracesProblemSeverity.Error,
                    $"Both {other} and {provider.Provider} were added without stores of their own, so {builder.SectionName}:ConnectionString is used for " +
                    $"{other} only. With more than one database, list each store under {builder.SectionName}:Stores with its Provider, or add them in " +
                    "code (e.g. .AddSqlServer(\"Main\", connectionString)).");
                return;
            }

            if (_defaultConnectionStringUsedBy is null)
            {
                _defaultConnectionStringUsedBy = provider.Provider;
                var options = new PowerTracesDashboardOptions { ConnectionString = connectionString };
                if (section?["Schema"] is { Length: > 0 } schema)
                {
                    options.Schema = schema;
                }

                builder.RegisterStore(provider, options);
            }
        }
    }

    /// <summary>Configured stores whose database was never added: reported, rather than a store
    /// that quietly isn't there.</summary>
    public void ReportStoresLeftOver()
    {
        foreach (var group in _configured.Where(s => !s.Registered).GroupBy(s => s.Provider))
        {
            problems.Report(Part, PowerTracesProblemSeverity.Error,
                $"{string.Join(", ", group.Select(s => $"\"{s.Name}\""))} {(group.Count() == 1 ? "is" : "are")} left out: {(group.Count() == 1 ? "it uses" : "they use")} " +
                $"{group.Key}, which wasn't added. Add .Add{group.Key}() to AddPowerTraces(...) (package {PackageName(group.Key)}).");
        }
    }

    private static bool TryParseProvider(string value, out PowerTracesDatabaseProvider provider)
    {
        var normalized = value.Trim().ToLowerInvariant() switch
        {
            "mssql" or "sql server" => nameof(PowerTracesDatabaseProvider.SqlServer),
            "postgres" or "postgresql" => nameof(PowerTracesDatabaseProvider.PostgreSql),
            "mongo" => nameof(PowerTracesDatabaseProvider.MongoDb),
            "mariadb" => nameof(PowerTracesDatabaseProvider.MySql),
            var other => other,
        };
        return Enum.TryParse(normalized, ignoreCase: true, out provider) && Enum.IsDefined(typeof(PowerTracesDatabaseProvider), provider);
    }

    private static string PackageName(PowerTracesDatabaseProvider provider) => provider switch
    {
        PowerTracesDatabaseProvider.SqlServer => "PowerTraces.MSSQL",
        PowerTracesDatabaseProvider.PostgreSql => "PowerTraces.PostgreSQL",
        PowerTracesDatabaseProvider.MongoDb => "PowerTraces.MongoDb",
        PowerTracesDatabaseProvider.MySql => "PowerTraces.MySQL",
        PowerTracesDatabaseProvider.Sqlite => "PowerTraces.Sqlite",
        PowerTracesDatabaseProvider.ClickHouse => "PowerTraces.ClickHouse",
        _ => "its PowerTraces package",
    };

    private static string? FirstSet(params string?[] values) => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));

    private sealed class ConfiguredStore(string name, PowerTracesDatabaseProvider provider, IConfigurationSection section)
    {
        public string Name { get; } = name;
        public PowerTracesDatabaseProvider Provider { get; } = provider;
        public IConfigurationSection Section { get; } = section;
        public bool Registered { get; set; }
    }
}

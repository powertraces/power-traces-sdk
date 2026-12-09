using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using PowerTraces.Dashboard;
using PowerTraces.Dashboard.Query;
using PowerTraces.Storage;

namespace PowerTraces;

/// <summary>What <c>services.AddPowerTraces()</c> returns: the place every PowerTraces part is
/// added from. Each package adds its own methods to it — the database packages
/// <c>.AddSqlServer()</c>, <c>.AddPostgreSql()</c>, ...; this one <c>.AddExporter()</c>;
/// PowerTraces.Dashboard <c>.AddDashboard()</c>; PowerTraces.Collector <c>.AddCollector()</c> —
/// so only the parts you installed show up.</summary>
/// <remarks>Settings are read when a part is first used, not while services are registered: from
/// the configuration given to <c>AddPowerTraces(configuration)</c>, or else from the app's own
/// <c>IConfiguration</c> in DI. Each part's settings class can also be changed with
/// <c>services.Configure&lt;T&gt;(...)</c>, and the callback of its <c>.AddXxx(o =&gt; ...)</c>
/// runs last.</remarks>
public sealed class PowerTracesBuilder
{
    internal PowerTracesBuilder(IServiceCollection services, IConfiguration? configuration, string sectionName)
    {
        Services = services;
        SectionName = sectionName;
        Problems = PowerTracesProblems.For(services);
        Settings = PowerTracesSettings.GetOrAdd(services, configuration, sectionName);
    }

    public IServiceCollection Services { get; }

    /// <summary>The section PowerTraces' settings are read from (default <c>"PowerTraces"</c>).</summary>
    public string SectionName { get; }

    /// <summary>Where setup problems are reported instead of stopping the app (see
    /// <see cref="PowerTracesProblems"/>).</summary>
    public PowerTracesProblems Problems { get; }

    internal PowerTracesSettings Settings { get; }

    /// <summary>The <see cref="SectionName"/> section, once services are built: from the
    /// configuration passed to <c>AddPowerTraces</c>, else from the app's <c>IConfiguration</c>;
    /// <see langword="null"/> when there's neither. For a custom part's settings.</summary>
    public IConfigurationSection? GetSection(IServiceProvider services) => Settings.GetSection(services);

    /// <summary>A part's settings, read the way every PowerTraces part reads its own: the
    /// <c>{SectionName}:{key}</c> section, then <c>services.Configure&lt;T&gt;</c>, then
    /// <paramref name="configure"/>. <paramref name="before"/> runs first, for defaults or a
    /// section bound some other way. For a custom part, called once services are built.</summary>
    public T GetOptions<T>(IServiceProvider services, string key, Action<T>? configure = null, Action<T>? before = null)
        where T : class, new() =>
        PowerTracesSettings.Build(services, GetSection(services)?.GetSection(key), Microsoft.Extensions.Options.Options.DefaultName, configure, before);

    /// <summary>Sets the shared settings (<see cref="PowerTracesOptions"/>) in code, after the
    /// configuration's.</summary>
    public PowerTracesBuilder Configure(Action<PowerTracesOptions> configure)
    {
        Services.Configure(configure);
        return this;
    }

    /// <summary>Makes <paramref name="provider"/>'s kind of database usable: every database listed
    /// under <c>PowerTraces:&lt;kind&gt;</c> (e.g. <c>PowerTraces:SqlServer</c>) is added, by the
    /// name it's listed under. Without that section, and when it's the only kind added,
    /// <c>ConnectionStrings:PowerTraces</c> is used. Database packages call this from their
    /// <c>AddXxx()</c>; a custom store can too.</summary>
    public PowerTracesBuilder UseStoreProvider(PowerTracesStoreProvider provider)
    {
        Settings.Claim(provider);
        return this;
    }

    /// <summary>Adds one database of <paramref name="provider"/>'s kind under
    /// <paramref name="name"/>, set up in code.</summary>
    public PowerTracesBuilder AddStore(PowerTracesStoreProvider provider, string name, string connectionString, Action<PowerTracesDashboardOptions>? configure = null)
    {
        Services.AddSingleton(new PowerTracesCodeStore(name, provider, connectionString, configure));
        return this;
    }
}

/// <summary>How a database package builds stores of its kind: what each <c>.AddXxx()</c> on
/// <see cref="PowerTracesBuilder"/> hands to <see cref="PowerTracesBuilder.UseStoreProvider"/>.</summary>
/// <param name="Provider">The kind of database. Its name is also the configuration section its
/// databases are listed in (<c>PowerTraces:SqlServer</c>, <c>PowerTraces:ClickHouse</c>, ...).</param>
/// <param name="CreateStore">Builds the store the dashboard reads.</param>
/// <param name="CreateWriter">Builds the writer the exporter and the collector write with.</param>
/// <param name="NormalizeConnectionString">Turns a configured value into a connection string
/// (SQLite takes a plain file path).</param>
/// <param name="DefaultConnectionString">Used when nothing is configured (SQLite: a local file);
/// <see langword="null"/> means a connection string is required.</param>
/// <param name="ParsesConnectionString">Whether the database's own driver can read a connection
/// string, checked so a bad one is reported clearly instead of failing at the first query.</param>
public sealed record PowerTracesStoreProvider(
    PowerTracesDatabaseProvider Provider,
    Func<PowerTracesDashboardOptions, IDashboardStore> CreateStore,
    Func<PowerTracesExporterOptions, IStorageWriter> CreateWriter,
    Func<string, string>? NormalizeConnectionString = null,
    string? DefaultConnectionString = null,
    Func<string, bool>? ParsesConnectionString = null)
{
    /// <summary>The configuration section this kind's databases are listed in, under
    /// <c>PowerTraces</c>.</summary>
    public string SectionName => Provider.ToString();
}

/// <summary>A request path an app serves for PowerTraces itself (the dashboard, the collector),
/// as a regular expression. <c>.AddExporter()</c> leaves requests matching it out of the app's own
/// telemetry, so browsing the dashboard or receiving OTLP doesn't fill the trace list.</summary>
public sealed record PowerTracesOwnEndpoint(string PathPattern)
{
    /// <summary>Matches no path: for a part served at the site root, which can't be told apart
    /// from the app's own requests by path.</summary>
    public const string Nothing = "(?!)";
}

public static class PowerTracesServiceCollectionExtensions
{
    /// <summary>Starts setting up PowerTraces. Add the parts you use to what this returns:</summary>
    /// <example><code>
    /// builder.Services.AddPowerTraces()
    ///     .AddSqlServer()        // PowerTraces.MSSQL: the databases under PowerTraces:SqlServer
    ///     .AddExporter()         // this app's own traces and logs
    ///     .AddDashboard()        // PowerTraces.Dashboard
    ///     .AddCollector();       // PowerTraces.Collector
    /// ...
    /// app.MapPowerTraces();
    /// </code></example>
    /// <param name="services">The app's services.</param>
    /// <param name="configuration">Where settings are read from. Leave it out to use the app's own
    /// <c>IConfiguration</c> (appsettings.json, environment variables, user secrets, ...).</param>
    /// <param name="sectionName">The section holding PowerTraces' settings.</param>
    public static PowerTracesBuilder AddPowerTraces(
        this IServiceCollection services, IConfiguration? configuration = null,
        string sectionName = PowerTracesConfiguration.DefaultSectionName) =>
        new(services, configuration, sectionName);
}

/// <summary>A database added in code (<c>.AddSqlServer("Main", connectionString)</c>, or a
/// provider's <c>AddPowerTracesXxxDashboard(connectionString)</c>).</summary>
/// <param name="Finished">Settings handed over complete by the older registration methods: the
/// shared <c>Schema</c> and <c>services.Configure</c> don't apply to them.</param>
internal sealed record PowerTracesCodeStore(
    string Name, PowerTracesStoreProvider Provider, string ConnectionString,
    Action<PowerTracesDashboardOptions>? Configure, PowerTracesDashboardOptions? Finished = null)
{
    /// <summary>False for an older registration without a writer: the dashboard can read it, but
    /// the collector and the exporter can't write to it.</summary>
    public bool CanWrite { get; init; } = true;
}

/// <summary>Where PowerTraces' settings come from, and which kinds of database were added: one per
/// service collection, shared by every <c>AddPowerTraces</c> call on it.</summary>
internal sealed class PowerTracesSettings
{
    private readonly List<PowerTracesStoreProvider> _providers = [];

    private PowerTracesSettings(string sectionName) => SectionName = sectionName;

    /// <summary>The configuration given to <c>AddPowerTraces</c>, if any.</summary>
    public IConfiguration? Configuration { get; private set; }

    public string SectionName { get; private set; }

    /// <summary>The kinds of database added (<c>.AddSqlServer()</c>, ...), in the order added.</summary>
    public IReadOnlyList<PowerTracesStoreProvider> Providers => _providers;

    public static PowerTracesSettings GetOrAdd(IServiceCollection services, IConfiguration? configuration, string sectionName)
    {
        if (services.FirstOrDefault(d => d.ServiceType == typeof(PowerTracesSettings))?.ImplementationInstance is not PowerTracesSettings settings)
        {
            settings = new PowerTracesSettings(sectionName);
            services.AddSingleton(settings);
            services.TryAddSingleton<PowerTracesStoreCatalog>();
            services.TryAddSingleton(sp => Build<PowerTracesOptions>(sp, settings.GetSection(sp), Options.DefaultName, code: null));
        }

        // A later call with configuration (or another section) wins: an integration may call
        // AddPowerTraces() first and the app again with its own settings.
        if (configuration is not null)
        {
            settings.Configuration = configuration;
            settings.SectionName = sectionName;
        }

        return settings;
    }

    public IConfiguration? ConfigurationFrom(IServiceProvider services) => Configuration ?? services.GetService<IConfiguration>();

    public IConfigurationSection? GetSection(IServiceProvider services) => ConfigurationFrom(services)?.GetSection(SectionName);

    public void Claim(PowerTracesStoreProvider provider)
    {
        if (!_providers.Any(p => p.Provider == provider.Provider))
        {
            _providers.Add(provider);
        }
    }

    /// <summary>A part's settings: <paramref name="before"/>, then <paramref name="section"/>,
    /// then <c>services.Configure&lt;T&gt;</c> (by <paramref name="name"/>), then
    /// <paramref name="code"/> — so code set close to the part wins over configuration.</summary>
    public static T Build<T>(IServiceProvider services, IConfigurationSection? section, string name, Action<T>? code, Action<T>? before = null)
        where T : class, new()
    {
        var options = new T();
        before?.Invoke(options);
        if (section is not null && section.Value is null)
        {
            section.Bind(options);
        }

        foreach (var setup in services.GetServices<IConfigureOptions<T>>())
        {
            if (setup is IConfigureNamedOptions<T> named)
            {
                named.Configure(name, options);
            }
            else if (name == Options.DefaultName)
            {
                setup.Configure(options);
            }
        }

        foreach (var post in services.GetServices<IPostConfigureOptions<T>>())
        {
            post.PostConfigure(name, options);
        }

        code?.Invoke(options);
        return options;
    }
}

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PowerTraces.Dashboard.Query;
using PowerTraces.Storage;

namespace PowerTraces.Dashboard;

/// <summary>Every database the app uses, found the first time something asks: those listed under
/// each added kind's section (<c>PowerTraces:SqlServer</c>, <c>PowerTraces:ClickHouse</c>, ...),
/// then those added in code. What the dashboard, the collector and the exporter all work from
/// (through <see cref="PowerTracesDashboardSources"/>). A database that can't be used is left out
/// and the reason reported (see <see cref="PowerTracesProblems"/>); nothing here stops the app.</summary>
internal sealed class PowerTracesStoreCatalog(IServiceProvider services) : IDisposable, IAsyncDisposable
{
    private const string Part = "Databases";
    private const string SettingsKey = "ConnectionString";

    private readonly object _gate = new();
    private IReadOnlyList<Entry>? _entries;

    public IReadOnlyList<Entry> Entries
    {
        get
        {
            if (_entries is { } entries)
            {
                return entries;
            }

            lock (_gate)
            {
                return _entries ??= Build();
            }
        }
    }

    public Entry? Find(string name) =>
        Entries.FirstOrDefault(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase));

    private List<Entry> Build()
    {
        var problems = PowerTracesProblems.For(services);
        var settings = services.GetRequiredService<PowerTracesSettings>();
        var configuration = settings.ConfigurationFrom(services);
        var root = configuration?.GetSection(settings.SectionName);
        var shared = services.GetRequiredService<PowerTracesOptions>();
        var entries = new List<Entry>();

        void Add(string name, PowerTracesStoreProvider provider, string where, Func<PowerTracesDashboardOptions> build, bool canWrite = true)
        {
            var taken = entries.FirstOrDefault(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase));
            if (taken is not null)
            {
                problems.Report(Part, PowerTracesProblemSeverity.Error,
                    $"Two databases are named \"{name}\" ({taken.Provider.Provider} and {provider.Provider}); only the first is used. " +
                    "Names are what the dashboard shows, so each needs its own.");
                return;
            }

            PowerTracesDashboardOptions options;
            try
            {
                options = build();
            }
            catch (InvalidOperationException ex)
            {
                // A value configuration can't turn into its setting, e.g. text for a number.
                problems.Report(Part, PowerTracesProblemSeverity.Error, $"Database \"{name}\" is left out: {where} has a value that isn't valid ({ex.Message}).");
                return;
            }

            options.Name = name;
            if (provider.NormalizeConnectionString is { } normalize && !string.IsNullOrWhiteSpace(options.ConnectionString))
            {
                options.ConnectionString = normalize(options.ConnectionString);
            }

            if (string.IsNullOrWhiteSpace(options.ConnectionString))
            {
                problems.Report(Part, PowerTracesProblemSeverity.Error,
                    $"Database \"{name}\" is left out: it has no connection string. Set {where} (appsettings, user secrets or an environment variable).");
                return;
            }

            var badShape = PowerTracesConnectionStrings.Check(provider.Provider, options.ConnectionString)
                ?? (provider.ParsesConnectionString is { } parses && !parses(options.ConnectionString) ? PowerTracesConnectionStrings.DriverRejected(provider.Provider) : null);
            if (badShape is not null)
            {
                problems.Report(Part, PowerTracesProblemSeverity.Error, $"Database \"{name}\" is left out: {badShape}");
                return;
            }

            try
            {
                options.Validate();
            }
            catch (InvalidOperationException ex)
            {
                problems.Report(Part, PowerTracesProblemSeverity.Error, $"Database \"{name}\" is left out: {ex.Message}");
                return;
            }

            entries.Add(new Entry(name, provider, options, canWrite));
        }

        // The shared Schema, then the database's own settings, then services.Configure by name,
        // then code given with the database.
        PowerTracesDashboardOptions MakeOptions(string name, string? connectionString, IConfigurationSection? section, Action<PowerTracesDashboardOptions>? code) =>
            PowerTracesSettings.Build(services, section, name, code, before: o =>
            {
                if (!string.IsNullOrWhiteSpace(shared.Schema))
                {
                    o.Schema = shared.Schema!;
                }

                o.ConnectionString = connectionString ?? "";
            });

        var path = settings.SectionName;
        foreach (var provider in settings.Providers)
        {
            var section = root?.GetSection(provider.SectionName);
            var defaultName = PowerTracesDashboardSources.DefaultName(provider.Provider);
            if (section is not null && section.Value is { } single)
            {
                // "ClickHouse": "Host=..." — one database, named after its kind.
                Add(defaultName, provider, $"{path}:{provider.SectionName}", () => MakeOptions(defaultName, single, null, null));
            }
            else if (section is not null && section.Exists() && section[SettingsKey] is not null)
            {
                // "ClickHouse": { "ConnectionString": "...", "MaxConcurrentQueries": 4 } — one database with settings.
                Add(defaultName, provider, $"{path}:{provider.SectionName}:{SettingsKey}", () => MakeOptions(defaultName, null, section, null));
            }
            else if (section is not null && section.Exists())
            {
                // "ClickHouse": { "Main": "...", "Analytics": { "ConnectionString": "...", ... } }
                foreach (var database in section.GetChildren())
                {
                    var name = database.Key;
                    Add(name, provider, $"{path}:{provider.SectionName}:{name}{(database.Value is null ? ":" + SettingsKey : "")}",
                        () => MakeOptions(name, database.Value, database.Value is null ? database : null, null));
                }
            }
            else if (settings.Providers.Count == 1 && configuration?.GetConnectionString(path) is { Length: > 0 } fallback)
            {
                Add(defaultName, provider, $"ConnectionStrings:{path}", () => MakeOptions(defaultName, fallback, null, null));
            }
            else if (provider.DefaultConnectionString is { } local)
            {
                Add(defaultName, provider, $"{path}:{provider.SectionName}", () => MakeOptions(defaultName, local, null, null));
            }
            else if (!services.GetServices<PowerTracesCodeStore>().Any(s => s.Provider.Provider == provider.Provider))
            {
                problems.Report(Part, PowerTracesProblemSeverity.Error,
                    $".Add{provider.Provider}() was added, but {path}:{provider.SectionName} isn't set, so there's no {provider.Provider} database. " +
                    $"Set it to a connection string (\"{provider.SectionName}\": \"...\"), or list several by name " +
                    $"(\"{provider.SectionName}\": {{ \"Main\": \"...\" }}).");
            }
        }

        // A kind of database listed in configuration whose package wasn't added.
        foreach (var kind in Enum.GetValues(typeof(PowerTracesDatabaseProvider)).Cast<PowerTracesDatabaseProvider>())
        {
            if (!settings.Providers.Any(p => p.Provider == kind) && root?.GetSection(kind.ToString()).Exists() == true)
            {
                problems.Report(Part, PowerTracesProblemSeverity.Error,
                    $"{path}:{kind} lists databases, but .Add{kind}() wasn't added, so they're left out. " +
                    $"Add .Add{kind}() to AddPowerTraces() (package {PackageName(kind)}).");
            }
        }

        foreach (var code in services.GetServices<PowerTracesCodeStore>())
        {
            var name = code.Name.Trim();
            Add(name, code.Provider, $"the connection string given to .Add{code.Provider.Provider}(\"{name}\", ...)",
                () => code.Finished ?? MakeOptions(name, code.ConnectionString, null, code.Configure), code.CanWrite);
        }

        return entries;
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

    public void Dispose()
    {
        foreach (var value in Created())
        {
            (value as IDisposable)?.Dispose();
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var value in Created())
        {
            switch (value)
            {
                case IAsyncDisposable asyncDisposable:
                    await asyncDisposable.DisposeAsync().ConfigureAwait(false);
                    break;
                case IDisposable disposable:
                    disposable.Dispose();
                    break;
            }
        }
    }

    private IEnumerable<object> Created() =>
        (_entries ?? []).SelectMany(e => new object?[]
        {
            e.StoreCreated ? e.Store : null,
            e.WriterCreated ? e.Writer : null,
        }).OfType<object>().Distinct();

    /// <summary>One database: its name, kind and settings; the store and writer are made the first
    /// time they're asked for.</summary>
    internal sealed class Entry(string name, PowerTracesStoreProvider provider, PowerTracesDashboardOptions options, bool canWrite)
    {
        private readonly Lazy<IDashboardStore> _store = new(() => provider.CreateStore(options));
        private readonly Lazy<IStorageWriter> _writer = new(() => provider.CreateWriter(new PowerTracesExporterOptions
        {
            ConnectionString = options.ConnectionString,
            Schema = options.Schema,
        }));

        public string Name { get; } = name;

        public PowerTracesStoreProvider Provider { get; } = provider;

        public PowerTracesDashboardOptions Options { get; } = options;

        /// <summary>Whether the collector and the exporter can write here.</summary>
        public bool CanWrite { get; } = canWrite;

        public PowerTracesDashboardSource Source => new(Name, Provider.Provider);

        public IDashboardStore Store => _store.Value;

        public IStorageWriter Writer => _writer.Value;

        public bool StoreCreated => _store.IsValueCreated;

        public bool WriterCreated => _writer.IsValueCreated;
    }
}

using System.Data.Common;
using PowerTraces.Dashboard;

namespace PowerTraces;

/// <summary>Checks that a connection string has the right shape for its database before anything
/// connects, and says in plain words what's wrong — the database drivers' own messages ("Format of
/// the initialization string does not conform to specification starting at index 0") don't. The
/// messages never repeat the connection string, which may hold a password.</summary>
public static class PowerTracesConnectionStrings
{
    /// <summary>What's wrong with <paramref name="connectionString"/> for
    /// <paramref name="provider"/>, or <see langword="null"/> when its shape is fine (whether the
    /// database can be reached is another matter). With no provider, only the general key=value
    /// shape is checked.</summary>
    public static string? Check(PowerTracesDatabaseProvider? provider, string? connectionString)
    {
        var value = connectionString?.Trim() ?? "";
        if (value.Length == 0)
        {
            return "the connection string is empty.";
        }

        switch (provider)
        {
            case PowerTracesDatabaseProvider.Sqlite:
                return null;   // a file path or a connection string: both work

            case PowerTracesDatabaseProvider.MongoDb:
                return value.StartsWith("mongodb://", StringComparison.OrdinalIgnoreCase) || value.StartsWith("mongodb+srv://", StringComparison.OrdinalIgnoreCase)
                    ? null
                    : $"the connection string isn't a MongoDB connection string: it should start with mongodb:// or mongodb+srv://, e.g. {Example(provider)}. {Looks(value, provider)}".TrimEnd();
        }

        if (value[0] is '"' or '\'')
        {
            return "the connection string is wrapped in quotes. Remove them: values in appsettings.json, environment variables and launchSettings.json don't need them.";
        }

        if (!value.Contains('='))
        {
            return $"the connection string isn't a {Name(provider)} connection string (it should look like {Example(provider)}). {Looks(value, provider)}".TrimEnd();
        }

        try
        {
            _ = new DbConnectionStringBuilder { ConnectionString = value };
            return null;
        }
        catch (ArgumentException)
        {
            return $"the connection string isn't in key=value; form ({Example(provider)}). A value that contains ; or = (often a password) must be quoted: Password='a;b'.";
        }
    }

    /// <summary>What to say when the database's own driver can't read a connection string that has
    /// the right general shape. Usually an unquoted ; or = inside a value.</summary>
    public static string DriverRejected(PowerTracesDatabaseProvider? provider) =>
        $"{(provider is null ? "The database driver" : Name(provider))} can't read the connection string. Usually a value (often the password) " +
        "contains ; or = and needs quotes: Password='a;b'." +
        (provider is null ? " Also check the setting names." : $" Also check the setting names, e.g. {Example(provider)}.");

    /// <summary>The reason to show for <paramref name="exception"/>: a driver's connection-string
    /// errors can quote parts of the string, password included ("Keyword not supported:
    /// 'b;trusted_connection'"), so those are replaced by a plain explanation; anything else is
    /// shown as it is.</summary>
    public static string SafeReason(Exception exception, PowerTracesDatabaseProvider? provider = null, string? connectionString = null)
    {
        var aboutConnectionString = exception is ArgumentException or KeyNotFoundException or FormatException
            || exception.GetType().Name.Contains("Configuration", StringComparison.Ordinal);   // MongoDB's MongoConfigurationException
        if (!aboutConnectionString)
        {
            return exception.Message;
        }

        return (connectionString is null ? null : Check(provider, connectionString)) ?? DriverRejected(provider);
    }

    /// <summary>A guess at what was put there instead, from its shape.</summary>
    private static string Looks(string value, PowerTracesDatabaseProvider? provider)
    {
        if (value.Contains("://"))
        {
            return provider == PowerTracesDatabaseProvider.MongoDb ? "" : "It looks like a URL, which this database doesn't take.";
        }

        if (value[0] is '<' or '[' or '{' || value.Contains("#{") || value.Contains("${") || value.Contains("{{"))
        {
            return "It looks like a placeholder that was never replaced: put the real value in user secrets, an environment variable or a key vault.";
        }

        if (value.EndsWith(".db", StringComparison.OrdinalIgnoreCase) || value.EndsWith(".sqlite", StringComparison.OrdinalIgnoreCase) ||
            value.EndsWith(".sqlite3", StringComparison.OrdinalIgnoreCase) || value.Contains('/') || value.Contains('\\'))
        {
            return "It looks like a file path: if this store is SQLite, set its Provider to Sqlite.";
        }

        return "It looks like a name. If it's the name of an entry in ConnectionStrings, give the value itself — or, for a store under " +
            "PowerTraces:Stores, leave its ConnectionString empty and name the store the same as the ConnectionStrings entry.";
    }

    private static string Name(PowerTracesDatabaseProvider? provider) => provider is { } p ? PowerTracesDashboardSources.DefaultName(p) : "database";

    private static string Example(PowerTracesDatabaseProvider? provider) => provider switch
    {
        PowerTracesDatabaseProvider.SqlServer => "Server=host;Database=db;User Id=user;Password=...;TrustServerCertificate=True",
        PowerTracesDatabaseProvider.PostgreSql => "Host=host;Database=db;Username=user;Password=...",
        PowerTracesDatabaseProvider.MySql => "Server=host;Database=db;User=user;Password=...",
        PowerTracesDatabaseProvider.MongoDb => "mongodb://user:password@host:27017/db",
        PowerTracesDatabaseProvider.ClickHouse => "Host=host;Port=8123;Username=user;Password=...",
        _ => "Key=value;Key=value;...",
    };
}

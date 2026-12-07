using System.Text;
using PowerTraces.Dashboard.Query;

namespace PowerTraces.Dashboard.Internal;

/// <summary>One store a dashboard mount shows, with the URL-safe slug its API answers under
/// (<c>/api/src/{slug}/...</c>) and the page's address carries (<c>/s/{slug}/...</c>).</summary>
internal sealed record DashboardDataSource(string Name, string Slug, PowerTracesDatabaseProvider? Provider, IDashboardStore Store)
{
    public static List<DashboardDataSource> Create(IEnumerable<(string Name, PowerTracesDatabaseProvider? Provider, IDashboardStore Store)> sources)
    {
        var used = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<DashboardDataSource>();
        foreach (var (name, provider, store) in sources)
        {
            var baseSlug = Slugify(name);
            var slug = baseSlug;
            for (var i = 2; !used.Add(slug); i++)
            {
                slug = $"{baseSlug}-{i}";
            }

            result.Add(new DashboardDataSource(name, slug, provider, store));
        }

        return result;
    }

    /// <summary>"SQL Server" → "sql-server", "Prod (EU)" → "prod-eu".</summary>
    private static string Slugify(string name)
    {
        var builder = new StringBuilder(name.Length);
        foreach (var c in name.ToLowerInvariant())
        {
            if (c is (>= 'a' and <= 'z') or (>= '0' and <= '9'))
            {
                builder.Append(c);
            }
            else if (builder.Length > 0 && builder[^1] != '-')
            {
                builder.Append('-');
            }
        }

        var slug = builder.ToString().Trim('-');
        return slug.Length == 0 ? "source" : slug;
    }
}

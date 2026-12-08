using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using PowerTraces.Dashboard.Query;

namespace PowerTraces.Dashboard.Accounts;

/// <summary>A dashboard user added from the dashboard (not an admin from configuration).</summary>
public sealed record DashboardUserDto(string Username, DateTime CreatedAt, string? CreatedBy);

/// <summary>What the telemetry a key may send is: the collector receives traces and logs.</summary>
public static class ApiKeySignals
{
    public const string Traces = "traces";
    public const string Logs = "logs";

    /// <summary>Every signal the collector receives.</summary>
    public static readonly IReadOnlyList<string> All = [Traces, Logs];
}

/// <summary>How a key may be used, as an admin sets it on the dashboard.</summary>
/// <param name="Frontend">A key for a web app's frontend, which anyone can read out of the page:
/// it must be limited to sites (<paramref name="Hosts"/>) and to signals
/// (<paramref name="Signals"/>, traces when none are given), and it gets a rate limit
/// (<see cref="PowerTracesAccounts.DefaultFrontendRequestsPerMinute"/> when none is given). A key
/// that isn't for a frontend is for servers: any site, every signal.</param>
/// <param name="Hosts">The sites a frontend key is accepted from (see <see cref="ApiKeyHosts"/>).</param>
/// <param name="Signals">What a frontend key may send: <see cref="ApiKeySignals.Traces"/>,
/// <see cref="ApiKeySignals.Logs"/>.</param>
/// <param name="RequestsPerMinute">The most requests the collector accepts with the key in a
/// minute, counted in memory on each server; null: no limit (servers' keys only).</param>
public sealed record ApiKeySettings(bool Frontend = false, IReadOnlyList<string>? Hosts = null, IReadOnlyList<string>? Signals = null, int? RequestsPerMinute = null);

/// <summary>A collector API key, without the key itself: only its first characters are kept in
/// readable form, to tell keys apart. For a frontend key, <see cref="Hosts"/> are the sites it's
/// accepted from and <see cref="Signals"/> what it may send; a server key has no sites and may
/// send everything (<see cref="Signals"/> lists every signal).</summary>
public sealed record ApiKeyDto(Guid Id, string Name, string Prefix, DateTime CreatedAt, string? CreatedBy,
    bool Frontend, IReadOnlyList<string> Hosts, IReadOnlyList<string> Signals, int? RequestsPerMinute);

/// <summary>A key the collector found, and how it may be used (see <see cref="ApiKeySettings"/>).</summary>
public sealed record ApiKeyMatch(Guid Id, string Name, bool Frontend, IReadOnlyList<string> Hosts, IReadOnlyList<string> Signals, int? RequestsPerMinute)
{
    /// <summary>Whether the key may send <paramref name="signal"/> (an <see cref="ApiKeySignals"/> value).</summary>
    public bool AllowsSignal(string signal) => Signals.Contains(signal, StringComparer.Ordinal);
}

/// <summary>The keys admins added, indexed by hash: a snapshot the collector looks a key up in
/// without reading the database.</summary>
public sealed class ApiKeyIndex
{
    private readonly Dictionary<string, ApiKeyMatch> _byHash;

    internal ApiKeyIndex(Dictionary<string, ApiKeyMatch> byHash) => _byHash = byHash;

    public static readonly ApiKeyIndex Empty = new(new Dictionary<string, ApiKeyMatch>(StringComparer.Ordinal));

    public int Count => _byHash.Count;

    /// <summary>Every key, for checking a browser's site before it sends (CORS).</summary>
    public IEnumerable<ApiKeyMatch> Keys => _byHash.Values;

    /// <summary>The key whose SHA-256 hash is <paramref name="hash"/>, if any. Looked up by hash, not
    /// compared byte by byte: the lookup's timing could only reveal a hash, never the key.</summary>
    public ApiKeyMatch? Find(byte[] hash) => _byHash.TryGetValue(Convert.ToBase64String(hash), out var match) ? match : null;
}

/// <summary>A key just created: <see cref="Secret"/> is shown this once and never stored.</summary>
public sealed record CreatedApiKeyDto(ApiKeyDto Key, string Secret);

/// <summary>Why an account change was refused, in words to show the admin.</summary>
public sealed class AccountException(string message) : Exception(message);

/// <summary>The dashboard users and collector API keys kept in a store's Settings table (through
/// <see cref="IDashboardSettingsStore"/>, which every built-in provider has), so admins manage them
/// from the dashboard instead of configuration.
///
/// Passwords are stored as PBKDF2-SHA256 hashes with a random salt; API keys, which are long
/// random strings, as SHA-256 hashes. Neither is ever stored or returned in readable form.
///
/// Both lists are cached for <see cref="CacheFor"/>, so a sign-in or a collector request doesn't
/// read the database each time. A change made in this process takes effect at once; one made by
/// another process sharing the database, within <see cref="CacheFor"/>. One instance per store, so
/// the dashboard and the collector in one app share the cache.</summary>
public sealed class PowerTracesAccounts
{
    public const string UsersKey = "accounts.users";
    public const string ApiKeysKey = "accounts.api-keys";
    public const int MinPasswordLength = 8;
    public const int MaxUsernameLength = 64;
    public const int MaxKeyNameLength = 100;
    public const string KeyPrefix = "ptk_";
    public const int MaxHostsPerKey = 20;
    public const int DefaultFrontendRequestsPerMinute = 60;
    public const int MaxRequestsPerMinute = 1_000_000;

    public static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(30);

    private const int Iterations = 100_000;
    private const int SaltBytes = 16;
    private const int HashBytes = 32;

    private static readonly ConditionalWeakTable<IDashboardSettingsStore, PowerTracesAccounts> Instances = new();
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly IDashboardSettingsStore _settings;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private Cached<List<UserRecord>>? _users;
    private Cached<List<KeyRecord>>? _keys;
    private BuiltIndex? _keyIndex;

    private PowerTracesAccounts(IDashboardSettingsStore settings) => _settings = settings;

    /// <summary>The accounts kept in the store named <paramref name="storeName"/>, or in the first of
    /// <paramref name="stores"/> when no name is given; null, with the reason in
    /// <paramref name="problem"/>, when there's no such store or it has no Settings table.
    /// <paramref name="pickedStore"/> is the name of the store picked, when there is one.</summary>
    public static PowerTracesAccounts? Pick(IEnumerable<(string Name, IDashboardStore Store)> stores, string? storeName, out string? problem, out string? pickedStore)
    {
        pickedStore = null;
        var list = stores.ToList();
        var picked = string.IsNullOrWhiteSpace(storeName)
            ? list.Select(s => ((string Name, IDashboardStore Store)?)s).FirstOrDefault()
            : list.Where(s => string.Equals(s.Name, storeName!.Trim(), StringComparison.OrdinalIgnoreCase)).Select(s => ((string Name, IDashboardStore Store)?)s).FirstOrDefault();
        if (picked is not { } found)
        {
            problem = string.IsNullOrWhiteSpace(storeName)
                ? "No store is registered to keep dashboard users and API keys in."
                : $"There's no store named \"{storeName!.Trim()}\" to keep dashboard users and API keys in.";
            return null;
        }

        problem = null;
        pickedStore = found.Name;
        var accounts = For(found.Store);
        if (accounts is null)
        {
            problem = $"Store \"{found.Name}\" can't keep dashboard users and API keys: it has no Settings table (IDashboardSettingsStore).";
        }

        return accounts;
    }

    /// <summary>The accounts kept in <paramref name="store"/>; null when it has no Settings table.</summary>
    public static PowerTracesAccounts? For(IDashboardStore store) =>
        store is IDashboardSettingsStore settings ? Instances.GetValue(settings, static s => new PowerTracesAccounts(s)) : null;

    // ------------------------------------------------------------------ users

    public async Task<IReadOnlyList<DashboardUserDto>> ListUsersAsync(CancellationToken ct) =>
        (await UsersAsync(fresh: true, ct).ConfigureAwait(false))
            .OrderBy(u => u.Username, StringComparer.OrdinalIgnoreCase)
            .Select(u => new DashboardUserDto(u.Username, u.CreatedAt, u.CreatedBy))
            .ToList();

    /// <summary>The user's security stamp when <paramref name="password"/> is theirs, else null.
    /// Costs the same whether or not the user exists.</summary>
    public async Task<string?> CheckPasswordAsync(string username, string password, CancellationToken ct)
    {
        var user = (await UsersAsync(fresh: false, ct).ConfigureAwait(false)).FirstOrDefault(u => u.Username == username);
        var matches = Verify(password, user?.PasswordHash ?? UnknownUserHash);
        return user is not null && matches ? user.Stamp : null;
    }

    /// <summary>The user's current security stamp (null when there's no such user): a sign-in is
    /// only good while its stamp still matches, so deleting a user or setting their password ends
    /// their sessions.</summary>
    public async Task<string?> StampOfAsync(string username, CancellationToken ct) =>
        (await UsersAsync(fresh: false, ct).ConfigureAwait(false)).FirstOrDefault(u => u.Username == username)?.Stamp;

    public Task AddUserAsync(string username, string password, string? createdBy, IReadOnlyCollection<string> reservedNames, CancellationToken ct)
    {
        username = (username ?? "").Trim();
        if (username.Length == 0 || username.Length > MaxUsernameLength || username.Any(char.IsControl))
        {
            throw new AccountException($"A user name needs 1 to {MaxUsernameLength} characters.");
        }

        CheckPassword(password);
        if (reservedNames.Contains(username, StringComparer.OrdinalIgnoreCase))
        {
            throw new AccountException($"\"{username}\" is an admin account from the app's settings.");
        }

        return ChangeUsersAsync(users =>
        {
            if (users.Any(u => string.Equals(u.Username, username, StringComparison.OrdinalIgnoreCase)))
            {
                throw new AccountException($"There's already a user named \"{username}\".");
            }

            users.Add(new UserRecord(username, HashPassword(password), NewStamp(), DateTime.UtcNow, createdBy));
        }, ct);
    }

    public Task SetPasswordAsync(string username, string password, CancellationToken ct)
    {
        CheckPassword(password);
        return ChangeUsersAsync(users =>
        {
            var index = users.FindIndex(u => u.Username == username);
            if (index < 0)
            {
                throw new AccountException($"There's no user named \"{username}\".");
            }

            users[index] = users[index] with { PasswordHash = HashPassword(password), Stamp = NewStamp() };
        }, ct);
    }

    public Task DeleteUserAsync(string username, CancellationToken ct) =>
        ChangeUsersAsync(users =>
        {
            if (users.RemoveAll(u => u.Username == username) == 0)
            {
                throw new AccountException($"There's no user named \"{username}\".");
            }
        }, ct);

    private static void CheckPassword(string? password)
    {
        if (string.IsNullOrEmpty(password) || password.Length < MinPasswordLength)
        {
            throw new AccountException($"A password needs at least {MinPasswordLength} characters.");
        }
    }

    // ------------------------------------------------------------------ API keys

    public async Task<IReadOnlyList<ApiKeyDto>> ListApiKeysAsync(CancellationToken ct) =>
        (await KeysAsync(fresh: true, ct).ConfigureAwait(false))
            .OrderByDescending(k => k.CreatedAt)
            .Select(k => k.ToDto())
            .ToList();

    /// <summary>A new random key: 32 bytes, URL-safe, with a recognizable prefix.</summary>
    public Task<CreatedApiKeyDto> CreateApiKeyAsync(string name, string? createdBy, CancellationToken ct) =>
        CreateApiKeyAsync(name, new ApiKeySettings(), createdBy, ct);

    /// <summary>A new random key: 32 bytes, URL-safe, with a recognizable prefix, used as
    /// <paramref name="settings"/> say (a server key when null).</summary>
    public async Task<CreatedApiKeyDto> CreateApiKeyAsync(string name, ApiKeySettings? settings, string? createdBy, CancellationToken ct)
    {
        name = (name ?? "").Trim();
        if (name.Length == 0 || name.Length > MaxKeyNameLength)
        {
            throw new AccountException($"A key needs a name of 1 to {MaxKeyNameLength} characters, such as the app that sends with it.");
        }

        var use = Normalize(settings ?? new ApiKeySettings());
        var secret = KeyPrefix + Base64Url(RandomBytes(32));
        var record = new KeyRecord(Guid.NewGuid(), name, secret[..(KeyPrefix.Length + 6)], Convert.ToBase64String(HashKey(secret)), DateTime.UtcNow, createdBy)
            .With(use);
        await ChangeKeysAsync(keys => keys.Add(record), ct).ConfigureAwait(false);
        return new CreatedApiKeyDto(record.ToDto(), secret);
    }

    /// <summary>Changes how a key may be used; the key itself stays the same.</summary>
    public async Task<ApiKeyDto> UpdateApiKeyAsync(Guid id, ApiKeySettings settings, CancellationToken ct)
    {
        var use = Normalize(settings);
        KeyRecord? changed = null;
        await ChangeKeysAsync(keys =>
        {
            var index = keys.FindIndex(k => k.Id == id);
            if (index < 0)
            {
                throw new AccountException("There's no such key.");
            }

            changed = keys[index].With(use);
            keys[index] = changed;
        }, ct).ConfigureAwait(false);
        return changed!.ToDto();
    }

    /// <summary>The settings as stored, or an <see cref="AccountException"/> saying what's wrong.</summary>
    private static ApiKeySettings Normalize(ApiKeySettings settings)
    {
        if (settings.RequestsPerMinute is { } limit && limit is < 1 or > MaxRequestsPerMinute)
        {
            throw new AccountException($"The rate limit must be 1 to {MaxRequestsPerMinute:N0} requests a minute, or empty for none.");
        }

        if (!settings.Frontend)
        {
            // A server key: any site, every signal.
            return new ApiKeySettings(false, null, null, settings.RequestsPerMinute);
        }

        var hosts = ApiKeyHosts.Normalize(settings.Hosts)
            ?? throw new AccountException("A frontend key needs at least one site it's used from, such as app.example.com.");

        var signals = new List<string>();
        foreach (var raw in settings.Signals ?? [])
        {
            var signal = (raw ?? "").Trim().ToLowerInvariant();
            if (signal.Length == 0)
            {
                continue;
            }

            if (!ApiKeySignals.All.Contains(signal, StringComparer.Ordinal))
            {
                throw new AccountException($"\"{raw}\" isn't something the collector receives: use {string.Join(" or ", ApiKeySignals.All)}.");
            }

            if (!signals.Contains(signal))
            {
                signals.Add(signal);
            }
        }

        if (signals.Count == 0)
        {
            signals.Add(ApiKeySignals.Traces);
        }

        return new ApiKeySettings(true, hosts, signals, settings.RequestsPerMinute ?? DefaultFrontendRequestsPerMinute);
    }

    public Task DeleteApiKeyAsync(Guid id, CancellationToken ct) =>
        ChangeKeysAsync(keys =>
        {
            if (keys.RemoveAll(k => k.Id == id) == 0)
            {
                throw new AccountException("There's no such key.");
            }
        }, ct);

    /// <summary>SHA-256 hashes of every key kept here, for the collector to compare against.</summary>
    public async Task<IReadOnlyList<byte[]>> ApiKeyHashesAsync(CancellationToken ct) =>
        (await KeysAsync(fresh: false, ct).ConfigureAwait(false)).Select(k => Convert.FromBase64String(k.Hash)).ToList();

    /// <summary>The keys kept here, indexed by hash, from the cache (read again after
    /// <see cref="CacheFor"/>, or at once after a change in this process). Built once per read, so
    /// checking a key is a dictionary lookup, not a database query or a scan.</summary>
    public async Task<ApiKeyIndex> ApiKeyIndexAsync(CancellationToken ct)
    {
        var keys = await KeysAsync(fresh: false, ct).ConfigureAwait(false);
        if (_keyIndex is { } built && ReferenceEquals(built.From, keys))
        {
            return built.Index;
        }

        var byHash = new Dictionary<string, ApiKeyMatch>(StringComparer.Ordinal);
        foreach (var key in keys)
        {
            byHash[key.Hash] = new ApiKeyMatch(key.Id, key.Name, key.Frontend, key.Hosts ?? [], key.SignalsOrAll, key.RequestsPerMinute);
        }

        var index = new ApiKeyIndex(byHash);
        _keyIndex = new BuiltIndex(keys, index);
        return index;
    }

    public static byte[] HashKey(string key)
    {
        using var sha = SHA256.Create();
        return sha.ComputeHash(Encoding.UTF8.GetBytes(key));
    }

    // ------------------------------------------------------------------ storage

    private sealed record Cached<T>(T Value, DateTime LoadedAt);

    /// <summary>The index built from one read of the keys (a class, so it is swapped in one write).</summary>
    private sealed record BuiltIndex(List<KeyRecord> From, ApiKeyIndex Index);

    private sealed record UserRecord(string Username, string PasswordHash, string Stamp, DateTime CreatedAt, string? CreatedBy);

    /// <summary>A stored key. Keys saved before keys had settings read as server keys without a
    /// rate limit. <see cref="Signals"/> is null for every signal.</summary>
    private sealed record KeyRecord(Guid Id, string Name, string Prefix, string Hash, DateTime CreatedAt, string? CreatedBy,
        bool Frontend = false, List<string>? Hosts = null, List<string>? Signals = null, int? RequestsPerMinute = null)
    {
        [JsonIgnore]
        public IReadOnlyList<string> SignalsOrAll => Signals is { Count: > 0 } signals ? signals : ApiKeySignals.All;

        public KeyRecord With(ApiKeySettings use) => this with
        {
            Frontend = use.Frontend,
            Hosts = use.Hosts?.ToList(),
            Signals = use.Signals?.ToList(),
            RequestsPerMinute = use.RequestsPerMinute,
        };

        public ApiKeyDto ToDto() => new(Id, Name, Prefix, DateTime.SpecifyKind(CreatedAt, DateTimeKind.Utc), CreatedBy,
            Frontend, Hosts ?? [], SignalsOrAll, RequestsPerMinute);
    }

    private async Task<List<UserRecord>> UsersAsync(bool fresh, CancellationToken ct)
    {
        var cached = _users;
        if (!fresh && cached is not null && DateTime.UtcNow - cached.LoadedAt < CacheFor)
        {
            return cached.Value;
        }

        var users = await ReadAsync<UserRecord>(UsersKey, ct).ConfigureAwait(false);
        _users = new(users, DateTime.UtcNow);
        return users;
    }

    private async Task<List<KeyRecord>> KeysAsync(bool fresh, CancellationToken ct)
    {
        var cached = _keys;
        if (!fresh && cached is not null && DateTime.UtcNow - cached.LoadedAt < CacheFor)
        {
            return cached.Value;
        }

        var keys = await ReadAsync<KeyRecord>(ApiKeysKey, ct).ConfigureAwait(false);
        _keys = new(keys, DateTime.UtcNow);
        return keys;
    }

    /// <summary>Reads the list fresh, changes it and writes it back, one change at a time in this
    /// process. (Two admins in two processes changing the same list in the same instant could
    /// still lose one change: the Settings table has no compare-and-set on every database.)</summary>
    private async Task ChangeUsersAsync(Action<List<UserRecord>> change, CancellationToken ct)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var users = await ReadAsync<UserRecord>(UsersKey, ct).ConfigureAwait(false);
            change(users);
            await _settings.SetSettingAsync(UsersKey, JsonSerializer.Serialize(users, Json), ct).ConfigureAwait(false);
            _users = new(users, DateTime.UtcNow);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task ChangeKeysAsync(Action<List<KeyRecord>> change, CancellationToken ct)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var keys = await ReadAsync<KeyRecord>(ApiKeysKey, ct).ConfigureAwait(false);
            change(keys);
            await _settings.SetSettingAsync(ApiKeysKey, JsonSerializer.Serialize(keys, Json), ct).ConfigureAwait(false);
            _keys = new(keys, DateTime.UtcNow);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task<List<T>> ReadAsync<T>(string key, CancellationToken ct)
    {
        var json = await _settings.GetSettingAsync(key, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<T>>(json, Json) ?? [];
        }
        catch (JsonException)
        {
            // Never treat an unreadable list as an empty one: that would turn API keys off.
            throw new InvalidOperationException($"The \"{key}\" setting in the PowerTraces Settings table isn't valid JSON.");
        }
    }

    // ------------------------------------------------------------------ hashing

    private static readonly string UnknownUserHash = HashPassword(Base64Url(RandomBytes(16)));

    /// <summary><c>pbkdf2-sha256$iterations$salt$hash</c>, salt and hash in base64.</summary>
    private static string HashPassword(string password)
    {
        var salt = RandomBytes(SaltBytes);
        return $"pbkdf2-sha256${Iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(Derive(password, salt, Iterations))}";
    }

    private static bool Verify(string password, string stored)
    {
        var parts = stored.Split('$');
        if (parts.Length != 4 || parts[0] != "pbkdf2-sha256" || !int.TryParse(parts[1], out var iterations))
        {
            return false;
        }

        var expected = Convert.FromBase64String(parts[3]);
        return CryptographicOperations.FixedTimeEquals(Derive(password ?? "", Convert.FromBase64String(parts[2]), iterations), expected);
    }

    private static byte[] Derive(string password, byte[] salt, int iterations)
    {
        using var pbkdf2 = new Rfc2898DeriveBytes(password, salt, iterations, HashAlgorithmName.SHA256);
        return pbkdf2.GetBytes(HashBytes);
    }

    private static string NewStamp() => Base64Url(RandomBytes(12));

    private static byte[] RandomBytes(int count)
    {
        var bytes = new byte[count];
        RandomNumberGenerator.Fill(bytes);
        return bytes;
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

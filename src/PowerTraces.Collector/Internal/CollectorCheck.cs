using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry;
using PowerTraces.Dashboard;

namespace PowerTraces.Collector.Internal;

/// <summary>Tests the collector from the outside: posts OTLP/JSON to one of the addresses the app
/// listens on, as another app would, so the routes (<c>Hosts</c>, <c>HttpPrefix</c>), the API key
/// check and the write are all part of it.</summary>
internal sealed class CollectorCheck(CollectorHandler handler, CollectorStores stores, IServiceProvider services) : IPowerTracesCollectorCheck
{
    public const string ServiceName = "powertraces-collector-check";

    // To the address senders use: its certificate is checked, as a sender's client would.
    private static readonly HttpClient PublicClient = new(new SocketsHttpHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(15),
    };

    // To the address the app listens on, which is this app itself: its (often development)
    // certificate is trusted.
    private static readonly HttpClient LocalClient = new(new SocketsHttpHandler
    {
        SslOptions = { RemoteCertificateValidationCallback = (_, _, _, _) => true },
        AllowAutoRedirect = false,
    })
    {
        Timeout = TimeSpan.FromSeconds(15),
    };

    public async Task<PowerTracesCollectorCheckResult> RunAsync(string database, string? apiKey, string signal, PowerTracesRequestAddress dashboard, CancellationToken ct)
    {
        var options = handler.Options;
        var logs = string.Equals(signal, "logs", StringComparison.OrdinalIgnoreCase);
        if (options.Disabled)
        {
            return Fail(TurnedOff);
        }

        if (!handler.Mapped)
        {
            return Fail("The collector was added but isn't mapped, so nothing answers. Call app.MapPowerTraces() (or app.MapPowerTracesCollector()).");
        }

        if (!options.EnableHttp)
        {
            return Fail("The collector's HTTP endpoints are off (EnableHttp: false), and only those can be tested from here.");
        }

        if (logs ? !options.AcceptLogs : !options.AcceptTraces)
        {
            return Fail($"The collector doesn't accept {(logs ? "logs" : "traces")} (Accept{(logs ? "Logs" : "Traces")}: false).");
        }

        var store = stores.All.FirstOrDefault(s => string.Equals(s.Name, database, StringComparison.OrdinalIgnoreCase));
        if (store is null)
        {
            return Fail($"The collector doesn't write to \"{database}\": it isn't in Collector:Databases, or it has a setup problem (see the problems list).");
        }

        var path = $"/v1/{(logs ? "logs" : "traces")}";
        var traceId = Convert.ToHexString(Guid.NewGuid().ToByteArray()).ToLowerInvariant();
        var body = logs ? LogBody(traceId) : SpanBody(traceId);
        string? origin = null;
        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            // A frontend key is only good from its sites: send as if from the first one.
            var keys = await store.KeysAsync(ct).ConfigureAwait(false);
            if (keys?.Find(CollectorHandler.Hash(apiKey.Trim())) is { Frontend: true, Hosts.Count: > 0 } frontendKey)
            {
                origin = "https://" + frontendKey.Hosts[0].Replace("*.", "check.", StringComparison.Ordinal);
            }
        }

        HttpRequestMessage Request(string url, string? hostHeader)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            if (hostHeader is not null)
            {
                request.Headers.Host = hostHeader;
            }

            if (!string.IsNullOrWhiteSpace(apiKey))
            {
                request.Headers.TryAddWithoutValidation("x-api-key", apiKey.Trim());
            }

            if (origin is not null)
            {
                request.Headers.TryAddWithoutValidation("Origin", origin);
            }

            if (!string.IsNullOrEmpty(options.StoreHeader))
            {
                request.Headers.TryAddWithoutValidation(options.StoreHeader, store.Name);
            }

            return request;
        }

        // First the address senders use (the one the page shows), as a sender would.
        var publicUrl = GetEndpoints(dashboard).HttpUrl + path;
        var url = publicUrl;
        string? note = null;
        HttpResponseMessage? response = null;
        string? publicError = null;
        using (var request = Request(publicUrl, null))
        {
            try
            {
                // The test request isn't the app's own telemetry.
                using var _ = SuppressInstrumentationScope.Begin();
                response = await PublicClient.SendAsync(request, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                publicError = ex.Message;
            }
        }

        // The app can't always reach its public address from itself (a firewall, DNS, a load
        // balancer that doesn't loop back): then the address it listens on, with its path base.
        if (response is null)
        {
            if (FindAddress(options.Hosts) is not { } target)
            {
                return new(false, null, $"Couldn't reach the collector at {publicUrl} from the app itself ({publicError}), nor find an address the app listens on" +
                    (options.Hosts.Count > 0 ? $" on a port in Collector:Hosts ({string.Join(", ", options.Hosts)})." : "."), publicUrl, null);
            }

            url = $"{target.BaseUrl}{dashboard.PathBase}{Prefix(options)}{path}";
            note = $"The app couldn't reach {publicUrl} from itself ({publicError}), so the test went to {url}, where it listens. Check that senders can reach {publicUrl}. ";
            using var request = Request(url, target.Host);
            try
            {
                using var _ = SuppressInstrumentationScope.Begin();
                response = await LocalClient.SendAsync(request, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                return new(false, null, $"Couldn't reach the collector at {publicUrl} ({publicError}) or at {url} ({ex.Message}).", url, null);
            }
        }

        using (response)
        {
            var code = (int)response.StatusCode;
            var answer = (await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false)).Trim();
            if (answer.Length > 300 || answer.StartsWith('{') || answer.StartsWith('<'))
            {
                answer = "";
            }

            var what = logs ? "a test log record" : "a test span";
            var message = response.StatusCode switch
            {
                HttpStatusCode.OK => $"The collector took {what} (service \"{ServiceName}\") and wrote it to \"{store.Name}\".",
                HttpStatusCode.Unauthorized when string.IsNullOrWhiteSpace(apiKey) =>
                    "The collector answers, and asks for an API key, as it should. Enter a key to test sending.",
                HttpStatusCode.Unauthorized => $"Refused: {Or(answer, "the API key isn't valid")}. Is it a key of \"{store.Name}\"? Keys are kept per database.",
                HttpStatusCode.Forbidden when answer.Contains("can't send to", StringComparison.Ordinal) =>
                    $"Refused: {Or(answer, "forbidden")}. Keys are kept per database: is it a key of \"{store.Name}\"?",
                HttpStatusCode.Forbidden when options.AllowedNetworks.Count > 0 =>
                    $"Refused: {Or(answer, "forbidden")}. If it's about the address: the test comes from the app itself, which may not be in AllowedNetworks.",
                HttpStatusCode.Forbidden => $"Refused: {Or(answer, "forbidden")}.",
                HttpStatusCode.NotFound => $"Nothing answers at {url}: the collector's routes don't match. Check Collector:Hosts and HttpPrefix.",
                HttpStatusCode.TooManyRequests => $"Refused: {Or(answer, "the key's rate limit is used up")}.",
                _ => $"The collector answered {code}{(answer.Length > 0 ? ": " + answer : ".")}",
            };

            return new(response.StatusCode == HttpStatusCode.OK, code, note + message, url, response.StatusCode == HttpStatusCode.OK && !logs ? traceId : null);
        }

        static string Or(string text, string fallback) => text.Length > 0 ? text.TrimEnd('.') : fallback;
        static PowerTracesCollectorCheckResult Fail(string message) => new(false, null, message, null, null);
    }

    private const string TurnedOff = "The collector is turned off (PowerTraces:Collector:Disabled is true), so nothing answers.";

    public PowerTracesCollectorEndpoints GetEndpoints(PowerTracesRequestAddress dashboard)
    {
        var (scheme, host, pathBase) = (dashboard.Scheme, dashboard.Host, dashboard.PathBase);
        var options = handler.Options;
        var prefix = Prefix(options);
        var problem = options.Disabled
            ? TurnedOff
            : !handler.Mapped
            ? "The collector was added but isn't mapped, so nothing answers. Call app.MapPowerTraces()."
            : options.DisabledReason is not null || stores.All.Count == 0
                ? "The collector isn't set up, so it refuses everything: see the setup problems."
                : null;

        if (!string.IsNullOrWhiteSpace(options.PublicUrl))
        {
            var url = options.PublicUrl.Trim().TrimEnd('/');
            return new(options.EnableHttp ? url + prefix : null, options.EnableGrpc ? url : null, "settings",
                options.AcceptTraces, options.AcceptLogs, NullIfEmpty(options.StoreHeader), problem);
        }

        var (requestHost, requestPort) = SplitHost(host);
        var port = requestPort ?? (scheme == "https" ? 443 : 80);
        var onDashboard = options.Hosts.Count == 0 || options.Hosts.Any(p => Matches(p, requestHost, port));
        string Origin(int usualPort)
        {
            if (onDashboard)
            {
                return $"{scheme}://{host}{pathBase}";
            }

            // The dashboard's host, on a port the collector answers on (OTLP's usual one first).
            var patterns = options.Hosts.Select(p => SplitHost(p.Trim())).ToList();
            var (patternHost, patternPort) = patterns.FirstOrDefault(p => p.Port == usualPort) is (not null, _) usual ? usual : patterns[0];
            var name = patternHost is "*" or "" || (patternHost.StartsWith("*.", StringComparison.Ordinal) && requestHost.EndsWith(patternHost[1..], StringComparison.OrdinalIgnoreCase))
                ? requestHost
                : patternHost.Replace("*.", "", StringComparison.Ordinal);
            var targetPort = patternPort ?? port;
            var targetScheme = ServerAddresses().FirstOrDefault(a => a.Port == targetPort)?.Scheme ?? scheme;
            var isDefault = (targetScheme == "https" && targetPort == 443) || (targetScheme == "http" && targetPort == 80);
            return (isDefault ? $"{targetScheme}://{name}" : $"{targetScheme}://{name}:{targetPort}") + pathBase;
        }

        return new(
            options.EnableHttp ? Origin(4318) + prefix : null,
            options.EnableGrpc ? Origin(4317) : null,
            onDashboard ? "dashboard" : "hosts",
            options.AcceptTraces, options.AcceptLogs, NullIfEmpty(options.StoreHeader), problem);

        static string? NullIfEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;
    }

    private static string Prefix(PowerTracesCollectorOptions options) =>
        string.IsNullOrWhiteSpace(options.HttpPrefix) || options.HttpPrefix == "/" ? "" : "/" + options.HttpPrefix.Trim('/');

    /// <summary>Whether a <c>Hosts</c> entry (as <c>RequireHost</c> reads it) matches a host and port.</summary>
    private static bool Matches(string pattern, string host, int port)
    {
        var (patternHost, patternPort) = SplitHost(pattern.Trim());
        return (patternPort is null || patternPort == port)
            && (patternHost is "*" or ""
                || (patternHost.StartsWith("*.", StringComparison.Ordinal) && host.EndsWith(patternHost[1..], StringComparison.OrdinalIgnoreCase))
                || string.Equals(patternHost, host, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The addresses Kestrel listens on (not pipes).</summary>
    private List<BindingAddress> ServerAddresses() =>
        (services.GetService<IServer>()?.Features.Get<IServerAddressesFeature>()?.Addresses ?? [])
            .Select(a => { try { return BindingAddress.Parse(a); } catch (FormatException) { return null; } })
            .Where(a => a is not null && !a.IsNamedPipe && !a.IsUnixPipe)
            .Select(a => a!)
            .ToList();

    /// <summary>An address the app listens on that the collector's <c>Hosts</c> allow (plain HTTP
    /// first), as a loopback URL, and the Host header to send when <c>Hosts</c> names a host.</summary>
    private (string BaseUrl, string? Host)? FindAddress(IList<string> hosts)
    {
        foreach (var address in ServerAddresses().OrderBy(a => a.Scheme == "http" ? 0 : 1))
        {
            var host = address.Host is "*" or "+" or "0.0.0.0" ? "127.0.0.1" : address.Host is "[::]" or "::" ? "localhost" : address.Host;
            var baseUrl = $"{address.Scheme}://{host}:{address.Port}";
            if (hosts.Count == 0)
            {
                return (baseUrl, null);
            }

            foreach (var pattern in hosts)
            {
                var (patternHost, patternPort) = SplitHost(pattern.Trim());
                if (patternPort is not null && patternPort != address.Port)
                {
                    continue;
                }

                return patternHost is "*" or ""
                    ? (baseUrl, null)
                    : (baseUrl, $"{patternHost.Replace("*.", "check.", StringComparison.Ordinal)}:{address.Port}");
            }
        }

        return null;
    }

    private static (string Host, int? Port) SplitHost(string pattern)
    {
        var colon = pattern.LastIndexOf(':');
        return colon > 0 && !pattern.EndsWith(']') && int.TryParse(pattern[(colon + 1)..], out var port)
            ? (pattern[..colon], port)
            : (pattern, null);
    }

    private static string SpanBody(string traceId)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1_000_000;
        return JsonSerializer.Serialize(new
        {
            resourceSpans = new[]
            {
                new
                {
                    resource = Resource(),
                    scopeSpans = new[]
                    {
                        new
                        {
                            spans = new[]
                            {
                                new
                                {
                                    traceId,
                                    spanId = traceId[..16],
                                    name = "Collector check",
                                    kind = 1,
                                    startTimeUnixNano = (now - 1_000_000).ToString(System.Globalization.CultureInfo.InvariantCulture),
                                    endTimeUnixNano = now.ToString(System.Globalization.CultureInfo.InvariantCulture),
                                },
                            },
                        },
                    },
                },
            },
        });
    }

    private static string LogBody(string traceId)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1_000_000;
        return JsonSerializer.Serialize(new
        {
            resourceLogs = new[]
            {
                new
                {
                    resource = Resource(),
                    scopeLogs = new[]
                    {
                        new
                        {
                            logRecords = new[]
                            {
                                new
                                {
                                    timeUnixNano = now.ToString(System.Globalization.CultureInfo.InvariantCulture),
                                    severityNumber = 9,
                                    severityText = "Information",
                                    body = new { stringValue = "PowerTraces collector check" },
                                    traceId,
                                },
                            },
                        },
                    },
                },
            },
        });
    }

    private static object Resource() => new
    {
        attributes = new[] { new { key = "service.name", value = new { stringValue = ServiceName } } },
    };
}

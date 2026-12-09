using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using Microsoft.Extensions.Hosting;
using OpenTelemetry;

namespace PowerTraces.Capture;

/// <summary>Covers every <c>HttpClient</c>, however it was created (<c>new HttpClient()</c>, inside
/// a library): listens to the events .NET's own HTTP handler raises for each request
/// (<c>HttpHandlerDiagnosticListener</c>, the same ones OpenTelemetry's HttpClient instrumentation
/// uses), and records on HttpClient's own span the request and response headers, and the request
/// body when it's already in memory (<c>StringContent</c>, <c>ByteArrayContent</c>, form posts).
///
/// <para>The reply's body can't be recorded here: the span ends when the reply's headers arrive,
/// and reading the body then would block a thread for the download. Calls through
/// <see cref="PowerTracesCaptureHandler"/> (every <c>IHttpClientFactory</c> client) are left to it,
/// so nothing is recorded twice.</para></summary>
internal sealed class HttpDiagnosticsCapture(CaptureState state, IServiceProvider services)
    : IHostedService, IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>
{
    private const string ListenerName = "HttpHandlerDiagnosticListener";
    private const string StartEvent = "System.Net.Http.HttpRequestOut.Start";
    private const string StopEvent = "System.Net.Http.HttpRequestOut.Stop";

    private static readonly ConcurrentDictionary<(Type, string), PropertyInfo?> Properties = new();

    private readonly List<IDisposable> _subscriptions = [];

    public Task StartAsync(CancellationToken cancellationToken)
    {
        state.Load(services);
        lock (_subscriptions)
        {
            _subscriptions.Add(DiagnosticListener.AllListeners.Subscribe(this));
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        lock (_subscriptions)
        {
            foreach (var subscription in _subscriptions)
            {
                subscription.Dispose();
            }

            _subscriptions.Clear();
        }

        return Task.CompletedTask;
    }

    // ------------------------------------------------------------ the listeners

    void IObserver<DiagnosticListener>.OnNext(DiagnosticListener listener)
    {
        if (listener.Name != ListenerName)
        {
            return;
        }

        lock (_subscriptions)
        {
            // Only the start and stop events: enabling anything else would make .NET create
            // activities of its own.
            _subscriptions.Add(listener.Subscribe(this, (name, _, _) => name is StartEvent or StopEvent));
        }
    }

    void IObserver<KeyValuePair<string, object?>>.OnNext(KeyValuePair<string, object?> e)
    {
        try
        {
            if (e.Key == StartEvent)
            {
                OnStart(Get<HttpRequestMessage>(e.Value, "Request"));
            }
            else if (e.Key == StopEvent)
            {
                OnStop(Get<HttpRequestMessage>(e.Value, "Request"), Get<HttpResponseMessage>(e.Value, "Response"));
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Recording must never break the call.
        }
    }

    void IObserver<DiagnosticListener>.OnCompleted()
    {
    }

    void IObserver<DiagnosticListener>.OnError(Exception error)
    {
    }

    void IObserver<KeyValuePair<string, object?>>.OnCompleted()
    {
    }

    void IObserver<KeyValuePair<string, object?>>.OnError(Exception error)
    {
    }

    // ------------------------------------------------------------ recording

    private void OnStart(HttpRequestMessage? request)
    {
        if (request?.Content is not { } content || state.Body is not { Outgoing: true } body || Target(request, body.ExcludePaths) is not { } activity)
        {
            return;
        }

        // Only bodies already in memory: reading them costs nothing and leaves them as they were.
        // A stream would be consumed, and content that's written as it's sent isn't there yet.
        if (content is not (ByteArrayContent or ReadOnlyMemoryContent) || !body.Captures(content.Headers.ContentType?.ToString()))
        {
            return;
        }

        using var stream = content.ReadAsStream();
        var captured = new CaptureBuffer(body.MaxBytes);
        var buffer = new byte[Math.Min(body.MaxBytes + 1, 81920)];
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            captured.Add(buffer.AsSpan(0, read));
            if (captured.Cut)
            {
                break;
            }
        }

        CaptureMiddleware.Record(activity, "http.request.body", captured, content.Headers.ContentType?.ToString(),
            string.Join(",", content.Headers.ContentEncoding), body, content.Headers.ContentLength ?? (captured.Cut ? null : captured.Total));
    }

    private void OnStop(HttpRequestMessage? request, HttpResponseMessage? response)
    {
        if (request is null || state.Headers is not { Outgoing: true } headers || Target(request, headers.ExcludePaths) is not { } activity)
        {
            return;
        }

        headers.Record(activity, "http.request.header.", request.Content is null ? request.Headers : request.Headers.Concat(request.Content.Headers));
        if (response is not null)
        {
            headers.Record(activity, "http.response.header.", response.Content is null ? response.Headers : response.Headers.Concat(response.Content.Headers));
        }
    }

    /// <summary>HttpClient's span for <paramref name="request"/>, when it's recorded and nothing
    /// else records this call.</summary>
    private Activity? Target(HttpRequestMessage request, System.Text.RegularExpressions.Regex[] excludePaths)
    {
        if (Sdk.SuppressInstrumentation || PowerTracesCaptureHandler.Handles(request))
        {
            return null;
        }

        var activity = Activity.Current;
        if (activity is not { IsAllDataRequested: true } || activity.OperationName != "System.Net.Http.HttpRequestOut")
        {
            return null;
        }

        var path = request.RequestUri?.IsAbsoluteUri == true ? request.RequestUri.AbsolutePath : request.RequestUri?.OriginalString ?? "/";
        return CaptureState.Matches(excludePaths, path) || state.IsOwnPath(services, path) ? null : activity;
    }

    private static T? Get<T>(object? payload, string name)
        where T : class
    {
        if (payload is null)
        {
            return null;
        }

        var property = Properties.GetOrAdd((payload.GetType(), name), key => key.Item1.GetProperty(key.Item2, BindingFlags.Public | BindingFlags.Instance));
        return property?.GetValue(payload) as T;
    }
}

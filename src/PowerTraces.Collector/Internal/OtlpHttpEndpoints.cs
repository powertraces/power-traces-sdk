using System.IO.Compression;
using System.Text.Json.Nodes;
using Google.Protobuf;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using OpenTelemetry.Proto.Collector.Logs.V1;
using OpenTelemetry.Proto.Collector.Trace.V1;

namespace PowerTraces.Collector.Internal;

/// <summary>OTLP/HTTP: <c>POST /v1/traces</c> and <c>POST /v1/logs</c>, as binary protobuf
/// (<c>application/x-protobuf</c>) or JSON (<c>application/json</c>), optionally gzip-compressed.
/// The response uses the request's encoding. Browsers may send from the sites API keys are limited
/// to (see <see cref="PowerTraces.Dashboard.Accounts.ApiKeyHosts"/>): those get CORS answers.</summary>
internal static class OtlpHttpEndpoints
{
    private static readonly JsonParser Parser = new(JsonParser.Settings.Default.WithIgnoreUnknownFields(true));

    public static void MapOtlpHttp(this IEndpointRouteBuilder group, CollectorHandler handler, List<IEndpointConventionBuilder> builders)
    {
        if (handler.Options.AcceptTraces)
        {
            // Typed as a Func so the returned IResult is written, not discarded as by a RequestDelegate.
            builders.Add(group.MapPost("/v1/traces", (Func<HttpContext, Task<IResult>>)(context => HandleAsync(
                context, handler, ExportTraceServiceRequest.Parser,
                async request => await handler.ExportTracesAsync(request, context).ConfigureAwait(false)))));
            builders.Add(group.MapMethods("/v1/traces", ["OPTIONS"], (Func<HttpContext, Task<IResult>>)(context => PreflightAsync(context, handler))));
        }

        if (handler.Options.AcceptLogs)
        {
            builders.Add(group.MapPost("/v1/logs", (Func<HttpContext, Task<IResult>>)(context => HandleAsync(
                context, handler, ExportLogsServiceRequest.Parser,
                async request => await handler.ExportLogsAsync(request, context).ConfigureAwait(false)))));
            builders.Add(group.MapMethods("/v1/logs", ["OPTIONS"], (Func<HttpContext, Task<IResult>>)(context => PreflightAsync(context, handler))));
        }
    }

    /// <summary>A browser asking whether it may send (CORS preflight): yes only from a site an API
    /// key is limited to. No cookies are involved (the key is the credential), so credentials are
    /// never allowed.</summary>
    private static async Task<IResult> PreflightAsync(HttpContext context, CollectorHandler handler)
    {
        var origin = context.Request.Headers["Origin"].ToString();
        context.Response.Headers["Vary"] = "Origin";
        if (origin.Length == 0 || !await handler.AllowsBrowserOriginAsync(origin, context.RequestAborted).ConfigureAwait(false))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        var requested = context.Request.Headers["Access-Control-Request-Headers"].ToString();
        context.Response.Headers["Access-Control-Allow-Origin"] = origin;
        context.Response.Headers["Access-Control-Allow-Methods"] = "POST";
        context.Response.Headers["Access-Control-Allow-Headers"] = requested.Length > 0
            ? requested
            : "content-type, content-encoding, x-api-key, authorization" + (string.IsNullOrEmpty(handler.Options.StoreHeader) ? "" : ", " + handler.Options.StoreHeader);
        context.Response.Headers["Access-Control-Max-Age"] = "600";
        return Results.NoContent();
    }

    /// <summary>Lets the browser read the answer (including a refusal) when it comes from a site an
    /// API key is limited to.</summary>
    private static async Task AllowBrowserAsync(HttpContext context, CollectorHandler handler)
    {
        var origin = context.Request.Headers["Origin"].ToString();
        if (origin.Length > 0 && await handler.AllowsBrowserOriginAsync(origin, context.RequestAborted).ConfigureAwait(false))
        {
            context.Response.Headers["Access-Control-Allow-Origin"] = origin;
            context.Response.Headers["Vary"] = "Origin";
        }
    }

    private static async Task<IResult> HandleAsync<TRequest, TResponse>(
        HttpContext context, CollectorHandler handler, MessageParser<TRequest> parser,
        Func<TRequest, Task<CollectorResult<TResponse>>> export)
        where TRequest : IMessage<TRequest>, new()
        where TResponse : class, IMessage<TResponse>
    {
        await AllowBrowserAsync(context, handler).ConfigureAwait(false);
        var contentType = context.Request.ContentType ?? "";
        var json = contentType.StartsWith("application/json", StringComparison.OrdinalIgnoreCase);
        if (!json && !contentType.StartsWith("application/x-protobuf", StringComparison.OrdinalIgnoreCase))
        {
            return Results.Text("Content-Type must be application/x-protobuf or application/json.", statusCode: StatusCodes.Status415UnsupportedMediaType);
        }

        var body = await ReadBodyAsync(context.Request, handler.Options.MaxRequestBytes).ConfigureAwait(false);
        if (body is null)
        {
            return Results.Text($"The request is larger than {handler.Options.MaxRequestBytes} bytes.", statusCode: StatusCodes.Status413PayloadTooLarge);
        }

        TRequest request;
        try
        {
            request = json ? Parser.Parse<TRequest>(HexIdsToBase64(body)) : parser.ParseFrom(body);
        }
        catch (Exception ex) when (ex is InvalidProtocolBufferException or InvalidJsonException or System.Text.Json.JsonException or FormatException or InvalidDataException)
        {
            return Results.Text($"The request isn't valid OTLP: {ex.Message}", statusCode: StatusCodes.Status400BadRequest);
        }

        var result = await export(request).ConfigureAwait(false);
        if (result.Response is null)
        {
            if (result.Outcome == CollectorOutcome.Unavailable)
            {
                context.Response.Headers["Retry-After"] = "5";
            }

            return Results.Text(result.Error, statusCode: result.Outcome switch
            {
                CollectorOutcome.Forbidden or CollectorOutcome.WrongSite => StatusCodes.Status403Forbidden,
                CollectorOutcome.Unauthenticated => StatusCodes.Status401Unauthorized,
                CollectorOutcome.BadRequest => StatusCodes.Status400BadRequest,
                CollectorOutcome.RateLimited => StatusCodes.Status429TooManyRequests,
                _ => StatusCodes.Status503ServiceUnavailable,
            });
        }

        return json
            ? Results.Text(JsonFormatter.Default.Format(result.Response), "application/json")
            : Results.Bytes(result.Response.ToByteArray(), "application/x-protobuf");
    }

    /// <summary>The body, gunzipped if sent that way, or <see langword="null"/> when it's over
    /// <paramref name="limit"/> bytes (checked as it's read, so a large body isn't buffered).</summary>
    private static async Task<byte[]?> ReadBodyAsync(HttpRequest request, int limit)
    {
        if (request.ContentLength > limit)
        {
            return null;
        }

        var source = request.Body;
        if (string.Equals(request.Headers["Content-Encoding"].ToString(), "gzip", StringComparison.OrdinalIgnoreCase))
        {
            source = new GZipStream(source, CompressionMode.Decompress, leaveOpen: true);
        }

        await using (source.ConfigureAwait(false))
        {
            using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            int read;
            while ((read = await source.ReadAsync(chunk, request.HttpContext.RequestAborted).ConfigureAwait(false)) > 0)
            {
                if (buffer.Length + read > limit)
                {
                    return null;
                }

                buffer.Write(chunk, 0, read);
            }

            return buffer.ToArray();
        }
    }

    /// <summary>OTLP/JSON writes trace and span ids as hex, where protobuf's JSON mapping expects
    /// base64; rewrite them before parsing.</summary>
    private static string HexIdsToBase64(byte[] body)
    {
        var root = JsonNode.Parse(body) ?? throw new FormatException("The body is empty.");
        Rewrite(root);
        return root.ToJsonString();
    }

    private static void Rewrite(JsonNode node)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var (key, value) in obj.ToList())
                {
                    if (value is JsonValue v && IsIdKey(key) && v.TryGetValue<string>(out var text) && text.Length > 0)
                    {
                        obj[key] = Convert.ToBase64String(Convert.FromHexString(text));
                    }
                    else if (value is not null)
                    {
                        Rewrite(value);
                    }
                }

                break;
            case JsonArray array:
                foreach (var item in array)
                {
                    if (item is not null)
                    {
                        Rewrite(item);
                    }
                }

                break;
        }
    }

    private static bool IsIdKey(string key) =>
        key is "traceId" or "spanId" or "parentSpanId" or "trace_id" or "span_id" or "parent_span_id";
}

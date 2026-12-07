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
/// The response uses the request's encoding.</summary>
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
        }

        if (handler.Options.AcceptLogs)
        {
            builders.Add(group.MapPost("/v1/logs", (Func<HttpContext, Task<IResult>>)(context => HandleAsync(
                context, handler, ExportLogsServiceRequest.Parser,
                async request => await handler.ExportLogsAsync(request, context).ConfigureAwait(false)))));
        }
    }

    private static async Task<IResult> HandleAsync<TRequest, TResponse>(
        HttpContext context, CollectorHandler handler, MessageParser<TRequest> parser,
        Func<TRequest, Task<CollectorResult<TResponse>>> export)
        where TRequest : IMessage<TRequest>, new()
        where TResponse : class, IMessage<TResponse>
    {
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
                CollectorOutcome.Forbidden => StatusCodes.Status403Forbidden,
                CollectorOutcome.Unauthenticated => StatusCodes.Status401Unauthorized,
                CollectorOutcome.BadRequest => StatusCodes.Status400BadRequest,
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

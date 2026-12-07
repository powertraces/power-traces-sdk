using System.Diagnostics;
using System.Text.Json;
using Google.Protobuf;
using OpenTelemetry.Proto.Collector.Logs.V1;
using OpenTelemetry.Proto.Collector.Trace.V1;
using OpenTelemetry.Proto.Common.V1;
using OpenTelemetry.Proto.Logs.V1;
using OpenTelemetry.Proto.Trace.V1;
using PowerTraces.Internal;
using PowerTraces.Storage;
using OtlpResource = OpenTelemetry.Proto.Resource.V1.Resource;
using OtlpStatusCode = OpenTelemetry.Proto.Trace.V1.Status.Types.StatusCode;

namespace PowerTraces.Collector.Internal;

/// <summary>Turns OTLP requests into the rows every store writes, in the same shape the
/// in-process exporters produce (same attribute, event and link JSON), so the dashboard can't
/// tell how a span arrived.</summary>
internal static class OtlpMapper
{
    public sealed record SpanBatch(ResourceInfo Resource, List<SpanRow> Rows);

    public sealed record LogBatch(ResourceInfo Resource, List<LogRow> Rows);

    /// <summary>One batch per resource. Spans without a valid trace or span id can't be stored
    /// and are counted as rejected.</summary>
    public static (List<SpanBatch> Batches, long Rejected) MapTraces(ExportTraceServiceRequest request)
    {
        var batches = new List<SpanBatch>();
        long rejected = 0;

        foreach (var resourceSpans in request.ResourceSpans)
        {
            var rows = new List<SpanRow>();
            foreach (var scopeSpans in resourceSpans.ScopeSpans)
            {
                foreach (var span in scopeSpans.Spans)
                {
                    if (span.TraceId.Length != 16 || span.SpanId.Length != 8 || IsAllZero(span.TraceId) || IsAllZero(span.SpanId))
                    {
                        rejected++;
                        continue;
                    }

                    rows.Add(MapSpan(span, scopeSpans.Scope));
                }
            }

            if (rows.Count > 0)
            {
                batches.Add(new SpanBatch(MapResource(resourceSpans.Resource, resourceSpans.SchemaUrl), rows));
            }
        }

        return (batches, rejected);
    }

    public static List<LogBatch> MapLogs(ExportLogsServiceRequest request)
    {
        var batches = new List<LogBatch>();
        foreach (var resourceLogs in request.ResourceLogs)
        {
            var rows = new List<LogRow>();
            foreach (var scopeLogs in resourceLogs.ScopeLogs)
            {
                foreach (var record in scopeLogs.LogRecords)
                {
                    rows.Add(MapLog(record, scopeLogs.Scope, NullIfEmpty(scopeLogs.SchemaUrl) ?? NullIfEmpty(resourceLogs.SchemaUrl)));
                }
            }

            if (rows.Count > 0)
            {
                batches.Add(new LogBatch(MapResource(resourceLogs.Resource, resourceLogs.SchemaUrl), rows));
            }
        }

        return batches;
    }

    private static SpanRow MapSpan(Span span, InstrumentationScope? scope)
    {
        var attributes = ToPairs(span.Attributes);
        var attributesJson = AttributeJson.Serialize(attributes);
        var httpStatus = FindString(span.Attributes, "http.response.status_code") ?? FindString(span.Attributes, "http.status_code");
        var start = ToDateTime(span.StartTimeUnixNano);
        var statusCode = span.Status?.Code ?? OtlpStatusCode.Unset;

        var events = span.Events.Select(e => new ActivityEvent(
            e.Name,
            new DateTimeOffset(ToDateTime(e.TimeUnixNano)),
            new ActivityTagsCollection(ToPairs(e.Attributes))));

        var links = span.Links
            .Where(l => l.TraceId.Length == 16 && l.SpanId.Length == 8)
            .Select(l => new ActivityLink(
                new ActivityContext(ActivityTraceId.CreateFromBytes(l.TraceId.Span), ActivitySpanId.CreateFromBytes(l.SpanId.Span), ActivityTraceFlags.None),
                new ActivityTagsCollection(ToPairs(l.Attributes))));

        return new SpanRow
        {
            Id = Guid.NewGuid(),
            TraceId = Hex(span.TraceId),
            SpanId = Hex(span.SpanId),
            ParentSpanId = span.ParentSpanId.Length == 8 && !IsAllZero(span.ParentSpanId) ? Hex(span.ParentSpanId) : "",
            Name = span.Name,
            Kind = span.Kind switch
            {
                Span.Types.SpanKind.Server => "Server",
                Span.Types.SpanKind.Client => "Client",
                Span.Types.SpanKind.Producer => "Producer",
                Span.Types.SpanKind.Consumer => "Consumer",
                _ => "Internal",
            },
            StartTime = start,
            EndTime = span.EndTimeUnixNano > span.StartTimeUnixNano ? ToDateTime(span.EndTimeUnixNano) : null,
            Status = statusCode switch
            {
                OtlpStatusCode.Ok => "Ok",
                OtlpStatusCode.Error => "Error",
                _ => "Unset",
            },
            StatusMessage = NullIfEmpty(span.Status?.Message),
            HasError = statusCode == OtlpStatusCode.Error,
            HttpStatus = httpStatus,
            AttributesJson = attributesJson,
            AttributeValues = AttributeText.Flatten(attributesJson),
            ScopeLibraryName = NullIfEmpty(scope?.Name),
            ScopeLibraryVersion = NullIfEmpty(scope?.Version),
            EventsJson = AttributeJson.SerializeEvents(events),
            LinksJson = AttributeJson.SerializeLinks(links),
        };
    }

    private static LogRow MapLog(LogRecord record, InstrumentationScope? scope, string? schemaUrl)
    {
        var attributesJson = AttributeJson.Serialize(ToPairs(record.Attributes));
        var observed = record.ObservedTimeUnixNano > 0 ? ToDateTime(record.ObservedTimeUnixNano) : (DateTime?)null;
        var severity = (int)record.SeverityNumber;

        return new LogRow
        {
            Timestamp = record.TimeUnixNano > 0 ? ToDateTime(record.TimeUnixNano) : observed ?? DateTime.UtcNow,
            ObservedTimestamp = observed,
            TraceId = record.TraceId.Length == 16 && !IsAllZero(record.TraceId) ? Hex(record.TraceId) : null,
            SpanId = record.SpanId.Length == 8 && !IsAllZero(record.SpanId) ? Hex(record.SpanId) : null,
            SeverityNumber = severity,
            SeverityText = NullIfEmpty(record.SeverityText) ?? SeverityName(severity),
            Body = record.Body is null ? null : BodyText(record.Body),
            AttributesJson = attributesJson,
            AttributeValues = AttributeText.Flatten(attributesJson),
            ScopeLibraryName = NullIfEmpty(scope?.Name),
            ScopeLibraryVersion = NullIfEmpty(scope?.Version),
            SchemaUrl = schemaUrl,
        };
    }

    private static ResourceInfo MapResource(OtlpResource? resource, string? schemaUrl)
    {
        var attributes = resource?.Attributes;
        return new ResourceInfo(
            attributes is null ? null : FindString(attributes, "service.name"),
            AttributeJson.Serialize(attributes is null ? null : ToPairs(attributes)),
            NullIfEmpty(schemaUrl));
    }

    /// <summary>The names the in-process log exporter writes (.NET's LogLevel names), for senders
    /// that send a severity number without text.</summary>
    private static string? SeverityName(int number) => number switch
    {
        >= 21 => "Critical",
        >= 17 => "Error",
        >= 13 => "Warning",
        >= 9 => "Information",
        >= 5 => "Debug",
        >= 1 => "Trace",
        _ => null,
    };

    private static string? BodyText(AnyValue body) => body.ValueCase switch
    {
        AnyValue.ValueOneofCase.StringValue => body.StringValue,
        AnyValue.ValueOneofCase.None => null,
        _ => ToObject(body) switch
        {
            null => null,
            string text => text,
            var other => JsonSerializer.Serialize(other),
        },
    };

    private static List<KeyValuePair<string, object?>> ToPairs(IEnumerable<KeyValue> attributes) =>
        attributes.Select(a => new KeyValuePair<string, object?>(a.Key, a.Value is null ? null : ToObject(a.Value))).ToList();

    private static object? ToObject(AnyValue value) => value.ValueCase switch
    {
        AnyValue.ValueOneofCase.StringValue => value.StringValue,
        AnyValue.ValueOneofCase.BoolValue => value.BoolValue,
        AnyValue.ValueOneofCase.IntValue => value.IntValue,
        AnyValue.ValueOneofCase.DoubleValue => value.DoubleValue,
        AnyValue.ValueOneofCase.BytesValue => Convert.ToBase64String(value.BytesValue.ToByteArray()),
        AnyValue.ValueOneofCase.ArrayValue => value.ArrayValue.Values.Select(ToObject).ToArray(),
        AnyValue.ValueOneofCase.KvlistValue => ToDictionary(value.KvlistValue.Values),
        _ => null,
    };

    private static Dictionary<string, object?> ToDictionary(IEnumerable<KeyValue> values)
    {
        var dictionary = new Dictionary<string, object?>();
        foreach (var pair in values)
        {
            dictionary[pair.Key] = pair.Value is null ? null : ToObject(pair.Value);
        }

        return dictionary;
    }

    private static string? FindString(IEnumerable<KeyValue> attributes, string key)
    {
        foreach (var attribute in attributes)
        {
            if (attribute.Key == key && attribute.Value is { } value)
            {
                return value.ValueCase switch
                {
                    AnyValue.ValueOneofCase.StringValue => value.StringValue,
                    AnyValue.ValueOneofCase.IntValue => value.IntValue.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    _ => null,
                };
            }
        }

        return null;
    }

    // OTLP times are nanoseconds since the Unix epoch; DateTime ticks are 100 ns.
    private static DateTime ToDateTime(ulong unixNanos) =>
        DateTime.SpecifyKind(DateTime.UnixEpoch.AddTicks((long)Math.Min(unixNanos / 100, (ulong)(DateTime.MaxValue - DateTime.UnixEpoch).Ticks)), DateTimeKind.Utc);

    private static string Hex(ByteString bytes) => Convert.ToHexString(bytes.Span).ToLowerInvariant();

    private static bool IsAllZero(ByteString bytes)
    {
        foreach (var b in bytes.Span)
        {
            if (b != 0)
            {
                return false;
            }
        }

        return true;
    }

    private static string? NullIfEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;
}

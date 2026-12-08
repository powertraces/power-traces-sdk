using Grpc.Core;
using OpenTelemetry.Proto.Collector.Logs.V1;
using OpenTelemetry.Proto.Collector.Trace.V1;

namespace PowerTraces.Collector.Internal;

/// <summary>OTLP/gRPC: <c>opentelemetry.proto.collector.trace.v1.TraceService/Export</c>.</summary>
internal sealed class OtlpTraceGrpcService(CollectorHandler handler) : TraceService.TraceServiceBase
{
    public override async Task<ExportTraceServiceResponse> Export(ExportTraceServiceRequest request, ServerCallContext context)
    {
        var result = await handler.ExportTracesAsync(request, context.GetHttpContext()).ConfigureAwait(false);
        return result.Response ?? throw OtlpGrpc.ToException(result.Outcome, result.Error);
    }
}

/// <summary>OTLP/gRPC: <c>opentelemetry.proto.collector.logs.v1.LogsService/Export</c>.</summary>
internal sealed class OtlpLogsGrpcService(CollectorHandler handler) : LogsService.LogsServiceBase
{
    public override async Task<ExportLogsServiceResponse> Export(ExportLogsServiceRequest request, ServerCallContext context)
    {
        var result = await handler.ExportLogsAsync(request, context.GetHttpContext()).ConfigureAwait(false);
        return result.Response ?? throw OtlpGrpc.ToException(result.Outcome, result.Error);
    }
}

internal static class OtlpGrpc
{
    /// <summary>The codes OTLP exporters act on: UNAVAILABLE is retried, the others are not.</summary>
    public static RpcException ToException(CollectorOutcome outcome, string? error) => new(new Status(outcome switch
    {
        CollectorOutcome.Forbidden or CollectorOutcome.WrongSite => StatusCode.PermissionDenied,
        CollectorOutcome.Unauthenticated => StatusCode.Unauthenticated,
        CollectorOutcome.BadRequest => StatusCode.InvalidArgument,
        CollectorOutcome.RateLimited => StatusCode.ResourceExhausted,
        _ => StatusCode.Unavailable,
    }, error ?? ""));
}

import { useState } from "react"
import { Globe, Server, TriangleAlert } from "lucide-react"
import type { CollectorEndpoints } from "@/lib/api"
import { CopyButton } from "@/components/CopyButton"

export type SenderKind = "backend" | "frontend"

const KEY_PLACEHOLDER = "<your-api-key>"

/** How an app sends to the collector, with the address it should really use and, when given, the
 * key itself. `only` shows one kind (for a key just created); otherwise both, as tabs. */
export function HowToSend({ endpoints, apiKey, only }: { endpoints: CollectorEndpoints; apiKey?: string; only?: SenderKind }) {
  const [tab, setTab] = useState<SenderKind>(only ?? "backend")
  const kind = only ?? tab
  const key = apiKey ?? KEY_PLACEHOLDER

  return (
    <div className="flex flex-col gap-3 text-[13px]">
      {endpoints.problem && (
        <p className="flex items-start gap-2 rounded-lg bg-[var(--error)]/10 px-3 py-2 text-xs text-[var(--error)]">
          <TriangleAlert size={14} className="mt-px shrink-0" /> {endpoints.problem}
        </p>
      )}

      <dl className="grid grid-cols-[auto_1fr] items-center gap-x-3 gap-y-1.5 text-xs">
        {endpoints.httpUrl && (
          <>
            {endpoints.acceptTraces && <Address label="Traces (HTTP)" value={`${endpoints.httpUrl}/v1/traces`} />}
            {endpoints.acceptLogs && <Address label="Logs (HTTP)" value={`${endpoints.httpUrl}/v1/logs`} />}
          </>
        )}
        {endpoints.grpcUrl && <Address label="gRPC" value={endpoints.grpcUrl} />}
        <Address label="Header" value={`x-api-key: ${key}`} />
      </dl>
      <p className="text-[11px] text-[var(--text-dim)]">{sourceNote(endpoints.source)}</p>

      {!only && (
        <div className="flex gap-1" role="tablist">
          <TabButton active={tab === "backend"} onClick={() => setTab("backend")}>
            <Server size={13} /> Backend
          </TabButton>
          <TabButton active={tab === "frontend"} onClick={() => setTab("frontend")}>
            <Globe size={13} /> Frontend (browser)
          </TabButton>
        </div>
      )}

      {kind === "backend" ? <Backend endpoints={endpoints} apiKey={key} /> : <Frontend endpoints={endpoints} apiKey={key} />}
    </div>
  )
}

function sourceNote(source: CollectorEndpoints["source"]) {
  switch (source) {
    case "settings":
      return "The address from Collector:PublicUrl."
    case "hosts":
      return "This dashboard's host, on the port the collector answers on (Collector:Hosts). If apps reach this app on another address (a proxy, a load balancer, another domain), set Collector:PublicUrl to it."
    default:
      return "The address this dashboard is open on, which the collector answers on too. If apps reach this app on another address (a proxy, a load balancer, another domain), set Collector:PublicUrl to it."
  }
}

function Backend({ endpoints, apiKey }: { endpoints: CollectorEndpoints; apiKey: string }) {
  const http = endpoints.httpUrl
  const env = http
    ? `OTEL_EXPORTER_OTLP_ENDPOINT=${http}\nOTEL_EXPORTER_OTLP_PROTOCOL=http/protobuf\nOTEL_EXPORTER_OTLP_HEADERS=x-api-key=${apiKey}`
    : `OTEL_EXPORTER_OTLP_ENDPOINT=${endpoints.grpcUrl}\nOTEL_EXPORTER_OTLP_PROTOCOL=grpc\nOTEL_EXPORTER_OTLP_HEADERS=x-api-key=${apiKey}`

  // The exporter's settings, indented by `pad`.
  const exporter = (signal: string, pad: string) =>
    (http
      ? [`o.Endpoint = new Uri("${http}/v1/${signal}");`, "o.Protocol = OtlpExportProtocol.HttpProtobuf;"]
      : [`o.Endpoint = new Uri("${endpoints.grpcUrl}");`, "o.Protocol = OtlpExportProtocol.Grpc;"]
    )
      .concat(`o.Headers = "x-api-key=${apiKey}";`)
      .map((line) => pad + line)
      .join("\n")
  const lines = [
    "// Packages: OpenTelemetry.Extensions.Hosting, OpenTelemetry.Exporter.OpenTelemetryProtocol,",
    "// OpenTelemetry.Instrumentation.AspNetCore",
    "builder.Services.AddOpenTelemetry()",
    '    .ConfigureResource(r => r.AddService("orders-api"))',
  ]
  if (endpoints.acceptTraces) {
    lines.push("    .WithTracing(t => t", "        .AddAspNetCoreInstrumentation()", "        .AddOtlpExporter(o =>", "        {", exporter("traces", "            "), "        }))")
  }
  if (endpoints.acceptLogs) {
    lines.push("    .WithLogging(l => l.AddOtlpExporter(o =>", "    {", exporter("logs", "        "), "    }))")
  }
  const dotnet = lines.join("\n") + ";"

  return (
    <>
      <Snippet title="Any language: OpenTelemetry's environment variables" code={env} />
      <Snippet title=".NET, in code (Program.cs)" code={dotnet} />
    </>
  )
}

function Frontend({ endpoints, apiKey }: { endpoints: CollectorEndpoints; apiKey: string }) {
  if (!endpoints.httpUrl || !endpoints.acceptTraces) {
    return <p className="text-xs text-[var(--text-muted)]">A browser sends traces over HTTP, which this collector doesn't accept.</p>
  }

  const code = `// npm i @opentelemetry/sdk-trace-web @opentelemetry/exporter-trace-otlp-http @opentelemetry/resources
import { WebTracerProvider, BatchSpanProcessor } from "@opentelemetry/sdk-trace-web"
import { OTLPTraceExporter } from "@opentelemetry/exporter-trace-otlp-http"
import { resourceFromAttributes } from "@opentelemetry/resources"

const provider = new WebTracerProvider({
  resource: resourceFromAttributes({ "service.name": "web-app" }),
  spanProcessors: [
    new BatchSpanProcessor(
      new OTLPTraceExporter({
        url: "${endpoints.httpUrl}/v1/traces",
        headers: { "x-api-key": "${apiKey}" },
      }),
    ),
  ],
})
provider.register()`

  return (
    <>
      <Snippet title="JavaScript in the browser" code={code} />
      <p className="text-[11px] text-[var(--text-dim)]">
        Use a frontend key whose sites include the page's site: the collector refuses it from anywhere else, and only answers the browser's CORS check for
        those sites. Anyone can read a key in a page, so keep its rate limit low.
      </p>
    </>
  )
}

function Address({ label, value }: { label: string; value: string }) {
  return (
    <>
      <dt className="text-[var(--text-dim)]">{label}</dt>
      <dd className="flex min-w-0 items-center gap-2">
        <code className="min-w-0 truncate font-mono text-[var(--text)]">{value}</code>
        <CopyButton value={value} label={`Copy ${label}`} />
      </dd>
    </>
  )
}

function Snippet({ title, code }: { title: string; code: string }) {
  return (
    <div className="overflow-hidden rounded-lg border border-[var(--border)]">
      <div className="flex items-center justify-between border-b border-[var(--border)] bg-[var(--hover)] px-3 py-1.5 text-[11px] text-[var(--text-muted)]">
        {title}
        <CopyButton value={code} label="Copy" showLabel />
      </div>
      <pre className="overflow-x-auto bg-[var(--subtle)] px-3 py-2.5 font-mono text-xs text-[var(--text)]">{code}</pre>
    </div>
  )
}

function TabButton({ active, onClick, children }: { active: boolean; onClick: () => void; children: React.ReactNode }) {
  return (
    <button
      type="button"
      role="tab"
      aria-selected={active}
      onClick={onClick}
      className={`flex h-7 items-center gap-1.5 rounded-md px-2.5 text-xs ${
        active ? "bg-[var(--accent)]/12 font-medium text-[var(--accent)]" : "text-[var(--text-muted)] hover:bg-[var(--hover)]"
      }`}
    >
      {children}
    </button>
  )
}

import { useState } from "react"
import { Link } from "react-router-dom"
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query"
import { CircleCheck, CircleX, FlaskConical, Gauge, Send, Globe, KeyRound, Pencil, Plus, Server, Trash2, TriangleAlert } from "lucide-react"
import {
  createApiKey,
  deleteApiKey,
  errorMessage,
  getApiKeys,
  getCollector,
  testCollector,
  updateApiKey,
  type ApiKey,
  type ApiKeySettings,
  type CreatedApiKey,
  type Signal,
} from "@/lib/api"
import { AdminOnly } from "@/components/AdminOnly"
import { useAuth } from "@/components/AuthGate"
import { CopyButton } from "@/components/CopyButton"
import { HowToSend } from "@/components/HowToSend"
import { EmptyState, Loading, Panel } from "@/components/Panel"
import { PageHeader } from "@/components/PageHeader"
import { Button } from "@/components/ui"
import { formatRelative } from "@/lib/format"

export function ApiKeys() {
  return (
    <div className="flex flex-col gap-4">
      <PageHeader
        title="API keys"
        subtitle="Keys that apps sending telemetry to the PowerTraces collector present, as x-api-key or Authorization: Bearer. Each store keeps its own: the collector writes to a store only with one of its keys. A key for a web app's frontend is limited to its sites, to what it may send, and to a rate."
      />
      <AdminOnly what="API keys">
        <ApiKeysContent />
      </AdminOnly>
    </div>
  )
}

function ApiKeysContent() {
  const queryClient = useQueryClient()
  const [name, setName] = useState("")
  const [form, setForm] = useState<SettingsForm>(serverForm)
  const [created, setCreated] = useState<CreatedApiKey | null>(null)
  const [editing, setEditing] = useState<string | null>(null)
  const { session } = useAuth()
  // A new key is tested at once: a test span (or log) goes through the collector with it, as from
  // another app, so the key and the collector are both checked.
  const collector = useQuery({ queryKey: ["admin-collector"], queryFn: getCollector, enabled: !!session?.canTestCollector })
  const test = useMutation({ mutationFn: (key: CreatedApiKey) => testCollector(key.secret, firstSignal(key)) })
  const { data: keys, isLoading, error } = useQuery({ queryKey: ["admin-api-keys"], queryFn: getApiKeys })

  const refresh = () => queryClient.invalidateQueries({ queryKey: ["admin-api-keys"] })
  const add = useMutation({
    mutationFn: () => createApiKey(name.trim(), toSettings(form)),
    onSuccess: (key) => {
      setName("")
      setForm(serverForm)
      setCreated(key)
      if (session?.canTestCollector) test.mutate(key)
      else test.reset()
      refresh()
    },
  })
  const remove = useMutation({ mutationFn: deleteApiKey, onSuccess: refresh })
  const problem = formProblem(form)

  return (
    <>
      {collector.data && (
        <Panel title="How to send" subtitle={`To the ${collector.data.database} store`} icon={Send}>
          <div className="border-t border-[var(--border)] p-4">
            <HowToSend endpoints={collector.data.endpoints} />
          </div>
        </Panel>
      )}

      <Panel title="Create a key" icon={Plus}>
        <form
          className="flex flex-col gap-3 border-t border-[var(--border)] p-4"
          onSubmit={(e) => {
            e.preventDefault()
            if (name.trim() && !problem) add.mutate()
          }}
        >
          <div className="flex flex-wrap items-center gap-2">
            <input
              value={name}
              onChange={(e) => setName(e.target.value)}
              placeholder="Name, e.g. the app that sends with it"
              aria-label="Key name"
              className="control min-w-[240px] flex-1"
            />
            <Button type="submit" variant="primary" disabled={!name.trim() || !!problem || add.isPending}>
              <KeyRound size={13} /> Create key
            </Button>
          </div>
          <SettingsFields form={form} onChange={setForm} />
          {add.isError && (
            <p role="alert" className="text-xs text-[var(--error)]">
              {errorMessage(add.error)}
            </p>
          )}
        </form>
        {created && (
          <div className="border-t border-[var(--border)] bg-[var(--warn)]/8 p-4">
            <p className="mb-2 flex items-center gap-2 text-xs font-medium text-[var(--warn)]">
              <TriangleAlert size={14} /> Copy the key for “{created.key.name}” now: it isn't shown again.
            </p>
            <div className="flex items-center gap-2 rounded-lg border border-[var(--border)] bg-[var(--input-bg)] px-3 py-2">
              <code className="min-w-0 flex-1 font-mono text-[13px] break-all text-[var(--text)]" data-testid="new-api-key">
                {created.secret}
              </code>
              <CopyButton value={created.secret} label="Copy key" showLabel />
            </div>
            {collector.data ? (
              <div className="mt-3">
                <HowToSend endpoints={collector.data.endpoints} apiKey={created.secret} only={created.key.frontend ? "frontend" : "backend"} />
              </div>
            ) : (
              <p className="mt-2 text-[11px] text-[var(--text-dim)]">
                On the sending app: <code className="font-mono">OTEL_EXPORTER_OTLP_HEADERS=x-api-key={created.secret.slice(0, 10)}…</code>
              </p>
            )}
            {session?.canTestCollector && (
              <div className="mt-3">
                {test.isPending ? (
                  <p className="flex items-center gap-2 text-xs text-[var(--text-muted)]">
                    <FlaskConical size={14} /> Testing the key with the collector…
                  </p>
                ) : test.isError ? (
                  <TestOutcome ok={false} message={errorMessage(test.error)} />
                ) : test.data ? (
                  <TestOutcome {...test.data} />
                ) : null}
              </div>
            )}
            <div className="mt-3 flex gap-2">
              {session?.canTestCollector && (
                <Button size="sm" onClick={() => test.mutate(created)} disabled={test.isPending}>
                  <FlaskConical size={13} /> Test again
                </Button>
              )}
              <Button
                size="sm"
                variant="ghost"
                onClick={() => {
                  setCreated(null)
                  test.reset()
                }}
              >
                Done
              </Button>
            </div>
          </div>
        )}
      </Panel>

      <Panel title="Keys" subtitle={keys ? `${keys.length} key${keys.length === 1 ? "" : "s"}` : undefined} icon={KeyRound}>
        {isLoading ? (
          <Loading />
        ) : error ? (
          <EmptyState label="Couldn't load the keys." hint={errorMessage(error)} icon={KeyRound} />
        ) : !keys?.length ? (
          <EmptyState
            label="No keys added here yet."
            hint="Without a key, the collector writes nothing to this store: add one for each app that sends here. The app's own exporter doesn't need one."
            icon={KeyRound}
          />
        ) : (
          <ul className="border-t border-[var(--border)]">
            {keys.map((key) => (
              <li key={key.id} className="flex flex-wrap items-center gap-3 border-b border-[var(--border)] px-4 py-3 last:border-0 hover:bg-[var(--hover)]">
                <span className="flex h-8 w-8 shrink-0 items-center justify-center rounded-lg bg-[var(--accent)]/12 text-[var(--accent)]">
                  {key.frontend ? <Globe size={14} /> : <Server size={14} />}
                </span>
                <span className="min-w-0 flex-1">
                  <span className="block truncate text-[13px] font-medium text-[var(--text)]">
                    {key.name}
                    <span className="ml-2 rounded bg-[var(--hover)] px-1.5 py-0.5 text-[10px] font-normal text-[var(--text-dim)]">
                      {key.frontend ? "Frontend" : "Server"}
                    </span>
                  </span>
                  <span className="text-[11px] text-[var(--text-dim)]">
                    <code className="font-mono">{key.prefix}…</code> · created {formatRelative(key.createdAt)}
                    {key.createdBy ? ` by ${key.createdBy}` : ""}
                  </span>
                  <span className="mt-0.5 flex flex-wrap items-center gap-x-3 gap-y-0.5 text-[11px] text-[var(--text-dim)]">
                    {key.frontend && (
                      <span className="flex items-center gap-1">
                        <Globe size={11} /> {key.hosts.join(", ")} · {key.signals.join(" and ")}
                      </span>
                    )}
                    <span className="flex items-center gap-1">
                      <Gauge size={11} /> {key.requestsPerMinute ? `${key.requestsPerMinute} requests a minute` : "No rate limit"}
                    </span>
                  </span>
                </span>
                <Button variant="ghost" size="sm" onClick={() => setEditing(editing === key.id ? null : key.id)}>
                  <Pencil size={13} /> Edit
                </Button>
                <Button
                  variant="danger"
                  size="sm"
                  onClick={() => {
                    if (window.confirm(`Revoke “${key.name}”? Apps sending with it are refused from now on.`)) remove.mutate(key.id)
                  }}
                  disabled={remove.isPending}
                >
                  <Trash2 size={13} /> Revoke
                </Button>
                {editing === key.id && <EditKey apiKey={key} onDone={() => setEditing(null)} />}
              </li>
            ))}
          </ul>
        )}
      </Panel>
    </>
  )
}

/** What a key can send first: a frontend key may be limited to logs. */
const firstSignal = (key: CreatedApiKey): Signal => (key.key.frontend ? (key.key.signals[0] ?? "traces") : "traces")

/** The result of sending a test through the collector with a new key. */
function TestOutcome({ ok, message, statusCode, url, traceId }: { ok: boolean; message: string; statusCode?: number | null; url?: string | null; traceId?: string | null }) {
  return (
    <div
      role="status"
      data-testid="collector-test-result"
      className={
        ok
          ? "flex items-start gap-2 rounded-lg bg-[var(--success)]/10 px-3 py-2 text-xs text-[var(--success)]"
          : "flex items-start gap-2 rounded-lg bg-[var(--error)]/10 px-3 py-2 text-xs text-[var(--error)]"
      }
    >
      {ok ? <CircleCheck size={14} className="mt-px shrink-0" /> : <CircleX size={14} className="mt-px shrink-0" />}
      <span className="min-w-0">
        {ok ? "Tested: the key works. " : "Test failed. "}
        {message}
        {url && (
          <span className="mt-1 block text-[11px] text-[var(--text-dim)]">
            {statusCode ? `${statusCode} from ` : "Sent to "}
            <code className="font-mono">{url}</code>
          </span>
        )}
        {traceId && (
          <Link to={`/traces/${traceId}`} className="mt-1 inline-block font-medium underline">
            Open the test trace
          </Link>
        )}
      </span>
    </div>
  )
}

/** The settings as typed: sites and the rate limit as text until they're sent. */
interface SettingsForm {
  frontend: boolean
  hosts: string
  signals: Signal[]
  rate: string
}

const defaultFrontendRate = "60"
const serverForm: SettingsForm = { frontend: false, hosts: "", signals: ["traces"], rate: "" }

function fromKey(key: ApiKey): SettingsForm {
  return {
    frontend: key.frontend,
    hosts: key.hosts.join(", "),
    signals: key.frontend ? key.signals : ["traces"],
    rate: key.requestsPerMinute ? String(key.requestsPerMinute) : key.frontend ? defaultFrontendRate : "",
  }
}

function toSettings(form: SettingsForm): ApiKeySettings {
  const rate = form.rate.trim() ? Number(form.rate.trim()) : null
  return form.frontend
    ? { frontend: true, hosts: parseHosts(form.hosts), signals: form.signals, requestsPerMinute: rate }
    : { frontend: false, hosts: [], signals: [], requestsPerMinute: rate }
}

/** What's missing before the form can be sent; the server checks the rest. */
function formProblem(form: SettingsForm): string | null {
  const rate = form.rate.trim()
  if (rate && !(Number.isInteger(Number(rate)) && Number(rate) >= 1)) return "The rate limit must be a whole number of requests a minute."
  if (!form.frontend) return null
  if (!parseHosts(form.hosts).length) return "A frontend key needs at least one site."
  if (!form.signals.length) return "Choose what the key may send."
  if (!rate) return "A frontend key needs a rate limit."
  return null
}

function parseHosts(value: string): string[] {
  return value
    .split(/[\s,]+/)
    .map((h) => h.trim())
    .filter(Boolean)
}

const signalLabels: Record<Signal, string> = { traces: "Traces", logs: "Logs" }

function SettingsFields({ form, onChange }: { form: SettingsForm; onChange: (form: SettingsForm) => void }) {
  const problem = formProblem(form)
  const toggleSignal = (signal: Signal, on: boolean) =>
    onChange({ ...form, signals: on ? [...form.signals.filter((s) => s !== signal), signal] : form.signals.filter((s) => s !== signal) })

  return (
    <div className="flex flex-col gap-2 text-[13px]">
      <div className="flex flex-wrap items-center gap-4">
        <label className="flex items-center gap-2">
          <input
            type="radio"
            checked={!form.frontend}
            onChange={() => onChange({ ...form, frontend: false })}
            className="accent-[var(--accent)]"
          />
          <Server size={13} /> Server
        </label>
        <label className="flex items-center gap-2">
          <input
            type="radio"
            checked={form.frontend}
            onChange={() => onChange({ ...form, frontend: true, rate: form.rate || defaultFrontendRate })}
            className="accent-[var(--accent)]"
          />
          <Globe size={13} /> Frontend (web app in the browser)
        </label>
      </div>

      {form.frontend && (
        <>
          <input
            value={form.hosts}
            onChange={(e) => onChange({ ...form, hosts: e.target.value })}
            placeholder="Sites, e.g. app.example.com, localhost:5173, *.example.com"
            aria-label="Sites the key may be used from"
            className="control"
          />
          <div className="flex flex-wrap items-center gap-4">
            <span className="text-[var(--text-dim)]">May send:</span>
            {(Object.keys(signalLabels) as Signal[]).map((signal) => (
              <label key={signal} className="flex items-center gap-2">
                <input
                  type="checkbox"
                  checked={form.signals.includes(signal)}
                  onChange={(e) => toggleSignal(signal, e.target.checked)}
                  className="accent-[var(--accent)]"
                />
                {signalLabels[signal]}
              </label>
            ))}
          </div>
        </>
      )}

      <label className="flex flex-wrap items-center gap-2">
        <Gauge size={13} className="text-[var(--text-dim)]" />
        <span className="text-[var(--text-dim)]">Rate limit:</span>
        <input
          value={form.rate}
          onChange={(e) => onChange({ ...form, rate: e.target.value })}
          inputMode="numeric"
          placeholder={form.frontend ? defaultFrontendRate : "none"}
          aria-label="Requests a minute"
          className="control w-24"
        />
        <span className="text-[var(--text-dim)]">requests a minute{form.frontend ? "" : " (empty: no limit)"}</span>
      </label>

      <p className="text-[11px] text-[var(--text-dim)]">{form.frontend ? frontendHint : serverHint}</p>
      {problem && <p className="text-[11px] text-[var(--warn)]">{problem}</p>}
    </div>
  )
}

const serverHint = "A server key is accepted from any sender and may send everything. Keep it out of web pages."
const frontendHint =
  "Anyone can read a frontend key out of the page, so it's accepted only from these sites (the browser's Origin), only for what it may send, and only up to its rate limit, counted on each server. The collector also answers these sites' CORS requests. Sites: host or host:port, or *.example.com for subdomains, separated by commas."

function EditKey({ apiKey, onDone }: { apiKey: ApiKey; onDone: () => void }) {
  const queryClient = useQueryClient()
  const [form, setForm] = useState(() => fromKey(apiKey))
  const save = useMutation({
    mutationFn: () => updateApiKey(apiKey.id, toSettings(form)),
    onSuccess: () => {
      queryClient.invalidateQueries({ queryKey: ["admin-api-keys"] })
      onDone()
    },
  })

  return (
    <form
      className="flex w-full flex-col gap-2 pl-11"
      onSubmit={(e) => {
        e.preventDefault()
        if (!formProblem(form)) save.mutate()
      }}
    >
      <SettingsFields form={form} onChange={setForm} />
      <div className="flex items-center gap-2">
        <Button type="submit" size="sm" variant="primary" disabled={!!formProblem(form) || save.isPending}>
          Save
        </Button>
        <Button type="button" size="sm" variant="ghost" onClick={onDone}>
          Cancel
        </Button>
      </div>
      {save.isError && (
        <p role="alert" className="text-xs text-[var(--error)]">
          {errorMessage(save.error)}
        </p>
      )}
    </form>
  )
}

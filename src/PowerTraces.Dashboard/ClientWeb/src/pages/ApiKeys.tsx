import { useState } from "react"
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query"
import { Globe, KeyRound, Pencil, Plus, Trash2, TriangleAlert } from "lucide-react"
import { createApiKey, deleteApiKey, errorMessage, getApiKeys, setApiKeyHosts, type ApiKey, type CreatedApiKey } from "@/lib/api"
import { AdminOnly } from "@/components/AdminOnly"
import { CopyButton } from "@/components/CopyButton"
import { EmptyState, Loading, Panel } from "@/components/Panel"
import { PageHeader } from "@/components/PageHeader"
import { Button } from "@/components/ui"
import { formatRelative } from "@/lib/format"

export function ApiKeys() {
  return (
    <div className="flex flex-col gap-4">
      <PageHeader
        title="API keys"
        subtitle="Keys that apps sending telemetry to the PowerTraces collector present, as x-api-key or Authorization: Bearer. Once there's a key, the collector refuses data without a valid one. A key for a web app's frontend can be limited to its sites."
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
  const [hosts, setHosts] = useState("")
  const [created, setCreated] = useState<CreatedApiKey | null>(null)
  const { data: keys, isLoading, error } = useQuery({ queryKey: ["admin-api-keys"], queryFn: getApiKeys })

  const refresh = () => queryClient.invalidateQueries({ queryKey: ["admin-api-keys"] })
  const add = useMutation({
    mutationFn: () => createApiKey(name.trim(), parseHosts(hosts)),
    onSuccess: (key) => {
      setName("")
      setHosts("")
      setCreated(key)
      refresh()
    },
  })
  const remove = useMutation({ mutationFn: deleteApiKey, onSuccess: refresh })
  const [editing, setEditing] = useState<string | null>(null)

  return (
    <>
      <Panel title="Create a key" icon={Plus}>
        <form
          className="flex flex-wrap items-center gap-2 border-t border-[var(--border)] p-4"
          onSubmit={(e) => {
            e.preventDefault()
            if (name.trim()) add.mutate()
          }}
        >
          <input
            value={name}
            onChange={(e) => setName(e.target.value)}
            placeholder="Name, e.g. the app that sends with it"
            aria-label="Key name"
            className="control min-w-[240px] flex-1"
          />
          <input
            value={hosts}
            onChange={(e) => setHosts(e.target.value)}
            placeholder="Sites (optional), e.g. app.example.com, localhost:5173"
            aria-label="Sites the key may be used from"
            className="control min-w-[240px] flex-1"
          />
          <Button type="submit" variant="primary" disabled={!name.trim() || add.isPending}>
            <KeyRound size={13} /> Create key
          </Button>
          <p className="w-full text-[11px] text-[var(--text-dim)]">{hostsHint}</p>
          {add.isError && (
            <p role="alert" className="w-full text-xs text-[var(--error)]">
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
            <p className="mt-2 text-[11px] text-[var(--text-dim)]">
              On the sending app: <code className="font-mono">OTEL_EXPORTER_OTLP_HEADERS=x-api-key={created.secret.slice(0, 10)}…</code>
            </p>
            <Button className="mt-3" size="sm" variant="ghost" onClick={() => setCreated(null)}>
              Done
            </Button>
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
            hint="Without any key, here or in the app's settings (PowerTraces:Collector:ApiKeys), the collector accepts telemetry from anyone who can reach it. Keys in the settings still work, and aren't listed here."
            icon={KeyRound}
          />
        ) : (
          <ul className="border-t border-[var(--border)]">
            {keys.map((key) => (
              <li key={key.id} className="flex flex-wrap items-center gap-3 border-b border-[var(--border)] px-4 py-3 last:border-0 hover:bg-[var(--hover)]">
                <span className="flex h-8 w-8 shrink-0 items-center justify-center rounded-lg bg-[var(--accent)]/12 text-[var(--accent)]">
                  <KeyRound size={14} />
                </span>
                <span className="min-w-0 flex-1">
                  <span className="block truncate text-[13px] font-medium text-[var(--text)]">{key.name}</span>
                  <span className="text-[11px] text-[var(--text-dim)]">
                    <code className="font-mono">{key.prefix}…</code> · created {formatRelative(key.createdAt)}
                    {key.createdBy ? ` by ${key.createdBy}` : ""}
                  </span>
                  <span className="mt-0.5 flex items-center gap-1 text-[11px] text-[var(--text-dim)]">
                    <Globe size={11} />
                    {key.hosts.length ? `Only from ${key.hosts.join(", ")}` : "Any sender"}
                  </span>
                </span>
                <Button variant="ghost" size="sm" onClick={() => setEditing(editing === key.id ? null : key.id)}>
                  <Pencil size={13} /> Sites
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
                {editing === key.id && <EditHosts apiKey={key} onDone={() => setEditing(null)} />}
              </li>
            ))}
          </ul>
        )}
      </Panel>
    </>
  )
}

const hostsHint =
  "Sites: for a key used from a web app's frontend. The collector then accepts the key only from those sites (the browser's Origin), and answers their browsers' CORS requests. Use host or host:port, or *.example.com for subdomains; separate with commas. Empty: any sender, for servers."

function parseHosts(value: string): string[] {
  return value
    .split(/[\s,]+/)
    .map((h) => h.trim())
    .filter(Boolean)
}

function EditHosts({ apiKey, onDone }: { apiKey: ApiKey; onDone: () => void }) {
  const queryClient = useQueryClient()
  const [value, setValue] = useState(apiKey.hosts.join(", "))
  const save = useMutation({
    mutationFn: () => setApiKeyHosts(apiKey.id, parseHosts(value)),
    onSuccess: () => {
      queryClient.invalidateQueries({ queryKey: ["admin-api-keys"] })
      onDone()
    },
  })

  return (
    <form
      className="flex w-full flex-wrap items-center gap-2 pl-11"
      onSubmit={(e) => {
        e.preventDefault()
        save.mutate()
      }}
    >
      <input
        value={value}
        onChange={(e) => setValue(e.target.value)}
        placeholder="Empty: any sender"
        aria-label={`Sites for “${apiKey.name}”`}
        className="control min-w-[240px] flex-1"
        autoFocus
      />
      <Button type="submit" size="sm" variant="primary" disabled={save.isPending}>
        Save
      </Button>
      <Button type="button" size="sm" variant="ghost" onClick={onDone}>
        Cancel
      </Button>
      {save.isError && (
        <p role="alert" className="w-full text-xs text-[var(--error)]">
          {errorMessage(save.error)}
        </p>
      )}
    </form>
  )
}

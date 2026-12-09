import type { ReactNode } from "react"
import { Database, ShieldAlert } from "lucide-react"
import { useAuth } from "@/components/AuthGate"
import { EmptyState, Panel } from "@/components/Panel"
import { useSources } from "@/components/SourceGate"

/** Renders its page for admins when the active store keeps users and API keys, under a note
 * naming that store; otherwise says why not. `what` names what the page manages ("Users"). */
export function AdminOnly({ what, children }: { what: string; children: ReactNode }) {
  const { session } = useAuth()
  const { sources, current } = useSources()
  const store = current ?? sources[0] ?? null

  if (!session?.isAdmin) {
    return (
      <Panel>
        <EmptyState label="Only an admin can open this page." hint="Admins are the accounts in the app's settings." icon={ShieldAlert} />
      </Panel>
    )
  }

  if (!store?.keepsAccounts) {
    return (
      <Panel>
        <EmptyState
          label={`${what} can't be managed here.`}
          hint={store ? `The ${store.name} database has no Settings table to keep them in.` : undefined}
          icon={ShieldAlert}
        />
      </Panel>
    )
  }

  return (
    <>
      {sources.length > 1 && (
        <p className="flex items-start gap-2 rounded-lg bg-[var(--info)]/10 px-3 py-2 text-xs text-[var(--info)]">
          <Database size={14} className="mt-px shrink-0" />
          <span>
            {what} of the <strong>{store.name}</strong> store. Each store keeps its own: pick another in the sidebar to manage those.
          </span>
        </p>
      )}
      {children}
    </>
  )
}

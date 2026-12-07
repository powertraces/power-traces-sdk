import type { ReactNode } from "react"
import { Database, ShieldAlert, TriangleAlert } from "lucide-react"
import { useAuth } from "@/components/AuthGate"
import { EmptyState, Panel } from "@/components/Panel"

/** Renders its page for admins whose users and API keys a store keeps, under a note saying which
 * store that is; otherwise says why not. `what` names what the page manages ("Users"). */
export function AdminOnly({ what, children }: { what: string; children: ReactNode }) {
  const { session } = useAuth()
  if (!session?.isAdmin) {
    return (
      <Panel>
        <EmptyState label="Only an admin can open this page." hint="Admins are the accounts in the app's settings." icon={ShieldAlert} />
      </Panel>
    )
  }

  if (!session.canManageAccounts) {
    return (
      <Panel>
        <EmptyState label="Users and API keys can't be managed here." hint={session.accountsProblem ?? undefined} icon={ShieldAlert} />
      </Panel>
    )
  }

  return (
    <>
      <AccountStoreHint what={what} />
      {children}
    </>
  )
}

function AccountStoreHint({ what }: { what: string }) {
  const { session } = useAuth()
  const store = session?.accountStore
  if (!store) return null

  const unchosen = (session?.storeCount ?? 0) > 1 && !session?.accountStoreChosen
  return (
    <p
      className={
        unchosen
          ? "flex items-start gap-2 rounded-lg bg-[var(--warn)]/10 px-3 py-2 text-xs text-[var(--warn)]"
          : "flex items-start gap-2 rounded-lg bg-[var(--info)]/10 px-3 py-2 text-xs text-[var(--info)]"
      }
    >
      {unchosen ? <TriangleAlert size={14} className="mt-px shrink-0" /> : <Database size={14} className="mt-px shrink-0" />}
      <span>
        {what} are kept in the <strong>{store}</strong> store
        {unchosen ? (
          <>
            {" "}
            only because it's the first of {session?.storeCount}. Choose where they're kept with <code className="font-mono">PowerTraces:Dashboard:Security:AccountStore</code> (and the
            collector's <code className="font-mono">ApiKeyStore</code> if it runs in another app); moving them to another store later starts from an empty list.
          </>
        ) : (
          <>{(session?.storeCount ?? 0) > 1 ? ", whichever source is picked in the sidebar." : "."}</>
        )}
      </span>
    </p>
  )
}

import type { ReactNode } from "react"
import { ShieldAlert } from "lucide-react"
import { useAuth } from "@/components/AuthGate"
import { EmptyState, Panel } from "@/components/Panel"

/** Renders its page for admins whose users and API keys a store keeps; otherwise says why not. */
export function AdminOnly({ children }: { children: ReactNode }) {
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

  return <>{children}</>
}

import { useState } from "react"
import { useMutation } from "@tanstack/react-query"
import { KeyRound } from "lucide-react"
import { changeOwnPassword, errorMessage } from "@/lib/api"
import { useAuth } from "@/components/AuthGate"
import { EmptyState, Panel } from "@/components/Panel"
import { PageHeader } from "@/components/PageHeader"
import { Button } from "@/components/ui"

const MIN_PASSWORD = 8

/** A user added on the dashboard sets their own password; admins' passwords are in the settings. */
export function Account() {
  const { session } = useAuth()
  const [current, setCurrent] = useState("")
  const [next, setNext] = useState("")
  const [repeat, setRepeat] = useState("")
  const change = useMutation({
    mutationFn: () => changeOwnPassword(current, next),
    onSuccess: () => {
      setCurrent("")
      setNext("")
      setRepeat("")
    },
  })

  return (
    <div className="flex flex-col gap-4">
      <PageHeader title="Account" subtitle={session ? `Signed in as ${session.username}.` : undefined} />
      {!session?.canChangePassword ? (
        <Panel>
          <EmptyState label="This account's password is set in the app's settings." icon={KeyRound} />
        </Panel>
      ) : (
        <Panel title="Change password" subtitle="Your other sign-ins end; this one stays signed in." icon={KeyRound}>
          <div className="border-t border-[var(--border)]">
          <form
            className="flex max-w-md flex-col gap-3 p-4"
            onSubmit={(e) => {
              e.preventDefault()
              change.mutate()
            }}
          >
            <input type="password" className="control" placeholder="Current password" aria-label="Current password" autoComplete="current-password" value={current} onChange={(e) => setCurrent(e.target.value)} />
            <input type="password" className="control" placeholder={`New password (at least ${MIN_PASSWORD} characters)`} aria-label="New password" autoComplete="new-password" value={next} onChange={(e) => setNext(e.target.value)} />
            <input type="password" className="control" placeholder="New password again" aria-label="New password again" autoComplete="new-password" value={repeat} onChange={(e) => setRepeat(e.target.value)} />
            {repeat && next !== repeat && <p className="text-xs text-[var(--error)]">The new passwords don't match.</p>}
            {change.isError && (
              <p role="alert" className="text-xs text-[var(--error)]">
                {errorMessage(change.error)}
              </p>
            )}
            {change.isSuccess && <p className="text-xs text-[var(--success)]">Password changed.</p>}
            <div>
              <Button type="submit" variant="primary" disabled={!current || next.length < MIN_PASSWORD || next !== repeat || change.isPending}>
                Change password
              </Button>
            </div>
          </form>
          </div>
        </Panel>
      )}
    </div>
  )
}

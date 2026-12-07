import { useState } from "react"
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query"
import { KeyRound, ShieldCheck, Trash2, UserPlus, Users as UsersIcon } from "lucide-react"
import { createUser, deleteUser, errorMessage, getUsers, setUserPassword } from "@/lib/api"
import { AdminOnly } from "@/components/AdminOnly"
import { EmptyState, Loading, Panel } from "@/components/Panel"
import { PageHeader } from "@/components/PageHeader"
import { Button } from "@/components/ui"
import { formatRelative } from "@/lib/format"

const MIN_PASSWORD = 8

export function Users() {
  return (
    <div className="flex flex-col gap-4">
      <PageHeader
        title="Users"
        subtitle="People who can sign in to this dashboard. Users see everything the dashboard shows; only admins, from the app's settings, manage users and API keys."
      />
      <AdminOnly what="Users">
        <UsersContent />
      </AdminOnly>
    </div>
  )
}

function UsersContent() {
  const queryClient = useQueryClient()
  const [username, setUsername] = useState("")
  const [password, setPassword] = useState("")
  const [resetting, setResetting] = useState<string | null>(null)
  const [newPassword, setNewPassword] = useState("")
  const { data, isLoading, error } = useQuery({ queryKey: ["admin-users"], queryFn: getUsers })

  const refresh = () => queryClient.invalidateQueries({ queryKey: ["admin-users"] })
  const add = useMutation({
    mutationFn: () => createUser(username.trim(), password),
    onSuccess: () => {
      setUsername("")
      setPassword("")
      refresh()
    },
  })
  const reset = useMutation({
    mutationFn: ({ name, value }: { name: string; value: string }) => setUserPassword(name, value),
    onSuccess: () => {
      setResetting(null)
      setNewPassword("")
    },
  })
  const remove = useMutation({ mutationFn: deleteUser, onSuccess: refresh })

  return (
    <>
      <Panel title="Add a user" icon={UserPlus}>
        <form
          className="flex flex-wrap items-center gap-2 border-t border-[var(--border)] p-4"
          onSubmit={(e) => {
            e.preventDefault()
            add.mutate()
          }}
        >
          <input
            value={username}
            onChange={(e) => setUsername(e.target.value)}
            placeholder="User name"
            aria-label="User name"
            autoComplete="off"
            className="control min-w-[200px] flex-1"
          />
          <input
            type="password"
            value={password}
            onChange={(e) => setPassword(e.target.value)}
            placeholder={`Password (at least ${MIN_PASSWORD} characters)`}
            aria-label="Password"
            autoComplete="new-password"
            className="control min-w-[240px] flex-1"
          />
          <Button type="submit" variant="primary" disabled={!username.trim() || password.length < MIN_PASSWORD || add.isPending}>
            <UserPlus size={13} /> Add user
          </Button>
          {add.isError && (
            <p role="alert" className="w-full text-xs text-[var(--error)]">
              {errorMessage(add.error)}
            </p>
          )}
        </form>
      </Panel>

      <Panel
        title="Accounts"
        subtitle={data ? `${data.admins.length + data.users.length} account${data.admins.length + data.users.length === 1 ? "" : "s"}` : undefined}
        icon={UsersIcon}
      >
        {isLoading ? (
          <Loading />
        ) : error ? (
          <EmptyState label="Couldn't load the users." hint={errorMessage(error)} icon={UsersIcon} />
        ) : (
          <ul className="border-t border-[var(--border)]">
            {data?.admins.map((name) => (
              <li key={`admin:${name}`} className="flex items-center gap-3 border-b border-[var(--border)] px-4 py-3 last:border-0">
                <span className="flex h-8 w-8 shrink-0 items-center justify-center rounded-lg bg-[var(--accent)]/12 text-[var(--accent)]">
                  <ShieldCheck size={14} />
                </span>
                <span className="min-w-0 flex-1">
                  <span className="block truncate text-[13px] font-medium text-[var(--text)]">{name}</span>
                  <span className="text-[11px] text-[var(--text-dim)]">Admin · set in the app's settings</span>
                </span>
              </li>
            ))}
            {data?.users.map((user) => (
              <li key={user.username} className="border-b border-[var(--border)] px-4 py-3 last:border-0 hover:bg-[var(--hover)]">
                <div className="flex items-center gap-3">
                  <span className="flex h-8 w-8 shrink-0 items-center justify-center rounded-lg bg-[var(--hover-strong)] text-[var(--text-muted)]">
                    <UsersIcon size={14} />
                  </span>
                  <span className="min-w-0 flex-1">
                    <span className="block truncate text-[13px] font-medium text-[var(--text)]">{user.username}</span>
                    <span className="text-[11px] text-[var(--text-dim)]">
                      User · added {formatRelative(user.createdAt)}
                      {user.createdBy ? ` by ${user.createdBy}` : ""}
                    </span>
                  </span>
                  <Button
                    size="sm"
                    onClick={() => {
                      setResetting(resetting === user.username ? null : user.username)
                      setNewPassword("")
                      reset.reset()
                    }}
                    title="Set a new password; the user is signed out everywhere"
                  >
                    <KeyRound size={13} /> Set password
                  </Button>
                  <Button
                    variant="danger"
                    size="sm"
                    onClick={() => {
                      if (window.confirm(`Delete ${user.username}? They're signed out at once.`)) remove.mutate(user.username)
                    }}
                    disabled={remove.isPending}
                  >
                    <Trash2 size={13} /> Delete
                  </Button>
                </div>
                {resetting === user.username && (
                  <form
                    className="mt-3 flex flex-wrap items-center gap-2 pl-11"
                    onSubmit={(e) => {
                      e.preventDefault()
                      reset.mutate({ name: user.username, value: newPassword })
                    }}
                  >
                    <input
                      type="password"
                      autoFocus
                      value={newPassword}
                      onChange={(e) => setNewPassword(e.target.value)}
                      placeholder={`New password (at least ${MIN_PASSWORD} characters)`}
                      aria-label={`New password for ${user.username}`}
                      autoComplete="new-password"
                      className="control min-w-[240px] flex-1"
                    />
                    <Button type="submit" variant="primary" size="sm" disabled={newPassword.length < MIN_PASSWORD || reset.isPending}>
                      Save
                    </Button>
                    <Button type="button" variant="ghost" size="sm" onClick={() => setResetting(null)}>
                      Cancel
                    </Button>
                    {reset.isError && <p className="w-full text-xs text-[var(--error)]">{errorMessage(reset.error)}</p>}
                  </form>
                )}
              </li>
            ))}
            {data && data.users.length === 0 && (
              <li className="px-4 py-3 text-xs text-[var(--text-dim)]">No users added yet. Add one above to let someone sign in without an admin account.</li>
            )}
          </ul>
        )}
        {remove.isError && <p className="border-t border-[var(--border)] px-4 py-2 text-xs text-[var(--error)]">{errorMessage(remove.error)}</p>}
      </Panel>
    </>
  )
}

import { createContext, useContext, useEffect, useState, type FormEvent, type ReactNode } from "react"
import { useQueryClient } from "@tanstack/react-query"
import { isAxiosError } from "axios"
import { LockKeyhole } from "lucide-react"
import { getSession, login, logout, UNAUTHORIZED_EVENT, type Session } from "@/lib/api"
import { Button } from "@/components/ui"
import { Loading } from "@/components/Panel"

interface AuthState {
  /** Null when the mount has no login. */
  session: Session | null
  signOut: () => void
}

const AuthContext = createContext<AuthState>({ session: null, signOut: () => {} })

export const useAuth = () => useContext(AuthContext)

/** Shows the login form instead of the dashboard until the viewer has signed in, when the mount
 * has sign-in accounts (`__POWERTRACES_CONFIG__.login`); otherwise renders the dashboard as is. The
 * token itself lives in an HttpOnly cookie this script never sees. */
export function AuthGate({ children }: { children: ReactNode }) {
  const loginEnabled = window.__POWERTRACES_CONFIG__?.login === true
  const queryClient = useQueryClient()
  const [session, setSession] = useState<Session | null>(null)
  const [status, setStatus] = useState<"checking" | "signedOut" | "signedIn">(loginEnabled ? "checking" : "signedIn")
  const [notice, setNotice] = useState<string | null>(null)

  useEffect(() => {
    if (!loginEnabled) return
    let cancelled = false
    getSession()
      .then((s) => {
        if (cancelled) return
        setSession(s)
        setStatus("signedIn")
      })
      .catch(() => !cancelled && setStatus("signedOut"))
    return () => {
      cancelled = true
    }
  }, [loginEnabled])

  useEffect(() => {
    if (!loginEnabled) return
    const onUnauthorized = () => {
      setStatus((current) => {
        if (current === "signedIn") setNotice("Your session has ended. Sign in again to continue.")
        return "signedOut"
      })
      setSession(null)
      queryClient.clear()
    }
    window.addEventListener(UNAUTHORIZED_EVENT, onUnauthorized)
    return () => window.removeEventListener(UNAUTHORIZED_EVENT, onUnauthorized)
  }, [loginEnabled, queryClient])

  const signOut = () => {
    logout().finally(() => {
      setSession(null)
      setNotice(null)
      setStatus("signedOut")
      queryClient.clear()
    })
  }

  if (status === "checking") {
    return (
      <div className="flex h-screen items-center justify-center bg-[var(--bg)] text-[var(--text)]">
        <Loading label="Checking sign-in…" />
      </div>
    )
  }

  if (status === "signedOut") {
    return (
      <LoginForm
        notice={notice}
        onSignedIn={(s) => {
          setSession(s)
          setNotice(null)
          setStatus("signedIn")
        }}
      />
    )
  }

  return <AuthContext.Provider value={{ session, signOut }}>{children}</AuthContext.Provider>
}

function LoginForm({ notice, onSignedIn }: { notice: string | null; onSignedIn: (session: Session) => void }) {
  const title = window.__POWERTRACES_CONFIG__?.title ?? "PowerTraces"
  const [username, setUsername] = useState("")
  const [password, setPassword] = useState("")
  const [error, setError] = useState<string | null>(null)
  const [busy, setBusy] = useState(false)

  const submit = async (e: FormEvent) => {
    e.preventDefault()
    setBusy(true)
    setError(null)
    try {
      onSignedIn(await login(username, password))
    } catch (err) {
      setPassword("")
      if (isAxiosError(err) && err.response?.status === 429) {
        const seconds = Number(err.response.data?.retryAfterSeconds ?? err.response.headers["retry-after"])
        const minutes = Number.isFinite(seconds) ? Math.max(1, Math.ceil(seconds / 60)) : null
        setError(minutes ? `Too many failed attempts. Try again in ${minutes} minute${minutes === 1 ? "" : "s"}.` : "Too many failed attempts. Try again later.")
      } else if (isAxiosError(err) && err.response?.status === 401) {
        setError("Wrong user name or password.")
      } else {
        setError("Couldn't reach the server. Try again.")
      }
    } finally {
      setBusy(false)
    }
  }

  const inputClass =
    "h-[38px] w-full rounded-lg border border-[var(--border)] bg-[var(--input-bg)] px-3 text-[13px] text-[var(--text)] outline-none transition-colors focus:border-[var(--accent)]"

  return (
    <div className="flex min-h-screen items-center justify-center bg-[var(--bg)] px-4 text-[var(--text)]">
      <form onSubmit={submit} className="w-full max-w-sm rounded-xl border border-[var(--border)] bg-[var(--surface)] p-6 shadow-[var(--shadow-md)]">
        <div className="mb-5 flex items-center gap-3">
          <span className="flex h-9 w-9 items-center justify-center rounded-lg bg-[var(--accent)]/12 text-[var(--accent)]">
            <LockKeyhole size={18} />
          </span>
          <div>
            <h1 className="text-[15px] leading-tight font-semibold">{title}</h1>
            <p className="text-xs text-[var(--text-dim)]">Sign in to continue</p>
          </div>
        </div>

        {notice && !error && <p className="mb-4 rounded-lg bg-[var(--info)]/10 px-3 py-2 text-xs text-[var(--info)]">{notice}</p>}
        {error && (
          <p role="alert" className="mb-4 rounded-lg bg-[var(--error)]/10 px-3 py-2 text-xs text-[var(--error)]">
            {error}
          </p>
        )}

        <label className="mb-3 block">
          <span className="mb-1 block text-xs font-medium text-[var(--text-muted)]">User name</span>
          <input className={inputClass} autoComplete="username" autoFocus required value={username} onChange={(e) => setUsername(e.target.value)} />
        </label>
        <label className="mb-5 block">
          <span className="mb-1 block text-xs font-medium text-[var(--text-muted)]">Password</span>
          <input className={inputClass} type="password" autoComplete="current-password" required value={password} onChange={(e) => setPassword(e.target.value)} />
        </label>

        <Button type="submit" variant="primary" className="h-[38px] w-full" disabled={busy || !username || !password}>
          {busy ? "Signing in…" : "Sign in"}
        </Button>
      </form>
    </div>
  )
}

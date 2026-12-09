import { createContext, useContext, useEffect, useState, type ReactNode } from "react"
import { BrowserRouter } from "react-router-dom"
import { getSources, setApiSource, type DataSource } from "@/lib/api"
import { Loading } from "@/components/Panel"
import { ProblemList, useSetupProblems } from "@/components/SetupProblems"

const STORAGE_KEY = "powertraces.source"

interface SourceState {
  sources: DataSource[]
  /** Null when there's only one store (no picker, no "/s/{slug}" in the address). */
  current: DataSource | null
  /** Opens the dashboard on another store, on the same kind of page. */
  switchTo: (slug: string, currentPath: string) => void
}

const SourceContext = createContext<SourceState>({ sources: [], current: null, switchTo: () => {} })

export const useSources = () => useContext(SourceContext)

/** Finds out which stores the mount shows and which one this page is about, then renders the
 * app on it. With several stores the chosen one is part of the address
 * (`/otel/s/production/traces/…`), so a copied link opens on the same store; an address without
 * one (an older link, or the bare mount) opens the last store this browser used, or the first. */
export function SourceGate({ children }: { children: ReactNode }) {
  const mountBase = window.__POWERTRACES_BASE__ ?? ""
  const [state, setState] = useState<{ sources: DataSource[]; current: DataSource | null } | null>(null)
  const [noSources, setNoSources] = useState(false)
  const [failed, setFailed] = useState(false)

  useEffect(() => {
    let cancelled = false
    getSources()
      .then((sources) => {
        if (cancelled) return
        if (sources.length === 0) {
          setNoSources(true)
          return
        }

        if (sources.length <= 1) {
          // A link from when there were several stores: drop the store from the address.
          const stale = /^\/s\/[^/]+(\/.*)?$/.exec(window.location.pathname.slice(mountBase.length))
          if (stale) {
            window.history.replaceState(null, "", `${mountBase}${stale[1] ?? "/"}${window.location.search}${window.location.hash}`)
          }
          // Still the store's own API: a user may see only one store, and not the first.
          setApiSource(sources[0].slug)
          setState({ sources, current: null })
          return
        }

        const rest = window.location.pathname.slice(mountBase.length)
        const match = /^\/s\/([^/]+)(\/.*)?$/.exec(rest)
        let current = match ? sources.find((s) => s.slug === decodeURIComponent(match[1])) : undefined
        if (!current) {
          current = sources.find((s) => s.slug === readRemembered()) ?? sources[0]
          // Put the store into the address, keeping the page the link pointed at.
          const page = match ? (match[2] ?? "/") : rest || "/"
          window.history.replaceState(null, "", `${mountBase}/s/${current.slug}${page}${window.location.search}${window.location.hash}`)
        }

        remember(current.slug)
        setApiSource(current.slug)
        setState({ sources, current })
      })
      .catch(() => !cancelled && setFailed(true))
    return () => {
      cancelled = true
    }
  }, [mountBase])

  if (failed) {
    return (
      <div className="flex h-screen items-center justify-center bg-[var(--bg)] text-sm text-[var(--text-muted)]">
        Couldn't load the dashboard's data sources. Reload to try again.
      </div>
    )
  }

  if (noSources) return <NoSources />

  if (!state) {
    return (
      <div className="flex h-screen items-center justify-center bg-[var(--bg)] text-[var(--text)]">
        <Loading />
      </div>
    )
  }

  const switchTo = (slug: string, currentPath: string) => {
    remember(slug)
    // A trace or log belongs to one store, so a detail page goes back to its list.
    const page = currentPath.startsWith("/traces/") ? "/traces" : currentPath
    // A full load starts the new store with nothing cached from the old one.
    window.location.assign(`${mountBase}/s/${encodeURIComponent(slug)}${page}`)
  }

  const basename = state.current ? `${mountBase}/s/${state.current.slug}` : mountBase

  return (
    <SourceContext.Provider value={{ ...state, switchTo }}>
      <BrowserRouter basename={basename}>{children}</BrowserRouter>
    </SourceContext.Provider>
  )
}

function readRemembered(): string | null {
  try {
    return localStorage.getItem(STORAGE_KEY)
  } catch {
    return null
  }
}

function remember(slug: string) {
  try {
    localStorage.setItem(STORAGE_KEY, slug)
  } catch {
    // Storage blocked: the first store is used next time instead.
  }
}

/** No store is set up: nothing to browse, so say why instead of showing empty pages. */
function NoSources() {
  const { data } = useSetupProblems()
  return (
    <div className="flex min-h-screen items-center justify-center bg-[var(--bg)] px-4 py-10 text-[var(--text)]">
      <div className="w-full max-w-2xl rounded-xl border border-[var(--border)] bg-[var(--surface)] p-6">
        <h1 className="text-[15px] font-semibold">There's no data source to show</h1>
        <p className="mt-1 text-[13px] text-[var(--text-muted)]">
          No store is set up for this dashboard, so there's nothing to browse yet. The app itself keeps running. Fix the problems below and restart it.
        </p>
        {data && data.length > 0 ? (
          <ProblemList problems={data} className="mt-5 text-[13px]" />
        ) : (
          <p className="mt-5 text-[13px] text-[var(--text-muted)]">
            Add a database to <code>services.AddPowerTraces()</code>, e.g. <code>.AddSqlServer()</code> with <code>PowerTraces:SqlServer</code> set to a connection string.
          </p>
        )}
      </div>
    </div>
  )
}

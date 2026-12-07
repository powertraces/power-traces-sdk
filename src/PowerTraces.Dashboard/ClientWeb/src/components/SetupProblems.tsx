import { useState } from "react"
import { useQuery } from "@tanstack/react-query"
import { ChevronDown, ChevronRight, TriangleAlert } from "lucide-react"
import clsx from "clsx"
import { getProblems, type SetupProblem } from "@/lib/api"

/** The setup problems PowerTraces found and worked around (a store left out, the collector
 * turned off, a duplicate exporter skipped...), so they're seen here instead of the app failing to
 * start. Checked again every minute: some are only found once telemetry starts flowing. */
export function useSetupProblems() {
  return useQuery({ queryKey: ["setup-problems"], queryFn: getProblems, refetchInterval: 60_000, staleTime: 30_000 })
}

/** A bar above every page while there are problems; collapsed to one line until opened. */
export function SetupProblemsBar() {
  const { data } = useSetupProblems()
  const [open, setOpen] = useState(false)
  if (!data || data.length === 0) return null

  const errors = data.filter((p) => p.severity === "Error").length
  const tone = errors > 0 ? "error" : "warn"

  return (
    <div
      className={clsx(
        "mb-5 rounded-xl border text-[13px]",
        tone === "error" ? "border-[var(--error)]/30 bg-[var(--error)]/8" : "border-[var(--warn)]/30 bg-[var(--warn)]/8",
      )}
    >
      <button type="button" onClick={() => setOpen(!open)} aria-expanded={open} className="flex w-full items-center gap-2 px-4 py-2.5 text-left">
        <TriangleAlert size={15} className={tone === "error" ? "text-[var(--error)]" : "text-[var(--warn)]"} />
        <span className="flex-1 font-medium">
          {data.length === 1 ? "1 setup problem" : `${data.length} setup problems`}
          <span className="font-normal text-[var(--text-muted)]">
            {errors > 0 ? " — part of PowerTraces is turned off until it's fixed" : " — worked around, nothing is turned off"}
          </span>
        </span>
        {open ? <ChevronDown size={15} /> : <ChevronRight size={15} />}
      </button>
      {open && <ProblemList problems={data} className="border-t border-[var(--border)] px-4 py-3" />}
    </div>
  )
}

export function ProblemList({ problems, className }: { problems: SetupProblem[]; className?: string }) {
  return (
    <ul className={clsx("space-y-2.5", className)}>
      {problems.map((p) => (
        <li key={`${p.part}:${p.message}`} className="flex gap-2.5">
          <span
            className={clsx(
              "mt-0.5 h-fit shrink-0 rounded-md px-1.5 py-0.5 text-[11px] font-semibold",
              p.severity === "Error" ? "bg-[var(--error)]/12 text-[var(--error)]" : "bg-[var(--warn)]/12 text-[var(--warn)]",
            )}
          >
            {p.part}
          </span>
          <span className="min-w-0 leading-relaxed text-[var(--text)]">{p.message}</span>
        </li>
      ))}
    </ul>
  )
}

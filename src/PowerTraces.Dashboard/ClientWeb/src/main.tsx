import { StrictMode } from "react"
import { createRoot } from "react-dom/client"
import { QueryClient, QueryClientProvider } from "@tanstack/react-query"
import App from "./App"
import { AuthGate } from "@/components/AuthGate"
import { SourceGate } from "@/components/SourceGate"
import "./index.css"

const queryClient = new QueryClient({
  defaultOptions: {
    queries: {
      refetchOnWindowFocus: false,
      retry: 1,
      staleTime: 5_000,
    },
  },
})

createRoot(document.getElementById("root")!).render(
  <StrictMode>
    <QueryClientProvider client={queryClient}>
      <AuthGate>
        {/* The router's base is the mount prefix (injected into the page by the server, since the
            host picks it at runtime) plus the chosen store when there are several. */}
        <SourceGate>
          <App />
        </SourceGate>
      </AuthGate>
    </QueryClientProvider>
  </StrictMode>,
)

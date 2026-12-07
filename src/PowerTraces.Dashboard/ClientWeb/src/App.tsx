import { Route, Routes } from "react-router-dom"
import { Layout } from "@/components/Layout"
import { Dashboard } from "@/pages/Dashboard"
import { Logs } from "@/pages/Logs"
import { Traces } from "@/pages/Traces"
import { TraceDetail } from "@/pages/TraceDetail"
import { Ignored } from "@/pages/Ignored"
import { Retention } from "@/pages/Retention"
import { Users } from "@/pages/Users"
import { ApiKeys } from "@/pages/ApiKeys"
import { Account } from "@/pages/Account"

export default function App() {
  return (
    <Layout>
      <Routes>
        <Route path="/" element={<Dashboard />} />
        <Route path="/logs" element={<Logs />} />
        <Route path="/traces" element={<Traces />} />
        <Route path="/traces/:traceId" element={<TraceDetail />} />
        <Route path="/ignored" element={<Ignored />} />
        <Route path="/retention" element={<Retention />} />
        <Route path="/users" element={<Users />} />
        <Route path="/api-keys" element={<ApiKeys />} />
        <Route path="/account" element={<Account />} />
      </Routes>
    </Layout>
  )
}

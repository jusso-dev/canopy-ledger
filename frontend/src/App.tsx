import { useCallback, useEffect, useState } from "react";
import { BrowserRouter, Route, Routes } from "react-router-dom";
import { api, ApiError } from "./api/client";
import { ErrorBanner } from "./components/ErrorBanner";
import { Layout } from "./components/Layout";
import { AuditHistoryPage } from "./pages/AuditHistoryPage";
import { TagPlanPage } from "./pages/TagPlanPage";
import { WorkloadDetailPage } from "./pages/WorkloadDetailPage";
import { WorkloadsPage } from "./pages/WorkloadsPage";
import type { SessionInfo } from "./types/canopy";

export function AppRoutes({
  session,
  onSwitchActor,
}: {
  session: SessionInfo;
  onSwitchActor: (actor: string) => Promise<void>;
}) {
  return (
    <Layout session={session} onSwitchActor={onSwitchActor}>
      <Routes>
        <Route path="/" element={<WorkloadsPage session={session} />} />
        <Route path="/w/:wid" element={<WorkloadDetailPage session={session} />} />
        <Route path="/w/:wid/plan" element={<TagPlanPage session={session} />} />
        <Route path="/audit" element={<AuditHistoryPage session={session} />} />
      </Routes>
    </Layout>
  );
}

export function App() {
  const [session, setSession] = useState<SessionInfo | null>(null);
  const [error, setError] = useState<string | null>(null);

  const loadSession = useCallback(async () => {
    setError(null);
    try {
      const info = await api.getSession();
      setSession(info);
    } catch (err) {
      setError(
        err instanceof ApiError
          ? err.message
          : "Unable to connect to the Canopy Ledger API."
      );
    }
  }, []);

  useEffect(() => {
    void loadSession();
  }, [loadSession]);

  async function handleSwitchActor(actor: string) {
    const next = await api.switchDemoActor(actor);
    setSession(next);
  }

  if (error && !session) {
    return (
      <main>
        <h1>Canopy Ledger</h1>
        <ErrorBanner message={error} />
        <button type="button" onClick={loadSession}>
          Retry
        </button>
      </main>
    );
  }

  if (!session) {
    return (
      <main>
        <p>Loading Canopy Ledger...</p>
      </main>
    );
  }

  return (
    <BrowserRouter>
      <AppRoutes session={session} onSwitchActor={handleSwitchActor} />
    </BrowserRouter>
  );
}

export default App;

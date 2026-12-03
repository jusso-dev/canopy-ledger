import { useCallback, useEffect, useState } from "react";
import { BrowserRouter, Route, Routes } from "react-router-dom";
import { api, ApiError, subscribeUnauthorized } from "./api/client";
import { AuthGate } from "./components/AuthGate";
import { ErrorBanner } from "./components/ErrorBanner";
import { Layout } from "./components/Layout";
import { AuditHistoryPage } from "./pages/AuditHistoryPage";
import { TagPlanPage } from "./pages/TagPlanPage";
import { ThreatLandscapePage } from "./pages/ThreatLandscapePage";
import { WorkloadDetailPage } from "./pages/WorkloadDetailPage";
import { WorkloadsPage } from "./pages/WorkloadsPage";
import type { SessionInfo } from "./types/canopy";

export function AppRoutes({
  session,
  onSwitchActor,
  sessionExpired: controlledSessionExpired,
  onDismissSessionExpired,
}: {
  session: SessionInfo;
  onSwitchActor: (actor: string) => Promise<void>;
  sessionExpired?: boolean;
  onDismissSessionExpired?: () => void;
}) {
  const [internalExpired, setInternalExpired] = useState(false);

  useEffect(() => {
    if (session.mode !== "azure") {
      setInternalExpired(false);
      return;
    }
    return subscribeUnauthorized(() => {
      setInternalExpired(true);
    });
  }, [session.mode]);

  const isExpired = controlledSessionExpired ?? internalExpired;
  const handleDismiss =
    onDismissSessionExpired ?? (() => setInternalExpired(false));

  return (
    <Layout
      session={session}
      onSwitchActor={onSwitchActor}
      sessionExpired={isExpired}
      onDismissSessionExpired={handleDismiss}
    >
      <Routes>
        <Route path="/" element={<WorkloadsPage session={session} />} />
        <Route path="/w/:wid" element={<WorkloadDetailPage session={session} />} />
        <Route path="/w/:wid/plan" element={<TagPlanPage session={session} />} />
        <Route path="/audit" element={<AuditHistoryPage session={session} />} />
        <Route path="/threats" element={<ThreatLandscapePage session={session} />} />
      </Routes>
    </Layout>
  );
}

export function App() {
  const [session, setSession] = useState<SessionInfo | null>(null);
  const [authErrorKind, setAuthErrorKind] = useState<
    "unauthenticated" | "forbidden" | null
  >(null);
  const [error, setError] = useState<string | null>(null);
  const [sessionExpired, setSessionExpired] = useState(false);

  const loadSession = useCallback(async () => {
    setError(null);
    setAuthErrorKind(null);
    setSessionExpired(false);
    try {
      const info = await api.getSession();
      setSession(info);
    } catch (err) {
      if (err instanceof ApiError) {
        if (err.isUnauthorized) {
          setAuthErrorKind("unauthenticated");
          setError(err.message);
          return;
        }
        if (err.isForbidden) {
          setAuthErrorKind("forbidden");
          setError(err.message);
          return;
        }
        setError(err.message);
      } else {
        setError("Unable to connect to the Canopy Ledger API.");
      }
    }
  }, []);

  useEffect(() => {
    void loadSession();
  }, [loadSession]);

  useEffect(() => {
    if (!session || session.mode !== "azure") return;
    return subscribeUnauthorized(() => {
      setSessionExpired(true);
    });
  }, [session]);

  async function handleSwitchActor(actor: string) {
    const next = await api.switchDemoActor(actor);
    setSession(next);
  }

  if (authErrorKind && !session) {
    return (
      <AuthGate
        kind={authErrorKind}
        detail={error}
        onRetry={loadSession}
      />
    );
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
      <AppRoutes
        session={session}
        onSwitchActor={handleSwitchActor}
        sessionExpired={sessionExpired}
        onDismissSessionExpired={() => setSessionExpired(false)}
      />
    </BrowserRouter>
  );
}

export default App;

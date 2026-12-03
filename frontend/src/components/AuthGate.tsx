export const ENTRA_LOGOUT_URL = "/.auth/logout";

export function buildEntraLoginUrl(redirectPath?: string): string {
  const target = redirectPath ?? `${window.location.pathname}${window.location.search}`;
  return `/.auth/login/aad?post_login_redirect_uri=${encodeURIComponent(target)}`;
}

export interface AuthGateProps { kind: "unauthenticated" | "forbidden"; detail?: string | null; onRetry?: () => void; }

export function AuthGate({ kind, detail, onRetry }: AuthGateProps) {
  const unauth = kind === "unauthenticated";
  return (
    <div className="auth-gate-shell">
      <header><div className="bar"><span className="brand">Canopy Ledger</span></div></header>
      <main className="auth-gate-main">
        <section className="auth-gate-card" aria-labelledby="auth-gate-heading">
          <p className="auth-gate-eyebrow">{unauth ? "Microsoft Entra ID" : "Tenant access control"}</p>
          <h1 id="auth-gate-heading">{unauth ? "Sign in required" : "Access not granted"}</h1>
          {unauth ? (
            <p>Sign in with your Microsoft Entra ID account to access Canopy Ledger&apos;s Azure workload ownership register.</p>
          ) : (
            <>
              <p>Your signed-in account is not listed as an operator or team reviewer in Canopy Ledger&apos;s tenant configuration.</p>
              <p>Contact IT Operations to request access to an operator or support-team reviewer role, or sign out to switch accounts.</p>
            </>
          )}
          {detail && <p className="meta-note" role="status">{detail}</p>}
          <div className="button-row">
            <a className={unauth ? "button-link" : "button-link secondary"} href={unauth ? buildEntraLoginUrl() : ENTRA_LOGOUT_URL}>
              {unauth ? "Sign in with Microsoft Entra ID" : "Sign out"}
            </a>
            {onRetry && <button type="button" className="secondary" onClick={onRetry}>Retry</button>}
          </div>
        </section>
      </main>
    </div>
  );
}

export interface SessionExpiredBannerProps { visible: boolean; onDismiss?: () => void; }

export function SessionExpiredBanner({ visible, onDismiss }: SessionExpiredBannerProps) {
  if (!visible) return null;
  return (
    <div className="banner banner-warning" role="alert">
      <div><strong>Session expired.</strong> Your Microsoft Entra ID session is no longer active. Sign in again to continue.</div>
      <div className="banner-actions">
        <a className="button-link compact" href={buildEntraLoginUrl()}>Sign in again</a>
        {onDismiss && <button type="button" className="secondary" onClick={onDismiss}>Dismiss</button>}
      </div>
    </div>
  );
}

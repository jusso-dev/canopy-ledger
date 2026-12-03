import { useEffect, useState, type FormEvent, type ReactNode } from "react";
import { Link, NavLink, useNavigate } from "react-router-dom";
import { ENTRA_LOGOUT_URL, SessionExpiredBanner } from "./AuthGate";
import type { SessionInfo } from "../types/canopy";

interface LayoutProps {
  session: SessionInfo;
  onSwitchActor: (actor: string) => Promise<void>;
  sessionExpired?: boolean;
  onDismissSessionExpired?: () => void;
  children: ReactNode;
}

export function Layout({
  session,
  onSwitchActor,
  sessionExpired = false,
  onDismissSessionExpired,
  children,
}: LayoutProps) {
  const [selectedActor, setSelectedActor] = useState(session.actor);
  const [switching, setSwitching] = useState(false);
  const navigate = useNavigate();

  useEffect(() => {
    setSelectedActor(session.actor);
  }, [session.actor]);

  const currentActorLabel =
    session.demoActors.find((a) => a.id === session.actor)?.label ??
    (session.actor || (session.isOperator ? "Operations" : "Team reviewer"));

  const displayIdentity =
    session.displayName?.trim() ||
    session.userPrincipalName?.trim() ||
    currentActorLabel;

  const teamBadges = session.teams
    .map((key) => ({ key, name: session.config.teams[key]?.name }))
    .filter((team): team is { key: string; name: string } => Boolean(team.name));

  const identityTitle = session.userPrincipalName
    ? `${displayIdentity} (${session.userPrincipalName})`
    : `Actor: ${session.actor}`;

  async function handleSwitch(e: FormEvent) {
    e.preventDefault();
    setSwitching(true);
    try {
      await onSwitchActor(selectedActor);
      navigate("/");
    } finally {
      setSwitching(false);
    }
  }

  return (
    <>
      <header>
        <div className="bar">
          <Link className="brand" to="/">
            Canopy Ledger
          </Link>
          <div className="header-right">
            <nav aria-label="Main">
              <NavLink to="/" end>
                Workloads
              </NavLink>
              <NavLink to="/threats">Threat landscape</NavLink>
              {session.isOperator && <NavLink to="/audit">Audit history</NavLink>}
            </nav>
            <div className="identity-group">
              <span className="actor-chip" title={identityTitle}>
                {displayIdentity}
                {session.mode === "demo" ? " · Demo" : ""}
              </span>
              {teamBadges.length > 0 && (
                <div className="team-badges" aria-label="Assigned teams">
                  {teamBadges.map((team) => (
                    <span key={team.key} className="team-badge">
                      {team.name}
                    </span>
                  ))}
                </div>
              )}
              {session.mode === "azure" && (
                <a className="sign-out-link" href={ENTRA_LOGOUT_URL}>
                  Sign out
                </a>
              )}
            </div>
          </div>
        </div>
      </header>

      <main>
        {session.mode === "azure" && (
          <SessionExpiredBanner
            visible={sessionExpired}
            onDismiss={onDismissSessionExpired}
          />
        )}
        {children}
      </main>

      {session.mode === "demo" && session.demoActors.length > 0 && (
        <footer>
          <form className="footer-form" onSubmit={handleSwitch}>
            <label htmlFor="demo-role-select">
              Local demo role
              <select
                id="demo-role-select"
                name="actor"
                value={selectedActor}
                onChange={(e) => setSelectedActor(e.target.value)}
              >
                {session.demoActors.map((opt) => (
                  <option key={opt.id} value={opt.id}>
                    {opt.label}
                  </option>
                ))}
              </select>
            </label>
            <button type="submit" disabled={switching}>
              {switching ? "Switching..." : "Switch role"}
            </button>
          </form>
        </footer>
      )}
    </>
  );
}

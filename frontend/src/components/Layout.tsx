import { useState, type FormEvent, type ReactNode } from "react";
import { Link, useNavigate } from "react-router-dom";
import type { SessionInfo } from "../types/canopy";

interface LayoutProps {
  session: SessionInfo;
  onSwitchActor: (actor: string) => Promise<void>;
  children: ReactNode;
}

export function Layout({ session, onSwitchActor, children }: LayoutProps) {
  const [selectedActor, setSelectedActor] = useState(session.actor);
  const [switching, setSwitching] = useState(false);
  const navigate = useNavigate();

  const currentActorLabel =
    session.demoActors.find((a) => a.id === session.actor)?.label ??
    (session.isOperator ? "Operations" : "Team reviewer");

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
              <Link to="/">Workloads</Link>
              {session.isOperator && <Link to="/audit">Audit history</Link>}
            </nav>
            <span className="actor-chip" title={`Actor: ${session.actor}`}>
              {currentActorLabel}
              {session.mode === "demo" ? " · Demo" : ""}
            </span>
          </div>
        </div>
      </header>

      <main>{children}</main>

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

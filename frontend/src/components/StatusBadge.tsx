export function StatusBadge({ status }: { status: string }) {
  const n = status.toLowerCase();
  const variant = n === "confirmed" || n === "applied" || n === "already applied" || n === "ok" ? "badge-confirmed"
    : n.includes("overdue") || n.includes("drift") || n.includes("skipped") || n === "warning" ? "badge-overdue"
    : n.includes("conflict") || n.includes("failed") || n.includes("unverified") || n === "error" ? "badge-conflict"
    : "badge-unconfirmed";
  return <span className={`badge ${variant}`}>{status}</span>;
}

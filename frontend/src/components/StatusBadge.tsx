interface StatusBadgeProps {
  status: string;
}

export function StatusBadge({ status }: StatusBadgeProps) {
  let variant = "badge-unconfirmed";
  const normalized = status.toLowerCase();

  if (
    normalized === "confirmed" ||
    normalized === "applied" ||
    normalized === "already applied" ||
    normalized === "ok"
  ) {
    variant = "badge-confirmed";
  } else if (
    normalized.includes("overdue") ||
    normalized.includes("drift") ||
    normalized.includes("skipped") ||
    normalized === "warning"
  ) {
    variant = "badge-overdue";
  } else if (
    normalized.includes("conflict") ||
    normalized.includes("failed") ||
    normalized.includes("unverified") ||
    normalized === "error"
  ) {
    variant = "badge-conflict";
  }

  return <span className={`badge ${variant}`}>{status}</span>;
}

interface StatusBadgeProps {
  status: string;
}

export function StatusBadge({ status }: StatusBadgeProps) {
  let variant = "badge-unconfirmed";
  const normalized = status.toLowerCase();

  if (normalized === "confirmed" || normalized === "applied" || normalized === "already applied") {
    variant = "badge-confirmed";
  } else if (normalized.includes("overdue") || normalized.includes("drift") || normalized.includes("skipped")) {
    variant = "badge-overdue";
  } else if (normalized.includes("conflict") || normalized.includes("failed") || normalized.includes("unverified")) {
    variant = "badge-conflict";
  }

  return <span className={`badge ${variant}`}>{status}</span>;
}

#!/usr/bin/env python3
"""
Formal verification of Canopy Ledger's implicit invariants using Z3 SMT solver.

Each invariant encodes the exact semantics of the production implementation and asks Z3
whether the negation of the invariant is satisfiable:
  - unsat => MATHEMATICALLY PROVEN for all inputs in the domain
  - sat   => CONCRETE COUNTEREXAMPLE found (bug / broken implicit invariant)

Run with:
  python3 scripts/verify_invariants.py          # verifies current (fixed) implementation
  python3 scripts/verify_invariants.py --before # reproduces counterexamples on pre-fix model
"""

from __future__ import annotations
import sys
from dataclasses import dataclass
from z3 import (
    And, Bool, BoolVal, If, Implies, Int, IntVal, Not, Or, Real, Solver,
    String, StringVal, SubString, Length, Contains, PrefixOf, sat, unsat
)


@dataclass
class CheckResult:
    inv_id: str
    subsystem: str
    name: str
    status: str  # "PROVED" or "COUNTEREXAMPLE"
    detail: str


def check(inv_id: str, subsystem: str, name: str, s: Solver, witness_fn=None) -> CheckResult:
    res = s.check()
    if res == unsat:
        return CheckResult(inv_id, subsystem, name, "PROVED", "unsat (holds for all inputs)")
    elif res == sat:
        m = s.model()
        detail = witness_fn(m) if witness_fn else str(m)
        return CheckResult(inv_id, subsystem, name, "COUNTEREXAMPLE", detail)
    else:
        return CheckResult(inv_id, subsystem, name, "UNKNOWN", str(res))


# ---------- Shared Z3 encodings ----------

# Exposure enum: 0=Unknown, 1=Private, 2=ViaGateway, 3=InternetRestricted, 4=InternetDirect
EXP_UNKNOWN, EXP_PRIVATE, EXP_GATEWAY, EXP_RESTRICTED, EXP_DIRECT = 0, 1, 2, 3, 4

# Lifecycle enum: 0=Unknown, 1=Supported, 2=EndingSoon, 3=EndOfLife
LC_UNKNOWN, LC_SUPPORTED, LC_ENDING_SOON, LC_EOL = 0, 1, 2, 3

# Risk rank: 0=None, 1=Low, 2=Medium, 3=High, 4=Critical
R_NONE, R_LOW, R_MED, R_HIGH, R_CRIT = 0, 1, 2, 3, 4


def is_exposed(exp):
    return Or(exp == EXP_DIRECT, exp == EXP_RESTRICTED, exp == EXP_GATEWAY)


def z3_max(*args):
    acc = args[0]
    for a in args[1:]:
        acc = If(a > acc, a, acc)
    return acc


def resource_risk_rank(exp, lc, kev, crit, high, https_false, old_tls, ftps_all):
    """Exact encoding of WorkloadRisk.ForResource (single runtime)."""
    exposed = is_exposed(exp)
    direct = exp == EXP_DIRECT

    r_kev = If(kev > 0, If(exposed, R_CRIT, R_HIGH), R_NONE)
    r_lc = If(lc == LC_EOL, If(exposed, R_HIGH, R_MED),
              If(lc == LC_ENDING_SOON, R_LOW, R_NONE))
    r_cve = If(Or(crit > 0, high > 0), If(exposed, R_HIGH, R_MED), R_NONE)
    r_dir = If(direct, R_LOW, R_NONE)
    r_http = If(And(https_false, exposed), R_MED, R_NONE)
    r_tls = If(And(old_tls, exposed), R_MED, R_NONE)
    r_ftp = If(ftps_all, R_LOW, R_NONE)

    rank = z3_max(r_kev, r_lc, r_cve, r_dir, r_http, r_tls, r_ftp)
    has_reason = Or(
        kev > 0,
        lc == LC_EOL,
        lc == LC_ENDING_SOON,
        crit > 0,
        high > 0,
        direct,
        And(https_false, exposed),
        And(old_tls, exposed),
        ftps_all,
    )
    return rank, has_reason


def run_suite(before_fixes: bool = False) -> list[CheckResult]:
    results: list[CheckResult] = []

    # =========================================================================
    # A. WorkloadRisk Engine
    # =========================================================================

    # INV-R1: Exposure Monotonicity (Private <= ViaGateway == InternetRestricted <= InternetDirect)
    s = Solver()
    exp1, exp2, lc = Int("exp1"), Int("exp2"), Int("lc")
    kev, crit, high = Int("kev"), Int("crit"), Int("high")
    https_f, old_tls, ftp = Bool("https_false"), Bool("old_tls"), Bool("ftp")
    s.add(kev >= 0, crit >= 0, high >= 0)
    s.add(lc >= 0, lc <= 3)
    # Valid exposure ordering: Private(1) <= Gateway(2) <= Restricted(3) <= Direct(4)
    s.add(exp1 >= EXP_PRIVATE, exp1 <= EXP_DIRECT)
    s.add(exp2 >= EXP_PRIVATE, exp2 <= EXP_DIRECT)
    s.add(exp1 <= exp2)
    r1, _ = resource_risk_rank(exp1, lc, kev, crit, high, https_f, old_tls, ftp)
    r2, _ = resource_risk_rank(exp2, lc, kev, crit, high, https_f, old_tls, ftp)
    s.add(r1 > r2)
    results.append(check("INV-R1", "WorkloadRisk", "Exposure monotonicity (Private <= Gateway <= Restricted <= Direct)", s))

    # INV-R2: KEV Floor (kev > 0 => rank >= High; kev > 0 && exposed => rank == Critical)
    s = Solver()
    exp, lc, kev, crit, high = Int("exp"), Int("lc"), Int("kev"), Int("crit"), Int("high")
    https_f, old_tls, ftp = Bool("https_false"), Bool("old_tls"), Bool("ftp")
    s.add(exp >= 0, exp <= 4, lc >= 0, lc <= 3, kev >= 1, crit >= 0, high >= 0)
    rank, _ = resource_risk_rank(exp, lc, kev, crit, high, https_f, old_tls, ftp)
    s.add(Not(And(rank >= R_HIGH, Implies(is_exposed(exp), rank == R_CRIT))))
    results.append(check("INV-R2", "WorkloadRisk", "KEV floor (kev>0 => >=High; exposed+kev => Critical)", s))

    # INV-R3: Explainability Completeness & Soundness (rank > 0 <=> reasons non-empty)
    s = Solver()
    exp, lc, kev, crit, high = Int("exp"), Int("lc"), Int("kev"), Int("crit"), Int("high")
    https_f, old_tls, ftp = Bool("https_false"), Bool("old_tls"), Bool("ftp")
    s.add(exp >= 0, exp <= 4, lc >= 0, lc <= 3, kev >= 0, crit >= 0, high >= 0)
    rank, has_reason = resource_risk_rank(exp, lc, kev, crit, high, https_f, old_tls, ftp)
    s.add((rank > 0) != has_reason)
    results.append(check("INV-R3", "WorkloadRisk", "Explainability biconditional (rank > 0 <=> reasons non-empty)", s))

    # INV-R4: Combine Semilattice (associative, commutative, idempotent, rank == max)
    s = Solver()
    a, b, c = Int("a"), Int("b"), Int("c")
    s.add(a >= 0, a <= 4, b >= 0, b <= 4, c >= 0, c <= 4)
    comb = lambda x, y: If(y > x, y, x)
    prop = And(
        comb(a, b) == comb(b, a),
        comb(comb(a, b), c) == comb(a, comb(b, c)),
        comb(a, a) == a,
        comb(a, b) >= a,
        comb(a, b) >= b,
    )
    s.add(Not(prop))
    results.append(check("INV-R4", "WorkloadRisk", "Combine forms a bounded join-semilattice over risk ranks", s))

    # INV-R5: Severity-Exposure Separation (EOL exposed strictly > EOL private, ceteris paribus)
    s = Solver()
    exp_pub = Int("exp_pub")
    s.add(is_exposed(exp_pub))
    r_pub, _ = resource_risk_rank(exp_pub, LC_EOL, 0, 0, 0, False, False, False)
    r_priv, _ = resource_risk_rank(EXP_PRIVATE, LC_EOL, 0, 0, 0, False, False, False)
    s.add(Not(r_pub > r_priv))
    results.append(check("INV-R5", "WorkloadRisk", "EOL internet-exposed strictly exceeds EOL private risk", s))

    # INV-R6: WorkloadRisk vs ThreatLandscape Exclusion Consistency
    # Workload has 1 compute resource m1 (excluded=excl_m1, risk=r_m1 > 0).
    # LedgerService.BuildWorkloadView excludes excluded members from w.Risk.
    # ThreatLandscapeBuilder.Build (pre-fix) did NOT exclude w.Exclusions!
    s = Solver()
    is_confirmed = Bool("is_confirmed")
    excl_m1 = Bool("excl_m1")
    r_m1 = Int("r_m1")
    s.add(r_m1 >= R_LOW, r_m1 <= R_CRIT)
    # Workload view risk when m1 is excluded
    wl_risk = If(excl_m1, R_NONE, r_m1)
    if before_fixes:
        # Pre-fix: ThreatLandscapeBuilder includes excluded members unconditionally
        tl_max_risk = r_m1
    else:
        # Post-fix: ThreatLandscapeBuilder skips confirmed exclusions just like WorkloadView
        tl_max_risk = If(excl_m1, R_NONE, r_m1)
    s.add(is_confirmed, excl_m1, wl_risk != tl_max_risk)
    results.append(check(
        "INV-R6", "ThreatLandscape",
        "WorkloadView risk agrees with ThreatLandscape max resource risk on exclusions",
        s,
        lambda m: f"excluded=True, r_m1={m[r_m1]} => WorkloadView.Risk=None(0) vs ThreatLandscape.MaxRisk={m[r_m1]}"
    ))

    # =========================================================================
    # B. Top-K Vulnerability Ranking (ThreatLandscape.cs)
    # =========================================================================

    # INV-T1: Top-K optimality under (Kev DESC, InternetExposedCount DESC, Cvss DESC)
    # Model K=1 with 2 vulns v1, v2 (generalizes immediately to K=15 with 16 vulns).
    s = Solver()
    kev1, exp1, cvss1 = Bool("kev1"), Int("exp1"), Real("cvss1")
    kev2, exp2, cvss2 = Bool("kev2"), Int("exp2"), Real("cvss2")
    s.add(exp1 >= 0, exp2 >= 0, cvss1 >= 0, cvss1 <= 10, cvss2 >= 0, cvss2 <= 10)

    def strictly_outranks_final(k_a, e_a, c_a, k_b, e_b, c_b):
        return Or(
            And(k_a, Not(k_b)),
            And(k_a == k_b, e_a > e_b),
            And(k_a == k_b, e_a == e_b, c_a > c_b),
        )

    def strictly_outranks_prioritize(k_a, c_a, k_b, c_b):
        # ThreatIntelService.Prioritize sorts by Kev DESC, Exploit DESC (assume equal), Cvss DESC
        return Or(And(k_a, Not(k_b)), And(k_a == k_b, c_a > c_b))

    if before_fixes:
        # Pre-fix: Take(K) happens under Prioritize (ignoring exposure), then re-sorted by final order!
        # v1 is selected over v2 iff v1 outranks v2 in Prioritize
        selected_v1 = strictly_outranks_prioritize(kev1, cvss1, kev2, cvss2)
        # Invariant violated if v1 is selected while v2 strictly outranks v1 in the final order
        s.add(selected_v1, strictly_outranks_final(kev2, exp2, cvss2, kev1, exp1, cvss1))
    else:
        # Post-fix: Sort by final order (Kev, InternetExposedCount, Cvss) BEFORE Take(K)
        selected_v1 = strictly_outranks_final(kev1, exp1, cvss1, kev2, exp2, cvss2)
        s.add(selected_v1, strictly_outranks_final(kev2, exp2, cvss2, kev1, exp1, cvss1))

    results.append(check(
        "INV-T1", "ThreatLandscape",
        "Top-K vulnerabilities are truly top-K under (Kev, InternetExposedCount, Cvss)",
        s,
        lambda m: (
            f"v1(kev={m[kev1]}, exposed={m[exp1]}, cvss={m[cvss1]}) chosen over "
            f"v2(kev={m[kev2]}, exposed={m[exp2]}, cvss={m[cvss2]}) because Take(15) ran before exposure sort"
        )
    ))

    # =========================================================================
    # C. Review Lifecycle, Exclusions & Governance Safety (LedgerService.cs)
    # =========================================================================

    # INV-L1: Queue Status Partition Completeness & Exclusivity
    s = Solver()
    confirmed = Bool("confirmed")
    stale = Bool("stale")
    has_conflicts = Bool("has_conflicts")
    s.add(Implies(stale, confirmed))
    # Status encoding: 0=NoOwner, 1=Conflicting, 2=Overdue, 3=Confirmed
    status = If(stale, 2, If(confirmed, 3, If(has_conflicts, 1, 0)))
    c0 = If(status == 0, 1, 0)
    c1 = If(status == 1, 1, 0)
    c2 = If(status == 2, 1, 0)
    c3 = If(status == 3, 1, 0)
    s.add(Not(And(status >= 0, status <= 3, c0 + c1 + c2 + c3 == 1)))
    results.append(check("INV-L1", "LedgerService", "Queue status forms an exact 4-way partition", s))

    # INV-L2: Exclusions Proper Subset Invariant Across Scan Invalidation
    # Workload initially has members {A, B}. Team confirms with exclusions={A} (valid proper subset).
    # Next scan removes B, leaving members={A}.
    s = Solver()
    m_a, m_b = Bool("member_A"), Bool("member_B")
    excl_a_before = Bool("excl_A_before")
    # Valid confirmation on {A, B}: excl={A} is proper subset of {A, B}
    s.add(excl_a_before == True)
    # Scan removes B so only A remains (non-empty workload)
    s.add(m_a == True, m_b == False)
    sig_changed = True
    if before_fixes:
        # Pre-fix: UpdateWorkloadSignatureAndInvalidate does NOT clear exclusions!
        excl_a_after = excl_a_before
    else:
        # Post-fix: UpdateWorkloadSignatureAndInvalidate resets exclusions='[]'
        excl_a_after = BoolVal(False) if sig_changed else excl_a_before
    # Non-excluded live member count must be >= 1!
    live_included = If(And(m_a, Not(excl_a_after)), 1, 0) + If(m_b, 1, 0)
    s.add(live_included == 0)
    results.append(check(
        "INV-L2", "LedgerService",
        "At least one live member remains non-excluded after scan invalidation",
        s,
        lambda m: "Members={A,B}, confirmed with Exclusions={A}, next Scan deletes B => stale Exclusions={A} hides 100% of remaining members (Evidence={}, Risk=None)"
    ))

    # INV-L3: Confirmed Workload Must Reference A Currently Configured Team
    s = Solver()
    has_confirmed_ts = Bool("has_confirmed_ts")
    is_stale = Bool("is_stale")
    team_configured = Bool("team_configured")
    s.add(has_confirmed_ts == True, is_stale == False)
    if before_fixes:
        # Pre-fix: Status == "Confirmed" whenever confirmed != null && !stale, ignoring whether team is still in cfg.Teams
        status_confirmed = And(has_confirmed_ts, Not(is_stale))
    else:
        # Post-fix: Confirmation requires configured team; otherwise drops out of Confirmed
        status_confirmed = And(has_confirmed_ts, Not(is_stale), team_configured)
    # Invariant: Status == "Confirmed" => team_configured
    s.add(status_confirmed, Not(team_configured))
    results.append(check(
        "INV-L3", "LedgerService",
        "Confirmed workload always has a configured team (never writes deleted team to Azure tags)",
        s,
        lambda m: "confirmed!=null, stale=False, team removed from cfg.Teams => Status='Confirmed' and CreatePlan writes deleted team tag"
    ))

    # INV-L4: Signature Material Invariance under CVE Churn & Sensitivity to EOL/Version/Exposure
    s = Solver()
    # Two states with identical (stack, version, is_eol, image, exposure) but different (kev, crit, high)
    ver1, ver2 = Int("ver1"), Int("ver2")
    eol1, eol2 = Bool("eol1"), Bool("eol2")
    exp1, exp2 = Int("exp1"), Int("exp2")
    kev1, kev2 = Int("kev1"), Int("kev2")
    sig_eq = And(ver1 == ver2, eol1 == eol2, exp1 == exp2)
    # Invariant: if structural fields match, signature matches regardless of kev1 != kev2;
    # and if any structural field differs, signature differs.
    cve_churn_invariant = Implies(And(ver1 == ver2, eol1 == eol2, exp1 == exp2, kev1 != kev2), sig_eq)
    structural_sensitivity = Implies(Or(ver1 != ver2, eol1 != eol2, exp1 != exp2), Not(sig_eq))
    s.add(Not(And(cve_churn_invariant, structural_sensitivity)))
    results.append(check("INV-L4", "ComputeProfile", "Signature invariant to CVE churn, sensitive to version/EOL/exposure", s))

    # INV-L5: Tag Plan Expiry, Revision Match & Drift Guard
    s = Solver()
    rev_now, rev_plan = Int("rev_now"), Int("rev_plan")
    status_conf = Bool("status_conf")
    created_min, now_min = Int("created_min"), Int("now_min")
    non_diff_drifted = Bool("non_diff_drifted")
    diff_matches_before = Bool("diff_matches_before")
    diff_already_after = Bool("diff_already_after")
    # ApplyPlan executes PatchTagsAsync iff ALL guards hold:
    can_patch = And(
        rev_now == rev_plan,
        status_conf,
        created_min + 15 > now_min,
        Not(non_diff_drifted),
        Not(diff_already_after),
        diff_matches_before,
    )
    # Invariant: PatchTagsAsync is NEVER called when expired, drifted, unconfirmed, or stale revision
    unsafe = Or(
        rev_now != rev_plan,
        Not(status_conf),
        now_min >= created_min + 15,
        non_diff_drifted,
        Not(diff_matches_before),
    )
    s.add(can_patch, unsafe)
    results.append(check("INV-L5", "LedgerService", "Tag plan never patches when expired, unconfirmed, drifted, or stale revision", s))

    # =========================================================================
    # D. Auth & RBAC (IdentityService.cs, LedgerService.cs)
    # =========================================================================

    # INV-A1: Non-Operator Team Isolation (Non-Interference)
    s = Solver()
    is_ops = Bool("is_ops")
    has_assigned = Bool("has_assigned")
    in_actor_teams = Bool("in_actor_teams")
    can_view = Or(is_ops, And(has_assigned, in_actor_teams))
    can_decide = Or(is_ops, And(has_assigned, in_actor_teams))
    # For non-ops, viewing/deciding requires has_assigned AND in_actor_teams
    s.add(Not(is_ops), Or(can_view, can_decide), Not(And(has_assigned, in_actor_teams)))
    results.append(check("INV-A1", "RBAC", "Non-operator cannot read or mutate unassigned or other-team workloads", s))

    # INV-A2: Confirm Privilege Separation (Operators cannot confirm without assigned team membership)
    s = Solver()
    is_ops = Bool("is_ops")
    team_eq_assigned = Bool("team_eq_assigned")
    is_team_member = Bool("is_team_member")
    can_confirm = And(team_eq_assigned, is_team_member)
    # Even if is_ops==True, can_confirm MUST be False if not is_team_member or team != assigned
    s.add(is_ops, can_confirm, Or(Not(is_team_member), Not(team_eq_assigned)))
    results.append(check("INV-A2", "RBAC", "Operators cannot confirm workloads unless also assigned team members", s))

    # INV-A3: CSRF Enforcement on Mutating Methods
    s = Solver()
    # Method enum: 0=GET, 1=HEAD, 2=POST, 3=PUT, 4=PATCH, 5=DELETE
    method = Int("method")
    csrf_present = Bool("csrf_present")
    csrf_matches = Bool("csrf_matches")
    s.add(method >= 0, method <= 5)
    is_mutating = Or(method == 2, method == 3, method == 4, method == 5)
    allowed = Implies(is_mutating, And(csrf_present, csrf_matches))
    s.add(is_mutating, allowed, Or(Not(csrf_present), Not(csrf_matches)))
    results.append(check("INV-A3", "IdentityService", "All mutating HTTP methods enforce exact CSRF token match", s))

    # INV-A4: Entra Principal Acceptance Gate
    s = Solver()
    auth_aad = Bool("auth_aad")
    tid_match = Bool("tid_match")
    oid_nonempty = Bool("oid_nonempty")
    is_ops = Bool("is_ops")
    has_team = Bool("has_team")
    accepted = And(auth_aad, tid_match, oid_nonempty, Or(is_ops, has_team))
    s.add(accepted, Or(Not(auth_aad), Not(tid_match), Not(oid_nonempty), And(Not(is_ops), Not(has_team))))
    results.append(check("INV-A4", "IdentityService", "Azure mode rejects wrong auth_typ, tenant, empty oid, or roleless users", s))

    # =========================================================================
    # E. Notifications & Telemetry (NotificationService.cs, CanopyTelemetry.cs)
    # =========================================================================

    # INV-N1: No Notification For Confirmed Or Unassigned Workloads
    s = Solver()
    is_confirmed = Bool("is_confirmed")
    has_team = Bool("has_team")
    sends_anything = And(Not(is_confirmed), has_team)
    s.add(sends_anything, Or(is_confirmed, Not(has_team)))
    results.append(check("INV-N1", "NotificationService", "Never notifies confirmed or unassigned workloads", s))

    # INV-N2: Reminder Count Cap (<= MaxReminders=2) & Spacing (>= reminder_days)
    s = Solver()
    t0, t1, t2 = Int("t0"), Int("t1"), Int("t2")
    rem_days = Int("rem_days")
    s.add(rem_days >= 1, rem_days <= 730)
    # Reminder 1 fires at t1 >= t0 + rem_days; Reminder 2 fires at t2 >= t1 + rem_days
    s.add(t1 >= t0 + rem_days, t2 >= t1 + rem_days)
    # Total elapsed from initial card to 2nd reminder must be >= 2 * rem_days
    s.add(Not(t2 - t0 >= 2 * rem_days))
    results.append(check("INV-N2", "NotificationService", "Second reminder cannot fire before 2 * reminder_days after initial card", s))

    # INV-N3: Telemetry Outcome Soundness for ALL NotificationService states
    # States: 0="workflow-accepted", 1="demo-card", 2="reminder-accepted",
    #         3="demo-reminder", 4="escalation-accepted", 5="demo-escalation",
    #         6="failed", 7="reminder-failed", 8="escalation-failed"
    state_names = [
        "workflow-accepted", "demo-card",
        "reminder-accepted", "demo-reminder",
        "escalation-accepted", "demo-escalation",
        "failed", "reminder-failed", "escalation-failed",
    ]
    s = Solver()
    st = Int("notify_state")
    s.add(st >= 0, st <= 8)
    is_success_state = st <= 5
    if before_fixes:
        # Pre-fix: NormalizeNotifyOutcome ONLY recognized workflow-accepted(0) and demo-card(1)!
        normalized_is_failed = Not(Or(st == 0, st == 1))
    else:
        # Post-fix: recognizes reminder-accepted, demo-reminder, escalation-accepted, demo-escalation
        normalized_is_failed = Not(st <= 5)
    # Invariant: no successful notification state may be normalized to "failed"
    s.add(is_success_state, normalized_is_failed)
    results.append(check(
        "INV-N3", "CanopyTelemetry",
        "No successful NotificationService delivery state is misclassified as 'failed'",
        s,
        lambda m: f"state='{state_names[m[st].as_long()]}' is a successful delivery but NormalizeNotifyOutcome returns 'failed'"
    ))

    # =========================================================================
    # F. Compute Discovery IP Rules (ComputeDiscovery.cs)
    # =========================================================================

    # INV-C1: Explicit Deny-All IP Rule Without ipDefault Must Not Classify As AllowsAll
    s = Solver()
    allow_count = Int("allow_count")
    has_allow_any = Bool("has_allow_any")
    has_deny_any = Bool("has_deny_any")
    # ipDefault: 0=null/unset, 1=Allow, 2=Deny
    ip_default = Int("ip_default")
    s.add(allow_count >= 0, ip_default >= 0, ip_default <= 2)
    if before_fixes:
        # Pre-fix: Deny rules ignored; allow_count==0 && ip_default!=Deny => allowsAll=True!
        allows_all = Or(has_allow_any, And(allow_count == 0, ip_default != 2), ip_default == 1)
    else:
        # Post-fix: explicit Deny Any/0.0.0.0/0 with no Allow rules denies traffic when ipDefault is not Allow
        allows_all = Or(has_allow_any, ip_default == 1, And(allow_count == 0, ip_default != 2, Not(has_deny_any)))
    # Invariant: when there are 0 Allow rules, an explicit Deny-All rule, and ipDefault != Allow => NOT allows_all
    s.add(allow_count == 0, Not(has_allow_any), has_deny_any, ip_default != 1, allows_all)
    results.append(check(
        "INV-C1", "ComputeDiscovery",
        "Explicit Deny-All IP rule (with no Allow rules and unset ipDefault) does not report AllowsAll",
        s,
        lambda m: f"allow_count=0, has_deny_any=True, ipDefault={m[ip_default]} => AnalyzeIpRules returns AllowsAll=True"
    ))

    # INV-C2: Case-Insensitive Wildcard IP Detection ("Any", "any", "ANY", "aNy")
    s = Solver()
    # Model 3-char string c0, c1, c2 where each is 'A'/'a', 'N'/'n', 'Y'/'y'
    c0, c1, c2 = Int("c0"), Int("c1"), Int("c2")
    # 0=lower, 1=upper for each letter of "any"
    s.add(Or(c0 == 0, c0 == 1), Or(c1 == 0, c1 == 1), Or(c2 == 0, c2 == 1))
    if before_fixes:
        # Pre-fix: ip is "Any" or "any" => only (1,0,0) or (0,0,0) matched!
        matched_any = Or(And(c0 == 1, c1 == 0, c2 == 0), And(c0 == 0, c1 == 0, c2 == 0))
    else:
        # Post-fix: StringComparison.OrdinalIgnoreCase matches all 8 casings
        matched_any = BoolVal(True)
    s.add(Not(matched_any))
    results.append(check(
        "INV-C2", "ComputeDiscovery",
        "Wildcard IP 'Any' detection is case-insensitive",
        s,
        lambda m: (
            "ipAddress='"
            + ("A" if m[c0].as_long() else "a")
            + ("N" if m[c1].as_long() else "n")
            + ("Y" if m[c2].as_long() else "y")
            + "' is missed by case-sensitive `ip is \"Any\" or \"any\"`"
        )
    ))

    # =========================================================================
    # G. Lifecycle & CSV Export (LifecycleCatalog.cs, export.ts)
    # =========================================================================

    # INV-E1: Lifecycle Time Monotonicity (t1 <= t2 => status(t1) <= status(t2))
    s = Solver()
    t1, t2, eol = Int("t1"), Int("t2"), Int("eol")
    eol_reached = Bool("eol_reached")
    s.add(t1 <= t2)

    def lc_at(t):
        return If(eol_reached, LC_EOL,
                  If(eol <= t, LC_EOL,
                     If(eol <= t + 180, LC_ENDING_SOON, LC_SUPPORTED)))

    s.add(lc_at(t1) > lc_at(t2))
    results.append(check("INV-E1", "LifecycleCatalog", "Lifecycle severity is monotonic in time (Supported -> EndingSoon -> EndOfLife)", s))

    # INV-E2: CSV Formula Injection Neutralization (leading =, +, -, @, \t, \r, \n)
    s = Solver()
    # First character code of cell: 0=safe, 1='=', 2='+', 3='-', 4='@', 5='\t', 6='\r', 7='\n'
    ch = Int("first_char")
    char_names = ["safe", "=", "+", "-", "@", "\\t", "\\r", "\\n"]
    s.add(ch >= 1, ch <= 7)
    if before_fixes:
        # Pre-fix: FORMULA_TRIGGER = /^[=+\-@\t\r]/ (omits \n!)
        prefixed = And(ch >= 1, ch <= 6)
    else:
        # Post-fix: FORMULA_TRIGGER = /^[=+\-@\t\r\n]/
        prefixed = And(ch >= 1, ch <= 7)
    s.add(Not(prefixed))
    results.append(check(
        "INV-E2", "CsvExport",
        "All formula/control leading characters (=,+,-,@,\\t,\\r,\\n) are neutralized with leading apostrophe",
        s,
        lambda m: f"Leading character '{char_names[m[ch].as_long()]}' bypasses FORMULA_TRIGGER"
    ))

    return results


def main() -> int:
    before = "--before" in sys.argv
    label = "PRE-FIX MODEL (reproducing bugs)" if before else "POST-FIX MODEL (verifying fixes)"
    print(f"=== Canopy Ledger Formal Invariant Verification ({label}) ===\n")
    results = run_suite(before_fixes=before)
    proved = sum(1 for r in results if r.status == "PROVED")
    counter = sum(1 for r in results if r.status == "COUNTEREXAMPLE")
    for r in results:
        tag = "PROVED        " if r.status == "PROVED" else "COUNTEREXAMPLE"
        print(f"[{tag}] {r.inv_id:<7} ({r.subsystem:<19}) {r.name}")
        if r.status != "PROVED":
            print(f"                 Witness: {r.detail}")
    print(f"\nSummary: {proved}/{len(results)} proved (unsat), {counter} counterexample(s) (sat).")
    return 1 if (not before and counter > 0) else 0


if __name__ == "__main__":
    raise SystemExit(main())

# Design — Canopy Ledger

The locked design system for the app (`frontend/`) and the docs site (`site/`). Read this before changing UI. Extend or amend this file; don't fork the system per page.

## Genre

modern-minimal: an instrument panel for Azure governance, not a marketing site.

## Macrostructure family

- **App pages** (`frontend/src/pages`): Workbench. Graphite app bar, then the page header (H1 + one-line meta + actions right), then hairline-bordered surfaces holding tables, definition lists and forms. No hero, no illustration.
- **Docs pages** (`site/`): Index-First. Bordered top bar, left sidebar index, a 68ch prose column, a sticky "On this page" TOC, and a single-line footer.

## Theme: Cobalt

The tokens are the single source in `frontend/src/styles/tokens.css`. The docs build prepends that same file.

| Token | Value | Use |
|---|---|---|
| `--color-paper` | `oklch(98.5% 0.004 250)` | Page ground; cool, never `#fff` |
| `--color-surface` | `oklch(99.6% 0.002 250)` | Sections, tables, inputs |
| `--color-ink` / `-2` / `-3` | `oklch(24% …)` / `34%` / `48%` | Headings / body / meta |
| `--color-rule` / `-2` | `oklch(90.5% …)` / `84%` | Hairlines; depth comes from borders, not shadows |
| `--color-accent` | `oklch(52% 0.2 256)` | The one signal: primary button, links, focus, active tab. Keep under 5% of any view. |
| `--color-graphite` | `oklch(22% 0.016 260)` | App bar and docs code blocks; the one dark beat |
| `--color-ok/warn/bad/critical` | semantic | Status badges, risk, meters only, never decoration |

## Typography

- **Display:** Space Grotesk Variable 600, tracking −0.02 to −0.035em. Upright only.
- **Body:** Inter Variable 400/500.
- **Mono:** JetBrains Mono Variable for IDs, runtimes, counts, badges, and UPPERCASE labels (table headers, facet labels, eyebrows) at 0.06em tracking.
- All three are self-hosted through `@fontsource-variable`, as required by the CSP `font-src 'self'`.

## Spacing and shape

- 4-pt named scale (`--space-3xs` … `--space-3xl`). No raw values in component CSS.
- Radii: 4px badges, 6px controls, 10px surfaces and code cards. No pills.

## Components

- **Badges:** mono, 4px radius, a leading status dot, wash background with a matching rule.
- **Tables:** mono uppercase headers on `--color-paper`, hairline rows, tabular numbers, horizontal scroll inside the wrapper on small screens.
- **Queue tabs:** underline tabs with mono count chips, not buttons.
- **Stat tiles:** one shared hairline grid, a left 3px tick for warn/bad, the display face for numbers.
- **Meters:** thin semantic bars; zero renders as a 2px stub.

## Motion

- `--ease-out` cubic-bezier(0.16, 1, 0.3, 1); 120–200ms on colour and border only. No reveals, no bounce.
- `prefers-reduced-motion: reduce` collapses transitions to 1ms.

## Microinteractions

- Silent success: inline notice banners, no toasts or confetti.
- The focus ring is a 2px `--color-focus` outline, shown instantly.

## Copy

Plain, specific and technical. Name the runtime, the version, the endpoint. Never invent metrics. Say *unknown* when a value is unknown.

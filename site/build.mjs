// Static docs build: Markdown in site/content -> HTML in site/dist.
// No client framework; one small script for the mobile nav + copy buttons.
import { cpSync, existsSync, mkdirSync, readFileSync, readdirSync, rmSync, writeFileSync } from "node:fs";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";
import { Marked } from "marked";

const root = dirname(fileURLToPath(import.meta.url));
const out = join(root, "dist");
const base = (process.env.DOCS_BASE ?? "/canopy-ledger/").replace(/\/?$/, "/");
const repo = "https://github.com/jusso-dev/canopy-ledger";

// Order and grouping of the sidebar. Slug = file name without .md.
const NAV = [
  ["Start", ["index", "quickstart", "concepts"]],
  ["Using it", ["register", "threat-landscape", "reviews-and-tags"]],
  ["Operate", ["deploy", "configuration", "security"]],
  ["Reference", ["architecture", "api", "changelog"]],
];

const escapeHtml = (s) =>
  s.replace(/&/g, "&amp;").replace(/</g, "&lt;").replace(/>/g, "&gt;").replace(/"/g, "&quot;");

const decodeEntities = (s) =>
  s
    .replace(/&#39;|&apos;/g, "'")
    .replace(/&quot;/g, '"')
    .replace(/&lt;/g, "<")
    .replace(/&gt;/g, ">")
    .replace(/&amp;/g, "&");

const slugify = (text) =>
  text
    .toLowerCase()
    .replace(/<[^>]+>/g, "")
    .replace(/&[a-z]+;/g, "")
    .replace(/[^a-z0-9]+/g, "-")
    .replace(/^-|-$/g, "");

function parseFrontMatter(raw) {
  const m = raw.match(/^---\n([\s\S]*?)\n---\n/);
  if (!m) return { meta: {}, body: raw };
  const meta = Object.fromEntries(
    m[1].split("\n").map((line) => {
      const i = line.indexOf(":");
      return [line.slice(0, i).trim(), line.slice(i + 1).trim()];
    })
  );
  return { meta, body: raw.slice(m[0].length) };
}

function render(body) {
  const toc = [];
  const marked = new Marked({
    gfm: true,
    renderer: {
      heading({ tokens, depth }) {
        const text = this.parser.parseInline(tokens);
        const plain = decodeEntities(text.replace(/<[^>]+>/g, ""));
        const id = slugify(plain.replace(/'/g, ""));
        if (depth === 2 || depth === 3) toc.push({ depth, id, text: plain });
        if (depth === 1) return `<h1>${text}</h1>\n`;
        return `<h${depth} id="${id}"><a class="anchor" href="#${id}" aria-hidden="true" tabindex="-1">#</a>${text}</h${depth}>\n`;
      },
      code({ text, lang }) {
        const label = lang ? `<span class="code-lang">${escapeHtml(lang)}</span>` : "";
        return `<figure class="code">${label}<button type="button" class="copy" aria-label="Copy code">Copy</button><pre><code${
          lang ? ` class="language-${escapeHtml(lang)}"` : ""
        }>${escapeHtml(text)}</code></pre></figure>\n`;
      },
      table(token) {
        const html = this.constructor.prototype.table.call(this, token);
        return `<div class="table-scroll">${html}</div>`;
      },
      link({ href, title, tokens }) {
        const text = this.parser.parseInline(tokens);
        let url = href;
        if (/^[a-z0-9-]+\.md(#.*)?$/.test(href)) {
          const [file, hash = ""] = href.split("#");
          const slug = file.replace(/\.md$/, "");
          url = `${base}${slug === "index" ? "" : `${slug}/`}${hash ? `#${hash}` : ""}`;
        }
        const external = /^https?:\/\//.test(url);
        return `<a href="${escapeHtml(url)}"${title ? ` title="${escapeHtml(title)}"` : ""}${
          external ? ' rel="noopener noreferrer"' : ""
        }>${text}</a>`;
      },
      blockquote({ tokens }) {
        const inner = this.parser.parse(tokens);
        const m = inner.match(/^<p>\[!(NOTE|WARNING|LIMIT)\]\s*/);
        if (!m) return `<blockquote>${inner}</blockquote>`;
        const kind = m[1].toLowerCase();
        const label = { note: "Note", warning: "Warning", limit: "Limit" }[kind];
        return `<aside class="callout callout-${kind}"><p class="callout-label">${label}</p><p>${inner.slice(m[0].length)}</aside>`;
      },
    },
  });
  // Raw HTML blocks (e.g. the home index list) can use relative .md links too.
  const html = marked
    .parse(body)
    .replace(/href="([a-z0-9-]+)\.md(#[^"]*)?"/g, (_, slug, hash = "") => `href="${pageHref(slug)}${hash}"`)
    .replace(/src="\/assets\//g, `src="${base}assets/`);
  return { html, toc };
}

function pageHref(slug) {
  return `${base}${slug === "index" ? "" : `${slug}/`}`;
}

function layout({ slug, meta, html, toc, pages }) {
  const title = meta.title ?? slug;
  const flat = NAV.flatMap(([, slugs]) => slugs);
  const i = flat.indexOf(slug);
  const prev = i > 0 ? pages[flat[i - 1]] : null;
  const next = i < flat.length - 1 ? pages[flat[i + 1]] : null;

  const sidebar = NAV.map(
    ([group, slugs]) => `<div class="nav-group"><p class="nav-label">${group}</p><ul>${slugs
      .map((s) => {
        const p = pages[s];
        const current = s === slug ? ' aria-current="page"' : "";
        return `<li><a href="${pageHref(s)}"${current}>${escapeHtml(p.meta.nav ?? p.meta.title)}</a></li>`;
      })
      .join("")}</ul></div>`
  ).join("");

  const tocHtml =
    toc.length > 1
      ? `<nav class="toc" aria-label="On this page"><p class="nav-label">On this page</p><ul>${toc
          .map((t) => `<li class="toc-${t.depth}"><a href="#${t.id}">${escapeHtml(t.text)}</a></li>`)
          .join("")}</ul></nav>`
      : "";

  const pager = `<nav class="pager" aria-label="Pagination">${
    prev ? `<a class="pager-prev" href="${pageHref(prev.slug)}"><span>Previous</span>${escapeHtml(prev.meta.title)}</a>` : "<span></span>"
  }${next ? `<a class="pager-next" href="${pageHref(next.slug)}"><span>Next</span>${escapeHtml(next.meta.title)}</a>` : ""}</nav>`;

  return `<!doctype html>
<html lang="en-AU">
<head>
<meta charset="utf-8" />
<meta name="viewport" content="width=device-width, initial-scale=1" />
<title>${escapeHtml(title)}${slug === "index" ? "" : " · Canopy Ledger docs"}</title>
<meta name="description" content="${escapeHtml(meta.description ?? "")}" />
<link rel="icon" href="${base}assets/mark.svg" type="image/svg+xml" />
<link rel="stylesheet" href="${base}assets/docs.css" />
</head>
<body class="${slug === "index" ? "is-home" : ""}">
<a class="skip" href="#content">Skip to content</a>
<header class="topbar">
  <div class="topbar-inner">
    <a class="brand" href="${base}">Canopy Ledger <span>docs</span></a>
    <nav class="topnav" aria-label="Primary">
      <a href="${pageHref("quickstart")}">Quickstart</a>
      <a href="${pageHref("threat-landscape")}">Threat landscape</a>
      <a href="${pageHref("api")}">API</a>
      <a href="${repo}" rel="noopener noreferrer">GitHub</a>
    </nav>
    <button type="button" class="menu" aria-expanded="false" aria-controls="sidebar">Menu</button>
  </div>
</header>
<div class="shell">
  <aside class="sidebar" id="sidebar" aria-label="Documentation">${sidebar}</aside>
  <main id="content" class="content">
    <article class="prose">
${html}
    </article>
    <p class="edit"><a href="${repo}/edit/main/site/content/${slug}.md" rel="noopener noreferrer">Edit this page on GitHub</a></p>
    ${pager}
  </main>
  ${tocHtml}
</div>
<footer class="foot"><div class="foot-inner"><span>Canopy Ledger · Apache-2.0</span><a href="${repo}" rel="noopener noreferrer">github.com/jusso-dev/canopy-ledger</a></div></footer>
<script src="${base}assets/docs.js" defer></script>
</body>
</html>
`;
}

// ---- build ----
rmSync(out, { recursive: true, force: true });
mkdirSync(join(out, "assets", "fonts"), { recursive: true });

const pages = {};
for (const file of readdirSync(join(root, "content")).filter((f) => f.endsWith(".md"))) {
  const slug = file.replace(/\.md$/, "");
  const { meta, body } = parseFrontMatter(readFileSync(join(root, "content", file), "utf8"));
  pages[slug] = { slug, meta, body };
}

const missing = NAV.flatMap(([, s]) => s).filter((s) => !pages[s]);
if (missing.length) throw new Error(`Missing content pages: ${missing.join(", ")}`);

for (const page of Object.values(pages)) {
  const { html, toc } = render(page.body);
  const dir = page.slug === "index" ? out : join(out, page.slug);
  mkdirSync(dir, { recursive: true });
  writeFileSync(join(dir, "index.html"), layout({ ...page, html, toc, pages }));
}

// Assets: shared tokens from the app + docs CSS/JS + self-hosted fonts.
const tokens = readFileSync(join(root, "..", "frontend", "src", "styles", "tokens.css"), "utf8");
const fontFaces = [
  ["Space Grotesk Variable", "space-grotesk", "space-grotesk-latin-wght-normal.woff2"],
  ["Inter Variable", "inter", "inter-latin-wght-normal.woff2"],
  ["JetBrains Mono Variable", "jetbrains-mono", "jetbrains-mono-latin-wght-normal.woff2"],
]
  .map(([family, pkg, file]) => {
    cpSync(join(root, "node_modules", "@fontsource-variable", pkg, "files", file), join(out, "assets", "fonts", file));
    return `@font-face{font-family:"${family}";font-style:normal;font-display:swap;font-weight:100 900;src:url(./fonts/${file}) format("woff2-variations");}`;
  })
  .join("\n");

writeFileSync(
  join(out, "assets", "docs.css"),
  `${fontFaces}\n${tokens}\n${readFileSync(join(root, "assets", "docs.css"), "utf8")}`
);
for (const asset of ["docs.js", "mark.svg"]) {
  cpSync(join(root, "assets", asset), join(out, "assets", asset));
}
if (existsSync(join(root, "assets", "img"))) cpSync(join(root, "assets", "img"), join(out, "assets", "img"), { recursive: true });
writeFileSync(join(out, ".nojekyll"), "");
writeFileSync(
  join(out, "404.html"),
  layout({
    slug: "404",
    meta: { title: "Page not found" },
    html: `<h1>Page not found</h1><p>That page doesn't exist. Start from the <a href="${base}">docs home</a>.</p>`,
    toc: [],
    pages,
  })
);

console.log(`Built ${Object.keys(pages).length} pages -> ${out} (base ${base})`);

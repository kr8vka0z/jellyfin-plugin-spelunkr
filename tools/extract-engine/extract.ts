// extract.ts: cuts Spelunkr's schedule engine VERBATIM out of the spelunkr.tv JavaScript bundle into engine.js.
//   bun tools/extract-engine/extract.ts [--bundle <file or URL>] [--out <path>]
// With no --bundle it reads https://spelunkr.tv/, finds the main bundle in index.html and downloads it.
// Default --out is the plugin's embedded copy. Exits non-zero, naming the anchor, if anything is not found.
//
// Why verbatim: the plugin must schedule exactly like the site. Copying their code (instead of porting it)
// means a change on their side is fixed by re-running this script, not by re-deriving the algorithm.
//
// ponytail: the anchors below are regexes over minified code. They lean on values and string literals that
// survive a rebuild (2500/1500/55 slide timing, "channelId", archive.org URL, "e.bumps||[]"), but a rebuild
// that renames locals or reorders code can still break a match. That failure is loud on purpose: re-read the
// bundle, adjust the regex, re-run. The exported names are stable aliases, so schedule.js never changes for a rename.
import { writeFileSync } from "node:fs";
import { resolve } from "node:path";
import { politeFetch } from "../oracle/polite-fetch.ts";

const args = process.argv.slice(2);
const opt = (name: string) => {
  const i = args.indexOf(name);
  return i >= 0 ? args[i + 1] : undefined;
};
const SITE = "https://spelunkr.tv/";
const out = opt("--out") ?? resolve(import.meta.dir, "../../Jellyfin.Plugin.Spelunkr/Schedule/engine.js");

function fail(msg: string): never {
  console.error(`extract-engine: ${msg}`);
  process.exit(1);
}

async function fetchText(url: string) {
  const r = await politeFetch(url);
  if (!r.ok) fail(`GET ${url} -> HTTP ${r.status}`);
  return r.text();
}

async function loadBundle(): Promise<string> {
  const given = opt("--bundle");
  if (given && !/^https?:/.test(given)) return Bun.file(given).text();
  if (given) return fetchText(given);
  const html = await fetchText(SITE);
  const m = html.match(/<script[^>]+type="module"[^>]+src="([^"]+\.js)"/);
  if (!m) fail(`no <script type="module" src=...> in ${SITE}`);
  const url = new URL(m[1], SITE).href;
  console.error(`extract-engine: bundle ${url}`);
  return fetchText(url);
}

const src = await loadBundle();

// Every anchor must match exactly once; two matches means the regex is no longer specific enough.
function once(label: string, re: RegExp, text = src): RegExpExecArray {
  const all = [...text.matchAll(new RegExp(re.source, "g"))];
  if (all.length !== 1) fail(`anchor "${label}" matched ${all.length} times (want 1): ${re.source}`);
  return all[0] as RegExpExecArray;
}

// Identifiers are [\w$]+, not \w+: minifiers use `$` in names (e.g. `$s`), and \w does not match it.
// Slice 1: bump-clip helpers, constants, RNG, bump/ad planners, version registry, cycle builder, lookup (Qt) and
// walker (to). Since the 2026-11-09 build the bump planner asks the bump-clip helpers which music track a clip names,
// so the slice starts at their list of clip looks, and the minifier folds the timing constants into that same
// `const` (hence the lookbehind instead of a leading "const "). Since the 2026-11-10 build that `const` opens with the
// clip's word positions and the looks list has grown ("widen"), so the anchor allows other lists before it and more
// looks after the first four.
const start1 = once("bump-clip looks", /const (?:[\w$]+=\[[^\]]*\],)*([\w$]+)=\["flash","duotone","zoom","duozoom"[,\]]/);
const timing = once("slide-timing constants", /(?<=const |,)[\w$]+=2500,[\w$]+=1500,[\w$]+=55,([\w$]+)=300,[\w$]+=2e3,([\w$]+)=3500,([\w$]+)=1e3,/);
// Since the 2026-12-27 build the audio picker reads a table of playable windows per music track (and helpers around it)
// that sits just before the looks list, so when that table is there the cut starts at it instead.
const windows = [...src.matchAll(/const [\w$]+="https:\/\/archive\.org\/download\/",[\w$]+=\{/g)];
if (windows.length > 1) fail(`anchor "audio windows" matched ${windows.length} times (want 0 or 1)`);
const cutFrom = Math.min(windows[0]?.index ?? Infinity, start1.index);
const walker = once("schedule walker", /function\*([\w$]+)\(e,t\)\{let n=t;for\(;;\)\{const r=([\w$]+)\(e,n\);yield r,n=r\.endMs\}\}/);
// Slice 2: archive.org download URL.
const url = once("archive.org url", /function ([\w$]+)\(e,t\)\{return`https:\/\/archive\.org\/download\/\$\{e\}\/\$\{encodeURIComponent\(t\)\}`\}/);
// Slice 3: manifest + platform + lineup pointer -> version object. Since the 2026-11-17 build the bundler lowers `??`
// to a temp, so the body may open with `var i;`.
const build = once("version builder", /function ([\w$]+)\(e,t,n\)\{(?:var [\w$]+;)?const r=e\.bumps\|\|\[\],s=\(t==null\?void 0:t\.bumps\)\|\|\[\];/);
// It ends at its matching `}`: the 2026-12-27 build added fields after `engine:e.engine`, so that text no longer
// marks the end. ponytail: braces are counted without skipping strings; the builder has no braces inside strings,
// and the `engine:e.engine` check below stops a cut that ends early.
let buildEnd = build.index + build[0].indexOf("{");
for (let depth = 0; buildEnd < src.length; buildEnd++) {
  if (src[buildEnd] === "{") depth++;
  else if (src[buildEnd] === "}" && --depth === 0) break;
}
if (!src.slice(build.index, buildEnd).includes("engine:e.engine")) fail(`version builder has no "engine:e.engine" before its end`);

const end1 = walker.index + walker[0].length;
if (!(start1.index < timing.index && timing.index < end1)) fail("bump-clip looks, timing constants and walker are out of order; bundle layout changed");
const slice1 = src.slice(cutFrom, end1);
const slice2 = url[0];
const slice3 = src.slice(build.index, buildEnd + 1);

// Names the glue needs, looked up inside slice 1 so they refer to the code we actually cut.
const inSlice1 = (label: string, re: RegExp) => once(label, re, slice1);
const registry = inSlice1("registry", /function ([\w$]+)\(e,t=\[\]\)\{const n=\{channelId:e,versions:\[\]\};for\(const r of t\)([\w$]+)\(n,r\);return n\}/);
const slideMs = inSlice1("slide length", /function ([\w$]+)\(e\)\{return Math\.max\([\w$]+,[\w$]+\+e\.length\*[\w$]+\)\}const ([\w$]+)=1e3,/);

const [, gapName, leadInName, tailAName] = timing;
const names = {
  createRegistry: registry[1],
  addVersion: registry[2],
  lookup: walker[2],
  walk: walker[1],
  buildVersion: build[1],
  archiveUrl: url[1],
  slideMs: slideMs[1],
  LEAD_IN_MS: leadInName,
  TAIL_A_MS: tailAName,
  TAIL_B_MS: slideMs[2],
  GAP_MS: gapName,
};

// The bump-clip helpers the site's bump renderer uses (2026-11-09 build), keyed on the property names they read, which
// survive a rebuild. They go on their own export line so the line above keeps its shape. `[^}]*?` keeps each match
// inside one function body.
const clips = {
  clipOf: inSlice1("clip of a bump", /function ([\w$]+)\(e\)\{[^}]*?\.under\)===!0/)[1],
  clipSpan: inSlice1("clip span", /function ([\w$]+)\(e,t(?:,n=null)?\)\{[^}]*?phase==="channel"[^}]*?motionEndS:/)[1],
  clipAt: inSlice1("clip time", /function ([\w$]+)\(e,t,n,r=null\)\{[^}]*?playing:!1/)[1],
  holdStep: inSlice1("hold step", /(?:const |,)([\w$]+)=\(e,t\)=>!e\|\|t<e\.first\+e\.motion\?-1:/)[1],
  wordsHidden: inSlice1("words hidden", /(?:const |,)([\w$]+)=\(e,t\)=>[\w$]+\(e,t\)&&!e\.wordsOver/)[1],
  // The looks the engine accepts, so a test can fail when the site adds one the plugin does not draw.
  clipLooks: start1[1],
};

const exportsOf = (o: Record<string, string>) => Object.entries(o).map(([alias, name]) => `${name} as ${alias}`).join(", ");
const text = [
  "// engine.js: Spelunkr's schedule engine, cut VERBATIM from the spelunkr.tv bundle by tools/extract-engine.",
  "// Generated file: do not edit by hand. Re-run `bun tools/extract-engine/extract.ts` instead.",
  slice1,
  slice2,
  slice3 + ";",
  `export { ${exportsOf(names)} };`,
  `export { ${exportsOf(clips)} };`,
  "",
].join("\n");

writeFileSync(out, text);
console.error(`extract-engine: wrote ${out} (${text.length} bytes)`);

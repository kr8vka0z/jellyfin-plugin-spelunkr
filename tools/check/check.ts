// check.ts: the daily "has Spelunkr changed under us?" check, run by .github/workflows/spelunkr-check.yml.
//   bun tools/check/check.ts [--channel <id>] [--report report.md] [--skip-live] [--simulate-break]
// Four checks, each reported separately, exit 1 if any fails:
//   data:    every lineup channel's own fields have the types the plugin reads, and the manifests, platform and
//            details files of every channel the plugin offers (or just --channel) still have every field it reads
//   engine:  every manifest's "engine" is still a number the embedded engine.js supports
//   extract: the engine can still be cut from the live spelunkr.tv bundle. Different code is only a note, not a
//            failure: every alarm so far was a rebuild with the schedule unchanged, and "live" decides that
//   live:    for every channel (or just --channel), a headless browser on spelunkr.tv/<channel> plays the same
//            archive.org file, at the same moment (within 10 s), as the embedded engine says should be on. A film
//            archive.org has removed is only a note when it is the engine's pick too (gone.ts)
// The log gets the whole report; --report gets it with repeated problems counted and cut to fit a GitHub issue.
import { readFileSync, writeFileSync, mkdtempSync } from "node:fs";
import { tmpdir } from "node:os";
import { join, resolve } from "node:path";
import { segmentAt } from "../../Jellyfin.Plugin.Spelunkr/Schedule/schedule.js";
import { loadVersions, readText, toChannel, type LoadedVersion } from "../oracle/data.ts";
import { runLive, type Result } from "./live-pool.ts";
import { fitReport, groupProblems, lineupProblems, offered } from "./rules.ts";
import { goneFromArchive } from "./gone.ts";

// Engine versions the embedded engine.js was extracted from and verified against.
// 6 (2026-12-28) only changes how audio-overlay channels pick songs; the plugin doesn't offer those channels.
// 7 (2026-12-30) plans ad breaks in pairs (`ads.pairMs`); the engine still hands out one ad segment at a time.
const SUPPORTED_ENGINES = [5, 6, 7];
const LIVE_TOLERANCE_S = 10;

const args = process.argv.slice(2);
const flag = (name: string) => args.includes(name);
const opt = (name: string) => (args.includes(name) ? args[args.indexOf(name) + 1] : undefined);
const only = opt("--channel");
// Pages open at once. Each can take 5 minutes, so one at a time would take hours when channels sit on long bumps.
const LIVE_AT_ONCE = 5;
const repo = resolve(import.meta.dir, "../..");

const results: Result[] = [];
async function attempt(name: string, fn: () => Promise<string>): Promise<Result> {
  try {
    return { name, ok: true, details: await fn() };
  } catch (e) {
    return { name, ok: false, details: e instanceof Error ? e.message : String(e) };
  }
}
const check = async (name: string, fn: () => Promise<string>) => results.push(await attempt(name, fn));

// --- data -------------------------------------------------------------------------------------------------
const problems: string[] = [];
function expect(where: string, obj: any, field: string, type: "string" | "number" | "integer" | "array" | "object", optional = false) {
  const v = obj?.[field];
  if (v === undefined && optional) return;
  const ok = type === "array" ? Array.isArray(v) : type === "integer" ? Number.isInteger(v) : type === "object" ? v !== null && typeof v === "object" : typeof v === type;
  if (!ok) problems.push(`${where}.${field}: expected ${type}, got ${JSON.stringify(v)?.slice(0, 80)}`);
}

let lineup: any;
let channelIds: string[] = [];
const manifests = new Map<string, LoadedVersion[]>();
// Break-clip looks and word positions the plugin draws (BumpClipVideo.Looks, BumpCards). The engine turns an unknown
// look into "flash" and drops an unknown position, so a new one would play wrong without anything failing.
const DRAWN: Record<string, unknown[]> = { look: ["flash", "duotone", "zoom", "duozoom", "widen", "wide"], wordsAt: ["centre", "lower"], wordsEdge: ["stroke"] };

await check("data", async () => {
  lineup = JSON.parse(await readText("lineup.json"));
  expect("lineup", lineup, "audioBase", "string");
  expect("lineup", lineup, "channels", "array");
  // Every channel, offered or not: the plugin reads the whole lineup at once.
  problems.push(...lineupProblems(Array.isArray(lineup.channels) ? lineup.channels : []));
  channelIds = only ? [only] : (lineup.channels ?? []).filter(offered).map((c: any) => c.id);
  if (!channelIds.length) throw new Error("no channels to check");
  const platformsChecked = new Set<string>();
  for (const channelId of channelIds) {
    const ch = lineup.channels?.find((c: any) => c.id === channelId);
    if (!ch) {
      problems.push(`channel "${channelId}" is not in lineup.json any more`);
      continue;
    }
    // An offered channel needs these present, not only well typed.
    for (const f of ["name", "color"] as const) expect(`channel ${channelId}`, ch, f, "string");
    expect(`channel ${channelId}`, ch, "dial", "integer");
    expect(`channel ${channelId}`, ch, "versions", "array");
    if (ch.logomark?.type === "pixel") expect(`channel ${channelId}.logomark`, ch.logomark, "rows", "array");
    if (!/^#[0-9a-fA-F]{6}$/.test(ch.color ?? "")) problems.push(`channel ${channelId}.color: not #RRGGBB: ${ch.color}`);
    if (!ch.versions?.length) problems.push(`channel ${channelId}.versions: empty`);
    for (const p of ch.versions ?? []) {
      const w = `${channelId} v${p.v}`;
      expect(w, p, "v", "integer");
      expect(w, p, "manifest", "string");
      expect(w, p, "epochMs", "integer");
      expect(w, p, "effectiveAtMs", "integer", true);
      expect(w, p, "startIndex", "integer", true);
      expect(w, p, "details", "string", true);
    }
    // ponytail: the shared platform file is fetched once per channel (about 27 KB x 35 a day). If that grows, pass
    // loadVersions a caching read.
    const loaded = await loadVersions(ch.versions ?? [], readText, true);
    for (const { pointer: p, text, platform, details } of loaded) {
      const w = `${channelId} v${p.v}`;
      const m = JSON.parse(text);
      expect(w, m, "items", "array");
      expect(w, m, "bumps", "array");
      expect(w, m, "audio", "array");
      expect(w, m, "platform", "string");
      expect(w, m, "ads", "object", true);
      expect(w, m, "block", "object", true);
      for (const [i, it] of (m.items ?? []).entries()) {
        for (const f of ["id", "title"] as const) expect(`${w} items[${i}]`, it, f, "string");
        if (typeof (it.mp4 ?? it.file) !== "string") problems.push(`${w} items[${i}]: no mp4 or file name`);
        expect(`${w} items[${i}]`, it, "duration", "integer");
        expect(`${w} items[${i}]`, it, "inS", "number", true);
      }
      for (const [i, b] of (m.bumps ?? []).entries()) expect(`${w} bumps[${i}]`, b, "slides", "array");
      for (const b of m.bumps ?? [])
        for (const s of Array.isArray(b?.slides) ? b.slides : [])
          for (const [f, drawn] of Object.entries(DRAWN))
            if (s?.clip && s[f] != null && !drawn.includes(s[f])) problems.push(`${w} bump ${b.id}: clip ${f} ${JSON.stringify(s[f])} is not one the plugin draws`);
      for (const [i, a] of (m.audio ?? []).entries()) expect(`${w} audio[${i}]`, a, "filename", "string");
      for (const [i, s] of (m.ads?.slices ?? []).entries()) {
        for (const f of ["tape", "file"] as const) expect(`${w} ads.slices[${i}]`, s, f, "string");
        for (const f of ["inMs", "lengthMs"] as const) expect(`${w} ads.slices[${i}]`, s, f, "integer");
      }
      for (const [i, st] of (m.block?.stings ?? []).entries()) {
        expect(`${w} block.stings[${i}]`, st, "track", "string");
        expect(`${w} block.stings[${i}]`, st, "startMs", "integer");
      }
      // The platform file holds the network-wide bumps; without it the engine silently drops bumps and ads.
      if (platform !== null && !platformsChecked.has(m.platform)) {
        platformsChecked.add(m.platform);
        const pl = JSON.parse(platform);
        expect(`${w} ${m.platform}`, pl, "bumps", "array");
        expect(`${w} ${m.platform}`, pl, "audio", "array");
      }
      if (details !== null) {
        const d = JSON.parse(details);
        expect(`${w} ${p.details}`, d, "items", "array");
        if (Array.isArray(d.items) && Array.isArray(m.items) && d.items.length !== m.items.length)
          problems.push(`${w} ${p.details}: ${d.items.length} entries for ${m.items.length} items (descriptions would go to the wrong films)`);
      }
    }
    manifests.set(channelId, loaded);
  }
  if (problems.length) throw new Error(problems.join("\n"));
  return `lineup generated ${lineup.generatedAt}; ${channelIds.length} channels: ${channelIds.join(", ")}`;
});

// --- engine -----------------------------------------------------------------------------------------------
await check("engine", async () => {
  // Manifests only, like the site (it reloads for a manifest engine above its own and never reads the lineup's:
  // 2026-12-29 the lineup said 7 while every manifest and the site's code stayed at 5 and 6, #85).
  const seen = new Set([...manifests.values()].flat().map((m) => JSON.parse(m.text).engine));
  if (!seen.size) throw new Error("no manifests loaded");
  const bad = [...seen].filter((e) => !SUPPORTED_ENGINES.includes(e));
  if (bad.length) throw new Error(`Spelunkr now reports engine ${bad.join(", ")}; the embedded engine.js was verified for ${SUPPORTED_ENGINES.join(", ")}`);
  return `engine ${[...seen].join(", ")}`;
});

// --- extract ----------------------------------------------------------------------------------------------
await check("extract", async () => {
  const out = join(mkdtempSync(join(tmpdir(), "spelunkr-")), "engine.js");
  const run = Bun.spawnSync(["bun", join(repo, "tools/extract-engine/extract.ts"), "--out", out], { stderr: "pipe" });
  if (run.exitCode !== 0) throw new Error(`extract-engine failed:\n${run.stderr.toString()}`);
  const embedded = join(repo, "Jellyfin.Plugin.Spelunkr/Schedule/engine.js");
  if (readFileSync(out, "utf8") === readFileSync(embedded, "utf8")) return "live bundle yields the embedded engine.js";
  const diff = Bun.spawnSync(["diff", "-u", embedded, out]).stdout.toString();
  return (
    "NOTE: spelunkr.tv's engine code differs from the embedded copy. Not a failure on its own: the live check below " +
    "says whether the schedule actually changed.\n```diff\n" + diff.slice(0, 6000) + "\n```"
  );
});

// --- live -------------------------------------------------------------------------------------------------
if (!flag("--skip-live")) {
  const { chromium } = await import("playwright");
  const browser = await chromium.launch({ args: ["--autoplay-policy=no-user-gesture-required"] });
  const liveCheck = (channelId: string) =>
      attempt(`live: ${channelId}`, async () => {
        const channel = toChannel(channelId, manifests.get(channelId) ?? []);
        const page = await browser.newPage();
        try {
          await page.goto(`https://spelunkr.tv/${channelId}`, { waitUntil: "domcontentloaded" });
          // Bumps and cards have no video file, so wait (up to 5 minutes) until the site plays an archive.org video.
          let lastSeen = "nothing";
          let mismatches = 0;
          let deadChecked = ""; // a failed file is asked about once, not every 5 s
          for (let i = 0; i < 60; i++) {
            await page.waitForTimeout(5000);
            const s = await page.evaluate(() => {
              const vs = [...document.querySelectorAll("video")].filter((v) => v.currentSrc.includes("archive.org"));
              const v = vs.find((v) => !v.paused && v.readyState >= 2);
              const dead = vs.find((v) => v.error);
              return v ? { now: Date.now(), src: v.currentSrc, t: v.currentTime } : dead ? { now: Date.now(), dead: dead.currentSrc } : null;
            });
            if (!s) continue;
            const want = JSON.parse(segmentAt(channel, s.now, lineup.audioBase));
            if ("dead" in s) {
              if (s.dead !== deadChecked) {
                deadChecked = s.dead;
                if (await goneFromArchive(s.dead, want.url))
                  return `NOTE: spelunkr.tv can't play ${s.dead} either: archive.org no longer has it. The plugin follows the same schedule, so there is nothing to fix here.`;
              }
              continue;
            }
            const wantS = (want.inMs + want.offsetMs) / 1000;
            lastSeen = `site plays ${s.src} at ${s.t.toFixed(1)} s; engine says ${want.kind} ${want.url ?? want.id} at ${wantS.toFixed(1)} s`;
            if (want.kind !== "show" && want.kind !== "ad") continue; // caught a hand-over to a bump or card; look again
            if (s.src === want.url && Math.abs(s.t - wantS) <= LIVE_TOLERANCE_S) return lastSeen;
            // The site runs about a second behind the engine, so a sample taken at a hand-over (film to ad) can
            // disagree for a moment. Only a second disagreement 5 s later counts.
            if (mismatches++ > 0) throw new Error(lastSeen);
          }
          throw new Error(`no playing archive.org video on spelunkr.tv/${channelId} within 5 minutes (last: ${lastSeen})`);
        } finally {
          await page.close();
        }
      });
  try {
    // A minute's wait before the retries: spelunkr.tv's own player sometimes falls 10-40 s behind while a film loads,
    // and an immediate retry caught the same lag (false alarms #31, #50, #53, each passed when rerun minutes later).
    results.push(...(await runLive([...channelIds].sort(), LIVE_AT_ONCE, liveCheck, () => Bun.sleep(60_000))));
  } finally {
    await browser.close();
  }
}

if (flag("--simulate-break")) results.push({ name: "simulated break", ok: false, details: "forced failure (workflow input simulate_break) to prove the issue path" });

const report = (details: (r: Result) => string) =>
  [
    `Spelunkr check, ${new Date().toISOString()}: data and live for ${channelIds.length} channels`,
    "",
    ...results.map((r) => `### ${r.ok ? "PASS" : "FAIL"}: ${r.name}\n\n${details(r)}\n`),
  ].join("\n");
console.log(report((r) => r.details));
const reportPath = opt("--report");
const allProblems = problems.join("\n");
if (reportPath) writeFileSync(reportPath, fitReport(report((r) => (r.name === "data" && r.details === allProblems ? groupProblems(problems) : r.details))));
process.exit(results.every((r) => r.ok) ? 0 : 1);

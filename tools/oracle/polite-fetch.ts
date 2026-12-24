// polite-fetch.ts: fetch that backs off when Spelunkr's hosts answer 429 (Too Many Requests).
// Since 2026-12-23 spelunkr.tv and data.spelunkr.tv rate-limit GitHub's runner addresses, and the daily check
// failed on a single 429 (#77, #78). Waiting and asking again honours their limit; it does not get around it.
// Kept apart from data.ts so extract.ts can use it without loading engine.js, the file it may be rewriting.

const TRIES = 4;
const MAX_WAIT_MS = 60_000;

/** Like fetch, but on HTTP 429 waits (Retry-After seconds if given, else 5 s, 10 s, 20 s; at most 60 s) and retries, 4 tries in all. */
export async function politeFetch(url: string, init?: RequestInit, sleep = (ms: number) => Bun.sleep(ms)): Promise<Response> {
  for (let attempt = 1; ; attempt++) {
    const r = await fetch(url, init);
    if (r.status !== 429 || attempt >= TRIES) return r;
    const after = Number(r.headers.get("retry-after"));
    await sleep(Math.min(Number.isFinite(after) && after > 0 ? after * 1000 : 5000 * 2 ** (attempt - 1), MAX_WAIT_MS));
  }
}

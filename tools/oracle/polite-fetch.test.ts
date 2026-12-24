import { afterEach, expect, test } from "bun:test";
import { politeFetch } from "./polite-fetch.ts";

const realFetch = globalThis.fetch;
afterEach(() => {
  globalThis.fetch = realFetch;
});

function serve(...statuses: [number, Record<string, string>?][]) {
  let i = 0;
  globalThis.fetch = (async () => {
    const [status, headers] = statuses[Math.min(i++, statuses.length - 1)];
    return new Response("x", { status, headers });
  }) as typeof fetch;
  return () => i;
}

test("waits out 429s (Retry-After first, then doubling) and returns the success", async () => {
  const calls = serve([429, { "retry-after": "2" }], [429], [200]);
  const waits: number[] = [];
  const r = await politeFetch("https://x/", undefined, 4, async (ms) => void waits.push(ms));
  expect(r.status).toBe(200);
  expect(calls()).toBe(3);
  expect(waits).toEqual([2000, 10000]);
});

test("gives up after `tries` and hands back the 429; other errors are not retried", async () => {
  let calls = serve([429]);
  expect((await politeFetch("https://x/", undefined, 3, async () => {})).status).toBe(429);
  expect(calls()).toBe(3);
  calls = serve([404]);
  expect((await politeFetch("https://x/", undefined, 3, async () => {})).status).toBe(404);
  expect(calls()).toBe(1);
});

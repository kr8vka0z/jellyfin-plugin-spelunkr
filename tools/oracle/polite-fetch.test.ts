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

async function run(waits: number[]) {
  return politeFetch("https://x/", undefined, async (ms) => void waits.push(ms));
}

test("waits out 429s (Retry-After first, then doubling) and returns the success", async () => {
  const calls = serve([429, { "retry-after": "2" }], [429], [200]);
  const waits: number[] = [];
  expect((await run(waits)).status).toBe(200);
  expect(calls()).toBe(3);
  expect(waits).toEqual([2000, 10000]);
});

test("gives up after 4 tries (5 s, 10 s, 20 s waits) and hands back the 429", async () => {
  const calls = serve([429]);
  const waits: number[] = [];
  expect((await run(waits)).status).toBe(429);
  expect(calls()).toBe(4);
  expect(waits).toEqual([5000, 10000, 20000]);
});

test("caps a long Retry-After at 60 s", async () => {
  serve([429, { "retry-after": "600" }], [200]);
  const waits: number[] = [];
  await run(waits);
  expect(waits).toEqual([60000]);
});

test("does not retry other errors", async () => {
  const calls = serve([404]);
  expect((await run([])).status).toBe(404);
  expect(calls()).toBe(1);
});

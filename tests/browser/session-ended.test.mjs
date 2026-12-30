// Checks what src/Fleeto.Web/wwwroot/js/fleeto.js does while a page tries to get its connection back: an ended session loads the page
// again, which leads to the sign-in page, and anything else is left to the reconnect of the page itself.
// Run: node --test tests/browser/session-ended.test.mjs
import { test } from "node:test";
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { runInNewContext } from "node:vm";

const source = readFileSync(new URL("../../src/Fleeto.Web/wwwroot/js/fleeto.js", import.meta.url), "utf8");

/** Loads the script in a page whose reconnect dialog has this display (null: there is none) and runs its timers a few times. */
async function pageWith(display, answer) {
  const seen = { asked: [], reloads: 0 };
  const timers = [];
  const window = { addEventListener() {}, setInterval: (run) => timers.push(run), location: { reload: () => seen.reloads++ } };
  const document = {
    addEventListener() {},
    getElementById: (id) => (id === "components-reconnect-modal" && display !== null ? { style: { display } } : null)
  };
  const fetch = async (url) => {
    seen.asked.push(url);
    return answer();
  };
  runInNewContext(source, { window, document, fetch });
  assert.ok(timers.length > 0);
  for (let i = 0; i < 3; i++) {
    timers.forEach((run) => run());
    await new Promise((done) => setImmediate(done));
  }

  return seen;
}

test("an ended session loads the page again, once", async () => {
  for (const status of [401, 403]) {
    assert.equal((await pageWith("block", () => ({ status }))).reloads, 1);
  }
});

test("a valid session or a server that is away leaves the page alone", async () => {
  for (const answer of [() => ({ status: 200 }), () => ({ status: 502 }), () => { throw new TypeError("Failed to fetch"); }]) {
    const page = await pageWith("block", answer);
    assert.equal(page.asked.length, 3);
    assert.equal(page.reloads, 0);
  }
});

test("a page with its connection asks nothing", async () => {
  assert.deepEqual((await pageWith(null, () => ({ status: 401 }))).asked, []);
  assert.deepEqual((await pageWith("none", () => ({ status: 401 }))).asked, []);
});
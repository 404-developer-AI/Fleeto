// Checks the script of the layout editor of a status page in src/Fleeto.Web/wwwroot/js/status-layout.mjs: where something is dropped
// becomes "before this one", "last in this section" or "into this one". Run: node --test tests/browser/status-layout.test.mjs
import { test } from "node:test";
import assert from "node:assert/strict";
import { attach } from "../../src/Fleeto.Web/wwwroot/js/status-layout.mjs";

function element(dataset, parent, member = false) {
  const self = {
    dataset, nextElementSibling: null, classes: new Set(), members: false,
    classList: { add: (c) => self.classes.add(c), remove: (...c) => c.forEach((x) => self.classes.delete(x)) },
    hasAttribute: (name) => name === "data-member" && member,
    getBoundingClientRect: () => ({ top: 100, height: 40 }),
    querySelector: (selector) => (selector === "[data-member]" && self.members ? {} : null),
    closest: (selector) => {
      const key = selector.slice(6, -1);
      return key in dataset ? self : parent?.closest(selector) ?? null;
    }
  };
  return self;
}

function install() {
  const listeners = {};
  const calls = [];
  const root = { addEventListener: (t, h) => { listeners[t] = h; }, removeEventListener: (t) => { delete listeners[t]; }, contains: () => true };
  const part = attach(root, { invokeMethodAsync: (...a) => { calls.push(a); return Promise.resolve(); } });
  const section = element({ section: "1" });
  const a = element({ tile: "a", drag: "a" }, section);
  const b = element({ tile: "b", drag: "b" }, section);
  a.nextElementSibling = b;
  const drag = (from, over, y) => {
    const event = (target) => ({ target, clientY: y, preventDefault() {}, dataTransfer: { setData() {} } });
    listeners.dragstart(event(from));
    listeners.dragover(event(over));
    const marks = [...over.classes];
    listeners.drop(event(over));
    return marks;
  };
  return { listeners, calls, part, section, a, b, drag };
}

const other = () => element({ tile: "x", drag: "x" });

test("the upper part is before, the lower part before the next one or last, the middle is a bundle", () => {
  const { calls, a, b, drag } = install();
  assert.deepEqual(drag(other(), a, 105), ["drop-before"]);
  assert.deepEqual(drag(other(), a, 135), ["drop-after"]);
  drag(other(), b, 135);
  assert.deepEqual(drag(other(), b, 120), ["drop-onto"]);
  assert.deepEqual(calls, [
    ["Dropped", "x", false, 1, "a", null], ["Dropped", "x", false, 1, "b", null], ["Dropped", "x", false, 1, null, null], ["Dropped", "x", false, 1, null, "b"]
  ]);
  assert.equal(b.classes.size, 0);
});

test("below the name of a bundle is always into it, and an empty place of a section is last", () => {
  const { calls, section, a, drag } = install();
  a.members = true;
  drag(element({ drag: "m" }, null, true), a, 170);
  drag(other(), section, 0);
  assert.deepEqual(calls, [["Dropped", "m", true, 1, null, "a"], ["Dropped", "x", false, 1, null, null]]);
});

test("a tile is not dropped on itself, nothing happens for what was not dragged from here, and dispose stops it", () => {
  const { calls, listeners, part, a, drag } = install();
  drag(a, a, 120);
  listeners.drop({ target: a, clientY: 120, preventDefault() { throw new Error("not ours"); } });
  assert.equal(calls.length, 0);
  part.dispose();
  assert.deepEqual(Object.keys(listeners), []);
});

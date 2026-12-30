// Checks that the remote control viewer (src/Fleeto.Web/wwwroot/js/remote-control-ui.mjs) parses a FrameUpdate the Go endpoint produced
// (agent/internal/screen/tiles.go) into the right tile rectangles, draws each one at its place, and acknowledges the frame once, only
// after the last update. Run: node --test tests/browser/remote-control.test.mjs
import { test } from "node:test";
import assert from "node:assert/strict";

// png and jpeg are the first bytes of an image that says it has this size; nothing decodes them here.
function png(width, height) {
  const b = Buffer.alloc(33);
  b.set([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, 0, 0, 0, 13, 0x49, 0x48, 0x44, 0x52]);
  b.writeUInt32BE(width, 16);
  b.writeUInt32BE(height, 20);
  return b;
}

function jpeg(width, height) {
  const b = Buffer.from([0xff, 0xd8, 0xff, 0xdb, 0, 4, 1, 2, 0xff, 0xc0, 0, 11, 8, 0, 0, 0, 0, 1, 1, 0x11, 0, 0xff, 0xda, 0, 2]);
  b.writeUInt16BE(height, 13);
  b.writeUInt16BE(width, 15);
  return b;
}

// update builds a FrameUpdate as tiles.go does, without the type byte: [x, y, w, h, format, data] per tile, last flag set.
function update(frame, tiles) {
  const head = Buffer.alloc(7);
  head.writeUInt32BE(frame, 0);
  head.writeUInt8(1, 4);
  head.writeUInt16BE(tiles.length, 5);
  return new Uint8Array(Buffer.concat([head, ...tiles.flatMap(([x, y, w, h, format, data]) => {
    const t = Buffer.alloc(13);
    [x, y, w, h].forEach((v, i) => t.writeUInt16BE(v, i * 2));
    t.writeUInt8(format, 8);
    t.writeUInt32BE(data.length, 9);
    return [t, data];
  })]));
}

// A real update built by screen.Encoder and screen.Updates(9, ...): a PNG tile of 64x64 at 0,0 and a JPEG tile of 64x64 at 128,0 (one update, last).
const UPDATE_B64 = "GAAAAAkBAAIAAAAAAEAAQAEAAACPiVBORw0KGgoAAAANSUhEUgAAAEAAAABACAIAAAAlC+aJAAAAVklEQVR4AezPQQ0AIBADwYbgXxey+JyFezSZ1sDOTV6ad2rL5wAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAD7gD8Ag5YBS2sb5+EAAAAASUVORK5CYIIAgAAAAEAAQAIAAALE/9j/2wCEAFA3PEY8MlBGQUZaVVBfeMiCeG5uePWvuZHI//////////////////////////////////////////////////8BVVpaeGl464KC6//////////////////////////////////////////////////////////////////////////AABEIAEAAQAMBIgACEQEDEQH/xAGiAAABBQEBAQEBAQAAAAAAAAAAAQIDBAUGBwgJCgsQAAIBAwMCBAMFBQQEAAABfQECAwAEEQUSITFBBhNRYQcicRQygZGhCCNCscEVUtHwJDNicoIJChYXGBkaJSYnKCkqNDU2Nzg5OkNERUZHSElKU1RVVldYWVpjZGVmZ2hpanN0dXZ3eHl6g4SFhoeIiYqSk5SVlpeYmZqio6Slpqeoqaqys7S1tre4ubrCw8TFxsfIycrS09TV1tfY2drh4uPk5ebn6Onq8fLz9PX29/j5+gEAAwEBAQEBAQEBAQAAAAAAAAECAwQFBgcICQoLEQACAQIEBAMEBwUEBAABAncAAQIDEQQFITEGEkFRB2FxEyIygQgUQpGhscEJIzNS8BVictEKFiQ04SXxFxgZGiYnKCkqNTY3ODk6Q0RFRkdISUpTVFVWV1hZWmNkZWZnaGlqc3R1dnd4eXqCg4SFhoeIiYqSk5SVlpeYmZqio6Slpqeoqaqys7S1tre4ubrCw8TFxsfIycrS09TV1tfY2dri4+Tl5ufo6ery8/T19vf4+fr/2gAMAwEAAhEDEQA/AKgp4pgp4oAeKeKYKeKAHipBUYqQUAPFPFMFPFAGSKeKYKeKAHinimCnigB4qQVGKkFADxTxTBTxQBkinimCnikA8U8UwU8UgHinimCnikMeKeKYKeKkDKFPFMFPFaCHinimCnikA8U8UwU8VIx4p4pgp4pAf//Z";

function installDom() {
  const drawn = [];
  const canvas = {
    width: 0, height: 0, classList: { toggle() {} }, tabIndex: 0,
    getContext: () => ({ drawImage: (bitmap, x, y, w, h) => drawn.push({ x, y, w, h, type: bitmap.type }) }),
    addEventListener() {}, removeEventListener() {}, getBoundingClientRect: () => ({ left: 0, top: 0, width: 100, height: 100 }), focus() {}
  };
  globalThis.document = {
    createElement: (tag) => tag === "canvas" ? canvas : { className: "", style: {}, append() {}, appendChild() {}, addEventListener() {}, replaceChildren() {} }
  };
  globalThis.performance = { now: () => 0 };
  const bitmaps = [];
  globalThis.createImageBitmap = async (blob) => {
    const b = { type: blob.type, close() {} };
    bitmaps.push(b);
    return b;
  };
  return { drawn, decoded: bitmaps };
}

test("an image is decoded only when its own size is that of its tile and the tile is on the screen", async () => {
  const { drawn, decoded } = installDom();
  const { Viewer, imageSize } = await import("../../src/Fleeto.Web/wwwroot/js/remote-control-ui.mjs");
  assert.deepEqual(imageSize(png(512, 64), 1), { width: 512, height: 64 });
  assert.deepEqual(imageSize(jpeg(300, 64), 2), { width: 300, height: 64 });
  assert.equal(imageSize(Buffer.from("no image, only text of some length"), 1), null);
  assert.equal(imageSize(jpeg(300, 64).subarray(0, 12), 2), null);

  // A marker without a length before the frame header: what this reads as a segment holds the size a decoder uses.
  for (const marker of [0x01, 0xd0, 0xd8, 0xc8, 0xcc, 0xf0]) {
    const small = jpeg(64, 64);
    assert.equal(imageSize(Buffer.concat([small.subarray(0, 2), Buffer.from([0xff, marker, 0, 2]), small.subarray(2)]), 2), null);
  }

  const acks = [];
  const viewer = new Viewer({ activity() {}, sendControl() {} }, { replaceChildren() {}, append() {} }, {});
  viewer.render();
  viewer.onInfo({ monitors: [], monitor: 0, width: 640, height: 480 });
  await viewer.onUpdate(update(4, [
    [0, 0, 64, 64, 1, png(64, 64)],
    [0, 0, 1, 1, 1, png(30000, 30000)],
    [0, 0, 64, 64, 2, jpeg(65535, 65535)],
    [600, 0, 64, 64, 1, png(64, 64)],
    [64, 0, 64, 64, 1, Buffer.from("PNGDATA")],
    [576, 416, 64, 64, 2, jpeg(64, 64)]
  ]), (frame) => acks.push(frame));

  assert.equal(decoded.length, 2);
  assert.deepEqual(drawn, [{ x: 0, y: 0, w: 64, h: 64, type: "image/png" }, { x: 576, y: 416, w: 64, h: 64, type: "image/jpeg" }]);
  assert.deepEqual(acks, [4], "the frame is acknowledged, so the session goes on");
});

test("a screen with too many pixels in all gets no canvas", async () => {
  installDom();
  const { Viewer } = await import("../../src/Fleeto.Web/wwwroot/js/remote-control-ui.mjs");
  const viewer = new Viewer({ activity() {}, sendControl() {} }, { replaceChildren() {}, append() {} }, {});
  viewer.render();
  viewer.onInfo({ monitors: [], monitor: 0, width: 3 * 7680, height: 4320 }); // a side above the limit
  viewer.onInfo({ monitors: [], monitor: 0, width: 16384, height: 16384 });
  assert.equal(viewer.width, 0);
  viewer.onInfo({ monitors: [], monitor: 0, width: 2 * 7680, height: 4320 });
  assert.equal(viewer.width, 15360);
});

test("an update draws its tiles at their places and acknowledges the frame once", async () => {
  const { drawn } = installDom();
  const { Viewer } = await import("../../src/Fleeto.Web/wwwroot/js/remote-control-ui.mjs");
  const acks = [];
  const viewer = new Viewer({ activity() {}, sendControl() {} }, { replaceChildren() {}, append() {} }, {});
  viewer.render();

  viewer.onInfo({ monitors: [], monitor: 0, width: 640, height: 480 });
  const body = Uint8Array.from(Buffer.from(UPDATE_B64, "base64")).subarray(1); // the session strips the type byte before onUpdate
  await viewer.onUpdate(body, (frame) => acks.push(frame));

  assert.deepEqual(drawn, [
    { x: 0, y: 0, w: 64, h: 64, type: "image/png" },
    { x: 128, y: 0, w: 64, h: 64, type: "image/jpeg" }
  ]);
  assert.deepEqual(acks, [9], "the frame is acknowledged once, after the last update");
});

test("a truncated update draws what it can and does not throw", async () => {
  const { drawn } = installDom();
  const { Viewer } = await import("../../src/Fleeto.Web/wwwroot/js/remote-control-ui.mjs");
  const viewer = new Viewer({ activity() {}, sendControl() {} }, { replaceChildren() {}, append() {} }, {});
  viewer.render();
  // Cut a tile's data off in the middle: the loop stops at the incomplete tile instead of reading past the end.
  const body = Uint8Array.from(Buffer.from(UPDATE_B64, "base64")).subarray(1).slice(0, 24);
  await viewer.onUpdate(body, () => {});
  assert.ok(drawn.length <= 1, "only the tiles that were complete are drawn");
});

test("an empty last update (no tiles) still acknowledges the frame", async () => {
  installDom();
  const { Viewer } = await import("../../src/Fleeto.Web/wwwroot/js/remote-control-ui.mjs");
  const viewer = new Viewer({ activity() {}, sendControl() {} }, { replaceChildren() {}, append() {} }, {});
  viewer.render();
  // frame 3, flags last, count 0
  const body = new Uint8Array([0, 0, 0, 3, 1, 0, 0]);
  const acks = [];
  await viewer.onUpdate(body, (f) => acks.push(f));
  assert.deepEqual(acks, [3]);
});

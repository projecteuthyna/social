import assert from "node:assert/strict";
import type { AddressInfo } from "node:net";
import { after, before, describe, it } from "node:test";
import { createService } from "../src/server.ts";

describe("service", () => {
  const server = createService({ version: "test-sha" });
  let base = "";

  before(async () => {
    await new Promise<void>((resolve) => server.listen(0, "127.0.0.1", resolve));
    base = `http://127.0.0.1:${(server.address() as AddressInfo).port}`;
  });
  after(() => new Promise<void>((resolve) => server.close(() => resolve())));

  it("reports health with the version it was built from", async () => {
    const res = await fetch(`${base}/healthz`);
    assert.equal(res.status, 200);
    assert.equal(res.headers.get("cache-control"), "no-store");
    assert.deepEqual(await res.json(), { status: "ok", version: "test-sha" });
  });

  it("describes itself at the root", async () => {
    const res = await fetch(base);
    assert.equal(res.status, 200);
    const body = (await res.json()) as { service: string; version: string };
    assert.equal(body.service, "social");
    assert.equal(body.version, "test-sha");
  });

  it("answers HEAD without a body", async () => {
    const res = await fetch(`${base}/healthz`, { method: "HEAD" });
    assert.equal(res.status, 200);
    assert.equal(await res.text(), "");
  });

  it("returns 404 for unknown paths", async () => {
    const res = await fetch(`${base}/nope`);
    assert.equal(res.status, 404);
    assert.deepEqual(await res.json(), { error: "not_found" });
  });

  it("refuses methods other than GET and HEAD", async () => {
    const res = await fetch(`${base}/healthz`, { method: "POST" });
    assert.equal(res.status, 405);
    assert.equal(res.headers.get("allow"), "GET, HEAD");
  });
});

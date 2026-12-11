import assert from "node:assert/strict"
import { readFileSync } from "node:fs"
import { test } from "node:test"
import worker from "./workers/staging-assetlinks.mjs"

const url = "https://app-staging.useorbit.org/.well-known/assetlinks.json"
const source = readFileSync(new URL("./staging-assetlinks.tf", import.meta.url), "utf8")
const workerBytes = readFileSync(new URL("./workers/staging-assetlinks.mjs", import.meta.url))

test("answers GET with both packages and the static edge headers without calling fetch", async t => {
  t.mock.method(globalThis, "fetch", () => { throw new Error("unexpected origin fetch") })
  const response = worker.fetch(new Request(url))
  assert.equal(response.status, 200)
  assert.equal(response.headers.get("content-type"), "application/json")
  assert.equal(response.headers.get("cache-control"), "public, max-age=86400")
  assert.equal(response.headers.get("x-content-type-options"), "nosniff")
  assert.equal(response.headers.get("x-orbit-association-source"), "static-edge")
  const links = await response.json()
  assert.deepEqual(links.map(link => link.target.package_name), ["org.useorbit.app", "org.useorbit.app.staging"])
})

test("answers HEAD with no body and rejects other methods with 405", async t => {
  t.mock.method(globalThis, "fetch", () => { throw new Error("unexpected origin fetch") })
  const head = worker.fetch(new Request(url, { method: "HEAD" }))
  assert.equal(head.status, 200)
  assert.equal(head.headers.get("x-orbit-association-source"), "static-edge")
  assert.equal(await head.text(), "")
  for (const method of ["POST", "DELETE"]) {
    const rejected = worker.fetch(new Request(url, { method }))
    assert.equal(rejected.status, 405)
    assert.equal(rejected.headers.get("allow"), "GET, HEAD")
    assert.equal(await rejected.text(), "")
  }
})

test("passes requests for another host or path through fetch", async t => {
  const forwarded = []
  t.mock.method(globalThis, "fetch", async request => {
    forwarded.push(request)
    return new Response("origin", { status: 202 })
  })
  const otherHost = new Request("https://staging.useorbit.org/.well-known/assetlinks.json")
  const otherPath = new Request("https://app-staging.useorbit.org/habits", { method: "POST" })
  for (const request of [otherHost, otherPath]) {
    const response = await worker.fetch(request)
    assert.equal(response.status, 202)
    assert.equal(await response.text(), "origin")
  }
  assert.deepEqual(forwarded, [otherHost, otherPath])
})

test("Terraform imports the live script and route and routes only the assetlinks path", () => {
  assert.equal(workerBytes.byteLength, 1440)
  // The live script has no compatibility date. A date in the resource plans a redeploy with other runtime behavior.
  assert.doesNotMatch(source, /compatibility_date/)
  assert.match(source, /id = "29945c90bc934c629c8e5a11cbfd146b\/orbit-staging-assetlinks"/)
  assert.match(source, /id = "3f80ecc2735314886702b6643b15d150\/034722be6be8417b91520811fc40d280"/)
  assert.match(source, /pattern = "app-staging\.useorbit\.org\/\.well-known\/assetlinks\.json"/)
  assert.match(source, /script\s+= cloudflare_workers_script\.staging_assetlinks\.script_name/)
  assert.match(readFileSync(new URL("./cloudflare.tf", import.meta.url), "utf8"), /app_staging = \{[^}]*proxied = true/)
})

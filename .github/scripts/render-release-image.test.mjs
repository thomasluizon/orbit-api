import assert from "node:assert/strict"
import { spawnSync } from "node:child_process"
import { chmodSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs"
import { tmpdir } from "node:os"
import { join, resolve } from "node:path"
import { test } from "node:test"

const root = resolve(import.meta.dirname, "../..")
const image = "ghcr.io/example-owner/orbit-api@sha256:" + "a".repeat(64)

function check(t, { token = "anon-token", status = "200" } = {}) {
  const directory = mkdtempSync(join(tmpdir(), "orbit-render-image-"))
  t.after(() => rmSync(directory, { recursive: true, force: true }))
  const callsPath = join(directory, "calls.json")
  writeFileSync(callsPath, "[]")
  const curl = join(directory, "curl")
  writeFileSync(curl, `#!${process.execPath}
const fs = require("node:fs")
const args = process.argv.slice(2)
const calls = JSON.parse(fs.readFileSync(${JSON.stringify(callsPath)}))
calls.push(args)
fs.writeFileSync(${JSON.stringify(callsPath)}, JSON.stringify(calls))
if (args.some(arg => arg.startsWith("https://ghcr.io/token"))) {
  process.stdout.write(JSON.stringify(${JSON.stringify(token)} ? { token: ${JSON.stringify(token)} } : { errors: [{ code: "UNAUTHORIZED" }] }))
} else {
  process.stdout.write(${JSON.stringify(status)})
}
`)
  chmodSync(curl, 0o755)
  const result = spawnSync("bash", ["-c", `source .github/scripts/render-release.sh; render_require_public_image "${image}"`], {
    cwd: root, encoding: "utf8", timeout: 5000,
    env: { ...process.env, PATH: `${directory}:${process.env.PATH}` },
  })
  assert.ifError(result.error)
  return { ...result, calls: JSON.parse(readFileSync(callsPath, "utf8")) }
}

test("a public package passes with one token request and one manifest request", t => {
  const result = check(t)
  assert.equal(result.status, 0, result.stdout + result.stderr)
  assert.equal(result.calls.length, 2)
  assert.ok(result.calls[0].includes("https://ghcr.io/token?scope=repository:example-owner/orbit-api:pull"))
  assert.ok(result.calls[1].includes(`https://ghcr.io/v2/example-owner/orbit-api/manifests/sha256:${"a".repeat(64)}`))
  assert.ok(result.calls[1].includes("Authorization: Bearer anon-token"))
})

test("a private package gives no anonymous token and stops with the package name", t => {
  const result = check(t, { token: "" })
  assert.equal(result.status, 1)
  assert.equal(result.calls.length, 1)
  assert.match(result.stderr + result.stdout, /::error::Anonymous pull of ghcr\.io\/example-owner\/orbit-api@sha256:a+ failed \(GHCR gave no anonymous token: UNAUTHORIZED\)/)
  assert.doesNotMatch(result.stderr + result.stdout, /HTTP 000/)
  assert.match(result.stderr + result.stdout, /package example-owner\/orbit-api to Public/)
})

test("a refused manifest request stops with its HTTP status", t => {
  const result = check(t, { status: "401" })
  assert.equal(result.status, 1)
  assert.match(result.stderr + result.stdout, /failed \(HTTP 401\)/)
})

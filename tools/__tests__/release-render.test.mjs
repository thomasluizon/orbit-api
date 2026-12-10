import assert from "node:assert/strict"
import { spawnSync } from "node:child_process"
import { mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs"
import { tmpdir } from "node:os"
import { join, resolve } from "node:path"
import { test } from "node:test"

const root = resolve(import.meta.dirname, "../..")
const workflow = readFileSync(join(root, ".github/workflows/release.yml"), "utf8")
const owner = "example-owner"
const sha = "430acd768ad4bf64ad7db2db4fb7be6a598ddae5"
const id = "dep-dbeqnjlg1s2s73dg1l2g"
const serviceId = "srv-dasotg8473hc739a5gjg"
const deploy = { id, commit: { id: sha }, status: "live" }
const recent = [{ deploy }, { deploy: { id: "dep-dbepj1navr4c73bmtqsg", commit: { id: "437acf620cccf2928819f81debf74f853aa91b51" }, status: "deactivated" } }]
const transient = { exit: 56, http: "000", body: "" }
const response = (body, http = 200) => ({ body, http })
const created = response(deploy, 201)
const pushedImage = `ghcr.io/${owner}/orbit-api@sha256:` + "a".repeat(64)
const renderService = (imagePath, extra) => response({ id: serviceId, ownerId: "tea-example", imagePath, ...extra })

function script(job, name) {
  const source = workflow.split(`\n  ${job}:\n`)[1].split(/\n  \w+:\n/)[0]
  const step = source.split(`      - name: ${name}\n`)[1]?.split(/\n      - /)[0]
  assert.ok(step, `Missing ${job}: ${name}`)
  return step.split("        run: |\n")[1].replace(/^          /gm, "")
}

function replay(t, job, sequences, name = "Trigger and monitor Render deploy", { ghcr = "public" } = {}) {
  const directory = mkdtempSync(join(tmpdir(), "orbit-render-retry-"))
  t.after(() => rmSync(directory, { recursive: true, force: true }))
  const statePath = join(directory, "state.json")
  const outputPath = join(directory, "output")
  writeFileSync(outputPath, "")
  writeFileSync(statePath, JSON.stringify({ sequences: { baseline: [response([])], service: [renderService(pushedImage)], ...sequences }, counts: {}, calls: [], waits: [], elapsed: 0, ghcr: ghcr }))
  writeFileSync(join(directory, "curl"), `#!${process.execPath}
const fs = require("node:fs")
const statePath = ${JSON.stringify(statePath)}
const state = JSON.parse(fs.readFileSync(statePath))
const args = process.argv.slice(2)
const option = flag => args[args.indexOf(flag) + 1]
const method = args.includes("--request") ? option("--request") : "GET"
const url = args.find(arg => arg.startsWith("https://api.render.com/"))
const registry = args.find(arg => arg.startsWith("https://ghcr.io/"))
if (registry) {
  const token = registry.startsWith("https://ghcr.io/token")
  state.calls.push({ route: token ? "ghcr-token" : "ghcr-manifest", args })
  fs.writeFileSync(statePath, JSON.stringify(state))
  process.stdout.write(token ? JSON.stringify(state.ghcr === "public" ? { token: "anonymous" } : { errors: [{ code: "UNAUTHORIZED" }] }) : "200")
  process.exit(0)
}
const route = method === "POST" ? "post" : method === "PATCH" ? "patch"
  : url?.endsWith("/services/${serviceId}") ? "service" : args.includes("status=live") ? "live" : url?.endsWith("/deploys") ? (state.counts.post ? "list" : "baseline") : "poll"
if (!url || !state.sequences[route]) {
  console.error("Unexpected request", args)
  process.exit(99)
}
let entry
const retries = args.includes("--retry") ? Number(option("--retry")) : 0
for (let attempt = 0; attempt <= retries; attempt++) {
  const index = state.counts[route] ?? 0
  state.counts[route] = index + 1
  state.calls.push({ route, args })
  entry = state.sequences[route][index]
  if (!entry) {
    fs.writeFileSync(statePath, JSON.stringify(state))
    console.error("Response sequence exhausted", route)
    process.exit(99)
  }
  if (entry.notBefore > state.elapsed) {
    fs.writeFileSync(statePath, JSON.stringify(state))
    console.error("Retried before Retry-After expired")
    process.exit(99)
  }
  const http = Number(entry.http ?? 200)
  const failsHttp = args.includes("--fail") || args.includes("--fail-with-body")
  const retry = [408, 429, 500, 502, 503, 504].includes(http)
    || (args.includes("--retry-all-errors") && (entry.exit || (failsHttp && http >= 400)))
  if (!retry || attempt === retries) break
  const delay = /^\\d+$/.test(entry.retryAfter ?? "") ? Math.max(2, Number(entry.retryAfter)) : 2
  if (delay > Number(args.includes("--retry-max-time") ? option("--retry-max-time") : Infinity)) break
  state.waits.push(String(delay))
  state.elapsed += delay
}
fs.writeFileSync(statePath, JSON.stringify(state))
const body = typeof entry.body === "string" ? entry.body : JSON.stringify(entry.body)
if (args.includes("--output")) fs.writeFileSync(option("--output"), body)
else process.stdout.write(body)
if (args.includes("--dump-header")) fs.writeFileSync(option("--dump-header"),
  "HTTP/1.1 " + (entry.http ?? 200) + "\\r\\n" + (entry.retryAfter === undefined ? "" : "rEtRy-AfTeR: " + entry.retryAfter + "\\r\\n") + "\\r\\n")
if (args.includes("--write-out")) process.stdout.write(String(entry.http ?? 200))
process.exitCode = entry.exit ?? ((args.includes("--fail") || args.includes("--fail-with-body")) && Number(entry.http) >= 400 ? 22 : 0)
`, { mode: 0o755 })
  writeFileSync(join(directory, "sleep"), `#!${process.execPath}
const fs = require("node:fs")
const statePath = ${JSON.stringify(statePath)}
const state = JSON.parse(fs.readFileSync(statePath))
state.waits.push(process.argv[2])
state.elapsed += Number(process.argv[2])
fs.writeFileSync(statePath, JSON.stringify(state))
`, { mode: 0o755 })
  writeFileSync(join(directory, "node"), "#!/bin/sh\nexit 0\n", { mode: 0o755 })
  const result = spawnSync("bash", ["-c", script(job, name)], {
    cwd: root, encoding: "utf8", timeout: 10_000,
    env: {
      ...process.env, PATH: `${directory}:${process.env.PATH}`, RENDER_API_KEY: "test-key",
      RENDER_SERVICE_ID: serviceId, COMMIT_SHA: sha, RELEASE_BRANCH: "main",
      GITHUB_OUTPUT: outputPath, IMAGE_OWNER: owner, IMAGE_DIGEST: "sha256:" + "a".repeat(64),
    },
  })
  assert.ifError(result.error)
  return { ...result, ...JSON.parse(readFileSync(statePath)), output: readFileSync(outputPath, "utf8") }
}

const job = "production"

test("production: promotes an immutable image instead of requesting a Render build", t => {
  const image = `ghcr.io/${owner}/orbit-api@sha256:` + "a".repeat(64)
  const deploy = { id, image: { ref: image, sha: "sha256:" + "a".repeat(64) }, status: "live" }
  const result = replay(t, job, { post: [response(deploy, 201)], poll: [response(deploy)] })
  assert.equal(result.status, 0, result.stdout + result.stderr)
  const posts = result.calls.filter(call => call.route === "post")
  assert.equal(posts.length, 1)
  assert.deepEqual(JSON.parse(posts[0].args[posts[0].args.indexOf("--data") + 1]), { imageUrl: image })
  assert.equal(result.counts.poll, 1)
  assert.equal(result.counts.baseline ?? 0, 0)
  assert.equal(result.counts.patch ?? 0, 0)
})

const previousImage = "ghcr.io/previous-owner/orbit-api"
const body = call => JSON.parse(call.args[call.args.indexOf("--data") + 1])

for (const environment of ["staging", "production"]) {
  for (const [name, suffix, extra, kept] of [
    ["a digest source", "@sha256:" + "c".repeat(64), {}, {}],
    ["a tag source with a credential", ":main", { registryCredential: { id: "rgc-example" } }, { registryCredentialId: "rgc-example" }],
  ]) {
    test(`${environment}: ${name} of a previous owner moves to the pushed repository before the deploy`, t => {
      const live = { id, image: { ref: pushedImage }, status: "live" }
      const result = replay(t, environment, {
        service: [renderService(previousImage + suffix, extra)], patch: [response({})], post: [response(live, 201)], poll: [response(live)],
      })
      assert.equal(result.status, 0, result.stdout + result.stderr)
      assert.deepEqual(result.calls.map(call => call.route), ["ghcr-token", "ghcr-manifest", "service", "patch", "post", "poll"])
      assert.deepEqual(body(result.calls[3]), { image: { ownerId: "tea-example", imagePath: pushedImage, ...kept } })
    })
  }
}

for (const environment of ["staging", "production"]) {
  test(`${environment}: a private package stops before any Render request and names the package`, t => {
    const result = replay(t, environment, {}, "Trigger and monitor Render deploy", { ghcr: "private" })
    assert.notEqual(result.status, 0)
    assert.deepEqual(result.calls.map(call => call.route), ["ghcr-token"])
    assert.match(result.stdout, /Anonymous pull of ghcr\.io\/example-owner\/orbit-api@sha256:a+ failed .*package example-owner\/orbit-api to Public/)
  })
}

test(`${job}: a refused image source stops before the deploy and names the package access`, t => {
  const result = replay(t, job, { service: [renderService(previousImage)], patch: [response({ message: "unable to fetch image\r\ndenied" }, 400)] })
  assert.notEqual(result.status, 0)
  assert.equal(result.counts.patch, 1)
  assert.equal(result.counts.post ?? 0, 0)
  assert.match(result.stdout, /refused the image source ghcr\.io\/example-owner\/orbit-api\..*public package or a registry credential/)
  assert.match(result.stderr, /Render PATCH \S+ answered HTTP 400: unable to fetch image denied\n/)
})

for (const [name, entry, reported] of [
  ["a rejected image", response({ message: "unable to fetch image" }, 400), /Render rejected imageUrl: unable to fetch image\. /],
  ["a refused request", response({ message: "unauthorized" }, 401), /Render answered HTTP 401: unauthorized; /],
  ["a body with no message", response({}, 400), /Render rejected imageUrl: no message\. /],
  ["a body that is not JSON", response("<html>", 503), /Render answered HTTP 503: no message; /],
]) {
  test(`${job}: ${name} reports the reason that Render gives`, t => {
    const result = replay(t, job, { post: [entry] })
    assert.notEqual(result.status, 0)
    assert.match(result.stdout, reported)
  })
}

for (const imagePath of [undefined, "docker.io/library/nginx:latest", "ghcr.io/previous-owner/orbit-web"]) {
  test(`${job}: the release never replaces the source ${imagePath ?? "of a Git-backed service"}`, t => {
    const result = replay(t, job, { service: [renderService(imagePath)], post: [response({}, 400)] })
    assert.notEqual(result.status, 0)
    assert.equal(result.counts.patch ?? 0, 0)
    assert.equal(result.counts.post, 1)
  })
}

for (const [name, entry] of [
  ["queued", response("", 202)],
  ["Git-backed service", response({ message: "imageUrl is not supported" }, 400)],
  ["server failure", response({}, 503)],
  ["lost response", transient],
  ["wrong image", response({ id, image: { ref: `ghcr.io/${owner}/orbit-api:main` } }, 201)],
  ["missing image", created],
  ["missing identity", response({ image: { ref: `ghcr.io/${owner}/orbit-api@sha256:` + "a".repeat(64) } }, 201)],
]) {
  test(`${job}: ${name} stops without another POST or a status poll`, t => {
    const result = replay(t, job, { post: [entry] })
    assert.notEqual(result.status, 0)
    assert.equal(result.counts.post, 1)
    assert.equal(result.counts.poll ?? 0, 0)
    assert.equal(result.output, "")
    if (name === "Git-backed service") assert.match(result.stdout, /not image-backed yet.*coordinator.*refresh Terraform state/)
  })
}

for (const status of ["build_failed", "update_failed", "canceled"]) {
  test(`${job}: ${status} never records a successful release`, t => {
    const image = `ghcr.io/${owner}/orbit-api@sha256:` + "a".repeat(64)
    const result = replay(t, job, {
      post: [response({ id, image: { ref: image } }, 201)], poll: [response({ id, status })],
    })
    assert.notEqual(result.status, 0)
    assert.equal(result.counts.post, 1)
    assert.equal(result.counts.poll, 1)
  })
}

test(`${job}: transient polling recovers and the final live image must match`, t => {
  const image = `ghcr.io/${owner}/orbit-api@sha256:` + "a".repeat(64)
  const deploy = { id, image: { ref: image }, status: "live" }
  const result = replay(t, job, {
    post: [response(deploy, 201)], poll: [transient, response({ ...deploy, status: "update_in_progress" }), response(deploy)],
  })
  assert.equal(result.status, 0, result.stdout + result.stderr)
  assert.equal(result.counts.poll, 3)
  const name = "Verify API health and live commit"
  const recovered = replay(t, job, { live: [transient, response([{ deploy }])] }, name)
  assert.equal(recovered.status, 0, recovered.stdout + recovered.stderr)
  for (const body of [recent, [{ deploy: { ...deploy, image: { ref: image + "wrong" } } }]]) {
    assert.notEqual(replay(t, job, { live: [response(body)] }, name).status, 0)
  }
})

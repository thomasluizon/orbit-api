import { pollUntil } from "./poll-until.mjs"

const url = process.argv[2]
const expected = process.env.COMMIT_SHA
const commitPattern = /^[a-f0-9]{40}$/

if (!url || !commitPattern.test(expected ?? "")) {
  console.error("Release health requires a health URL and a full COMMIT_SHA")
  process.exit(1)
}

// WHY: the old instance can still answer after a Render deploy is live, until Render stops it: https://render.com/docs/deploys#zero-downtime-deploys
const holdMs = 60_000
let [lastStatus, lastCommit, lastResult, heldSince, heldMs] = ["<unknown>", "<unknown>", "no-response", null, 0]
const read = async timeout => {
  lastResult = "request-or-json-error"
  const response = await fetch(url, { signal: AbortSignal.timeout(timeout), redirect: "error" })
  if (!response.ok) { lastResult = "http-error"; return await response.body?.cancel() }
  const health = await response.json()
  if (typeof health?.status === "string" && /^[A-Za-z][A-Za-z0-9_-]{0,31}$/.test(health.status)) lastStatus = health.status
  if (typeof health?.commit === "string" && commitPattern.test(health.commit)) lastCommit = health.commit
  lastResult = "health-mismatch"
  return health
}
const holds = health => {
  const onTarget = health?.status === "Healthy" && health?.commit === expected
  heldSince = onTarget ? heldSince ?? performance.now() : null
  heldMs = onTarget ? performance.now() - heldSince : 0
  if (onTarget) lastResult = "target-not-held"
  return heldMs >= holdMs
}

const { matched, attempts, elapsed } = await pollUntil(timeout => read(timeout).catch(() => undefined), holds, { budgetMs: 180_000 + holdMs })
const diagnostic = `expected=${expected} status=${lastStatus} commit=${lastCommit} attempts=${attempts} elapsed=${elapsed}s held=${(heldMs / 1000).toFixed(3)}s result=${matched ? "healthy-target" : lastResult}`
console[matched ? "log" : "error"](`${matched ? "Release health converged" : "Release health deadline exhausted"}: ${diagnostic}`)
process.exitCode = matched ? 0 : 1

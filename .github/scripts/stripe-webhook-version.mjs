import { resolve } from 'node:path'
import { fileURLToPath } from 'node:url'

export const checkName = 'stripe-webhook-version'

/** The segment after the first dot of `<date>.<release>`, which Stripe.net calls the major release. */
export function releaseName(version) {
  return version.split('.')[1] ?? null
}

/**
 * The rule of Stripe.net `EventUtility.IsCompatibleApiVersion(sdkApiVersion, eventApiVersion)`, which
 * `EventUtility.ParseEvent` applies: the same version, or the same major release unless the library is a preview.
 * `stripe-webhook-version.cases.json` holds the rows that this test and the C# test both check.
 */
export function accepts(libraryVersion, endpointVersion) {
  if (endpointVersion === libraryVersion) return true
  const major = releaseName(libraryVersion)
  return major !== null && major !== 'preview' && releaseName(endpointVersion) === major
}

function stripeCheck(body, url) {
  const check = Array.isArray(body?.checks) ? body.checks.find(item => item?.name === checkName) : undefined
  if (!check) throw new Error(`${url} has no ${checkName} check`)
  return check
}

function describe(error) {
  const cause = error?.cause ? ` (${error.cause.message ?? error.cause})` : ''
  return `${error?.message ?? error}${cause}`
}

export async function readHealth(baseUrl, fetchImpl = fetch, timeoutMs = 30_000) {
  const url = `${baseUrl}/health/stripe`
  let response
  try {
    response = await fetchImpl(url, { signal: AbortSignal.timeout(timeoutMs), redirect: 'error' })
  } catch (error) {
    throw new Error(`${url}: ${describe(error)}`)
  }
  if (response.status === 404) {
    await response.body?.cancel()
    return { url, missing: true }
  }
  try {
    return { url, missing: false, body: await response.json() }
  } catch (error) {
    throw new Error(`${url}: HTTP ${response.status} body is not JSON: ${describe(error)}`)
  }
}

/** The budget and the interval of `tools/verify-release-health.mjs`, which polls /health for the released commit. */
export const pollDefaults = { budgetMs: 180_000, intervalMs: 5000, attemptTimeoutMs: 10_000 }

/**
 * Reads the library side until it serves the released commit. Render switches instances during a deploy, so an old
 * instance can still answer for a while after /health serves the new commit. Each failed read is retried until the
 * budget ends, then the error names the attempts, the elapsed time and the last answer.
 */
async function readReleased(url, sha, fetchImpl, options) {
  const { budgetMs, intervalMs, attemptTimeoutMs } = { ...pollDefaults, ...options }
  const started = performance.now()
  const deadline = started + budgetMs
  let attempts = 0
  let last = 'no answer'
  while (true) {
    const timeout = Math.floor(Math.min(attemptTimeoutMs, deadline - performance.now()))
    if (timeout < 1) break
    attempts += 1
    try {
      const health = await readHealth(url, fetchImpl, timeout)
      if (health.missing) {
        last = `${health.url} is missing; the released build must serve it`
      } else if (health.body?.commit === sha) {
        return health
      } else {
        last = `${health.url} serves commit ${health.body?.commit}, not ${sha}`
      }
    } catch (error) {
      last = error.message
    }
    const remaining = deadline - performance.now()
    if (remaining > 0) await new Promise(resolve => setTimeout(resolve, Math.min(intervalMs, remaining)))
  }
  const elapsed = ((performance.now() - started) / 1000).toFixed(3)
  throw new Error(`${last} (attempts=${attempts} elapsed=${elapsed}s)`)
}

/**
 * Compares the Stripe.net version that the released commit serves at libraryUrl with the webhook endpoint versions that
 * endpointUrl reads from its Stripe account. Production before a deploy reads its endpoints from the build that runs now.
 * That build can predate /health/stripe after a rollback, so a missing route on another URL only warns.
 * The library side polls until it serves the released commit. The endpoint side reads once.
 */
export async function verify(libraryUrl, endpointUrl, sha, fetchImpl = fetch, options = {}) {
  const library = await readReleased(libraryUrl, sha, fetchImpl, options)
  const libraryVersion = stripeCheck(library.body, library.url).data?.libraryApiVersion
  if (typeof libraryVersion !== 'string' || !libraryVersion) throw new Error(`${library.url} reports no libraryApiVersion`)

  const endpoint = endpointUrl === libraryUrl ? library : await readHealth(endpointUrl, fetchImpl)
  if (endpoint.missing) {
    return { warning: `${endpoint.url} is missing, so the endpoint version of ${endpointUrl} is not verified before the deploy; the check after the deploy verifies it` }
  }
  const check = stripeCheck(endpoint.body, endpoint.url)
  const versions = check.data?.endpointApiVersions
  if (!Array.isArray(versions)) throw new Error(`${endpoint.url} could not read the webhook endpoints: ${check.description}`)
  if (!versions.some(version => typeof version === 'string' && accepts(libraryVersion, version))) {
    throw new Error(`Stripe.net at ${sha} expects ${libraryVersion}, but the enabled webhook endpoints of ${endpointUrl} send [${versions.join(', ')}]. Create an endpoint at ${libraryVersion} and put its signing secret in Stripe__WebhookSecret before the release`)
  }
  return { message: `${endpointUrl} has a webhook endpoint that Stripe.net ${libraryVersion} accepts: [${versions.join(', ')}]` }
}

const controlCharacters = /[\u0000-\u001f\u007f-\u009f\u2028\u2029]/g

/**
 * Writes each control character as its `\uXXXX` escape. A health response supplies versions, commits and body text,
 * and a raw line break in one of them would start a second log line or a forged `::error::` workflow command.
 */
export function printable(text) {
  return String(text).replace(controlCharacters, character => `\\u${character.charCodeAt(0).toString(16).padStart(4, '0')}`)
}

/** The one log line of a run, as a GitHub workflow command when it is a warning or an error. */
export async function outcome(libraryUrl, endpointUrl, sha, fetchImpl = fetch, options = {}) {
  try {
    if (!libraryUrl || !endpointUrl || !/^[a-f0-9]{40}$/.test(sha ?? '')) {
      throw new Error('Usage: COMMIT_SHA=<sha> stripe-webhook-version.mjs <library-base-url> <endpoint-base-url>')
    }
    const result = await verify(libraryUrl, endpointUrl, sha, fetchImpl, options)
    return { failed: false, line: result.warning ? `::warning::${printable(result.warning)}` : printable(result.message) }
  } catch (error) {
    return { failed: true, line: `::error::${printable(error.message)}` }
  }
}

if (process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  const [libraryUrl, endpointUrl] = process.argv.slice(2)
  const { failed, line } = await outcome(libraryUrl, endpointUrl, process.env.COMMIT_SHA)
  if (failed) {
    console.error(line)
    process.exitCode = 1
  } else {
    console.log(line)
  }
}

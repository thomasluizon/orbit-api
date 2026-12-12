import { pathToFileURL } from 'node:url'

const origin = 'https://useorbit.org'
const query = 'orbit'
/** Fixed user agent of the daily check. The agent query report filters it out with `userAgent_neq`. */
export const userAgent = 'orbit-agent-search-check'
const endpointTag = `<meta name="agent:endpoint" content="${origin}/.well-known/search?q={query}"`
const timeoutMs = 30_000
const firstLine = new RegExp(`^# Search results(?: for: "${query}")?$`)
const resultLine = /^## .+ \(score: \d+(?:\.\d+)?\)$/m

/**
 * Judges the answer of the search endpoint. Returns one line for the first failure, or an empty list.
 * The Cloudflare docs site answers with `# Search results` and no `for:` part, so both first lines pass.
 */
export function checkSearchAnswer({ status, contentType, body }) {
  if (status !== 200) return [`Search answered ${status}, not 200`]
  if (!String(contentType).startsWith('text/markdown')) return [`Search answered the content type "${contentType}", not text/markdown`]
  const lines = String(body).split('\n')
  if (!firstLine.test(lines[0].trimEnd())) return ['Search answer does not start with "# Search results"']
  if (!resultLine.test(String(body))) return ['Search answer has no "## <source> (score: <number>)" result']
  return []
}

/** Judges the landing page. Only the Orbit zone adds the `agent:endpoint` meta tag, so it proves the proxy path. */
export function checkLandingPage({ status, contentType, body }) {
  if (status !== 200) return [`Landing answered ${status}, not 200`]
  if (!String(contentType).startsWith('text/html')) return [`Landing answered the content type "${contentType}", not text/html`]
  if (!String(body).includes(endpointTag)) return ['Landing page has no agent:endpoint meta tag']
  return []
}

async function read(fetchImpl, url) {
  const response = await fetchImpl(url, { headers: { 'user-agent': userAgent }, signal: AbortSignal.timeout(timeoutMs) })
  return { status: response.status, contentType: response.headers.get('content-type') ?? '', body: await response.text() }
}

/** Makes the two GET requests and returns every failure line. A network error is a failure line, not a throw. */
export async function run(fetchImpl = fetch) {
  const checks = [
    [`${origin}/.well-known/search?q=${query}`, checkSearchAnswer],
    [`${origin}/`, checkLandingPage],
  ]
  const failures = []
  for (const [url, check] of checks) {
    try {
      failures.push(...check(await read(fetchImpl, url)))
    } catch (error) {
      failures.push(`Request to ${new URL(url).pathname} failed: ${error.name}`)
    }
  }
  return failures
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  const failures = await run()
  for (const failure of failures) console.error(failure)
  process.exitCode = failures.length > 0 ? 1 : 0
}

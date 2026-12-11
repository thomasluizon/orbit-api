import { test } from 'node:test'
import { readFileSync } from 'node:fs'
import assert from 'node:assert/strict'
import { checkLandingPage, checkSearchAnswer, run, userAgent } from './check-agent-search.mjs'

const good = {
  status: 200,
  contentType: 'text/markdown; charset=utf-8',
  body: '# Search results for: "orbit"\n\n## https://useorbit.org/ (score: 0.912)\n\nOrbit is a habit tracker.\n',
}
const notFound = { status: 404, contentType: 'text/html; charset=utf-8', body: '<!doctype html><title>Not found</title>' }
const noResult = { status: 200, contentType: 'text/markdown; charset=utf-8', body: '# Search results for: "orbit"\n\nNo results found.\n' }
const withTag = {
  status: 200,
  contentType: 'text/html; charset=utf-8',
  body: '<head><meta name="agent:endpoint" content="https://useorbit.org/.well-known/search?q={query}"></head>',
}
const withoutTag = { status: 200, contentType: 'text/html; charset=utf-8', body: '<head><title>Orbit</title></head>' }

test('a good Markdown answer passes, with or without the for part', () => {
  assert.deepEqual(checkSearchAnswer(good), [])
  assert.deepEqual(checkSearchAnswer({ ...good, body: good.body.replace(' for: "orbit"', '') }), [])
})

test('the 404 HTML page fails with one line', () => {
  assert.equal(checkSearchAnswer(notFound).length, 1)
  assert.match(checkSearchAnswer(notFound)[0], /404/)
})

test('Markdown with no result fails with one line', () => {
  assert.equal(checkSearchAnswer(noResult).length, 1)
  assert.match(checkSearchAnswer(noResult)[0], /no "## <source> \(score: <number>\)" result/)
})

test('a wrong content type, a wrong first line and a result with no score fail with one line each', () => {
  assert.equal(checkSearchAnswer({ ...good, contentType: 'text/html' }).length, 1)
  assert.equal(checkSearchAnswer({ ...good, body: `Hello\n${good.body}` }).length, 1)
  assert.equal(checkSearchAnswer({ ...good, body: '# Search results\n\n## https://useorbit.org/\n' }).length, 1)
})

test('a page with the agent:endpoint meta tag passes and a page without it fails with one line', () => {
  assert.deepEqual(checkLandingPage(withTag), [])
  assert.equal(checkLandingPage(withoutTag).length, 1)
  assert.match(checkLandingPage(withoutTag)[0], /agent:endpoint/)
})

test('a landing page with a wrong status or content type fails with one line', () => {
  assert.equal(checkLandingPage({ ...withTag, status: 500 }).length, 1)
  assert.equal(checkLandingPage({ ...withTag, contentType: 'application/json' }).length, 1)
})

function fakeFetch(answers, seen = []) {
  return async (url, init) => {
    seen.push(new Headers(init?.headers).get('user-agent'))
    const answer = answers[new URL(url).pathname]
    if (answer instanceof Error) throw answer
    return { status: answer.status, headers: new Headers({ 'content-type': answer.contentType }), text: async () => answer.body }
  }
}

test('run returns no failure for two good answers and one line for each failed request', async () => {
  assert.deepEqual(await run(fakeFetch({ '/.well-known/search': good, '/': withTag })), [])
  const failures = await run(fakeFetch({ '/.well-known/search': notFound, '/': withoutTag }))
  assert.equal(failures.length, 2)
})

test('run reports a network error as one line and keeps the other check', async () => {
  const failures = await run(fakeFetch({ '/.well-known/search': new TypeError('fetch failed'), '/': withTag }))
  assert.deepEqual(failures, ['Request to /.well-known/search failed: TypeError'])
})

test('run sends the fixed user agent on both requests, so the report can leave it out', async () => {
  const seen = []
  await run(fakeFetch({ '/.well-known/search': good, '/': withTag }, seen))
  assert.deepEqual(seen, [userAgent, userAgent])
})

test('the agent query doc filters out the check by its user agent and not by its query', () => {
  const doc = readFileSync(new URL('./email-and-bot-protection.md', import.meta.url), 'utf8')
  assert.ok(doc.includes(`userAgent_neq: "${userAgent}"`))
  assert.ok(!doc.includes('Drop the rows where'))
})

test('every argument, filter field and selected field of the agent query exists in the recorded Cloudflare schema', () => {
  const doc = readFileSync(new URL('./email-and-bot-protection.md', import.meta.url), 'utf8')
  const schema = JSON.parse(readFileSync(new URL('./evidence/cloudflare-graphql-agent-queries.json', import.meta.url), 'utf8'))
  const [, args, selection] = doc.match(/httpRequestsAdaptiveGroups\(([\s\S]*?)\n\s*\)\s*\{([\s\S]*?)\n\s*\}\n\s*\}\n\s*\}\n\}/)
  const names = text => text.split(/[,\s]+/).filter(Boolean).map(entry => entry.split(':')[0])
  assert.deepEqual(names(args.replace(/\{[^}]*\}|\[[^\]]*\]|\d+/g, '')).filter(name => !schema.httpRequestsAdaptiveGroupsArgs.includes(name)), [])
  assert.deepEqual(names(args.match(/filter:\s*\{([^}]*)\}/)[1].replace(/:\s*("[^"]*"|\$\w+)/g, '')).filter(name => !schema.filterFieldsOfUsedFamilies.includes(name)), [])
  assert.deepEqual(names(args.match(/orderBy:\s*\[([^\]]*)\]/)[1]).filter(name => !schema.orderBy.includes(name)), [])
  assert.deepEqual(names(selection.replace(/\{[^}]*\}/g, '')).filter(name => !schema.groupFields.includes(name)), [])
  assert.deepEqual(names(selection.match(/dimensions\s*\{([^}]*)\}/)[1]).filter(name => !schema.dimensions.includes(name)), [])
})

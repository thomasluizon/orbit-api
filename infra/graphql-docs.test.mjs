import { test } from 'node:test'
import { readFileSync } from 'node:fs'
import assert from 'node:assert/strict'
import { checkMarkdown, checkRepository, readRecord } from './graphql-docs.mjs'

const record = readRecord()
const fixture = name => readFileSync(new URL(`./fixtures/graphql-docs/${name}`, import.meta.url), 'utf8')
const check = (text, file = 'doc.md') => checkMarkdown(text, file, record).problems
const good = fixture('good.md')
const mutate = (from, to) => {
  assert.ok(good.includes(from), `the good fixture lost ${from}`)
  return good.replace(from, to)
}

test('a fence with a filter field that the record does not list fails and names the file, the line and the name', () => {
  const problems = check(fixture('bad-filter-field.md'), 'bad-filter-field.md')
  assert.equal(problems.length, 1)
  assert.match(problems[0], /^bad-filter-field\.md:1: /)
  assert.ok(problems[0].includes('userAgent_nequal'))
})

test('a fence that selects a dataset with no record fails and asks for the introspection first', () => {
  const problems = check(fixture('unknown-dataset.md'), 'unknown-dataset.md')
  assert.deepEqual(problems, ['unknown-dataset.md:1: record the introspection of firewallEventsAdaptive in infra/evidence/ first'])
})

test('the real query passes and counts as one checked fence', () => {
  const result = checkMarkdown(good, 'good.md', record)
  assert.deepEqual(result.problems, [])
  assert.equal(result.fences, 1)
})

test('a bad argument, order value, group field and dimension each fail by name', () => {
  assert.ok(check(mutate('limit: 1000', 'first: 1000'))[0].includes('first'))
  assert.ok(check(mutate('count_DESC', 'count_UP'))[0].includes('count_UP'))
  assert.ok(check(mutate('        count\n', '        total\n'))[0].includes('total'))
  assert.ok(check(mutate('clientRequestQuery', 'clientRequestQueries'))[0].includes('clientRequestQueries'))
})

test('a bad filter field inside a nested AND or OR list fails, and a variable or a literal is never read as a name', () => {
  const nested = mutate('userAgent_neq: "orbit-agent-search-check"', 'OR: [{ userAgent_neq: "userAgent_nequal" }, { AND: [{ userAgent_like: $since }, { bogus_field: 1 }] }]')
  const problems = check(nested)
  assert.equal(problems.length, 1)
  assert.ok(problems[0].includes('bogus_field'))
})

test('a fragment inside a dataset fails because it hides names from the check', () => {
  assert.ok(check(mutate('        count\n', '        ... on Anything { count }\n'))[0].includes('fragment'))
})

const badQuery = () => fixture('bad-filter-field.md').trim().split('\n').slice(1, -1)
const fenceForms = {
  'a tilde fence': () => ['~~~graphql', ...badQuery(), '~~~'],
  'a fence in a blockquote': () => ['> ```graphql', ...badQuery(), '> ```'].map((line, index) => (index === 0 || index > badQuery().length ? line : `> ${line}`)),
  'a fence in a nested list item': () => ['- one', '  - two', '', ...['```graphql', ...badQuery(), '```'].map(line => `    ${line}`)],
  'a fence that is never closed': () => ['```graphql', ...badQuery()],
}
for (const [name, lines] of Object.entries(fenceForms)) {
  test(`${name} is read and its unlisted filter field fails`, () => {
    const result = checkMarkdown(lines().join('\n') + '\n', 'forms.md', record)
    assert.equal(result.fences, 1)
    assert.equal(result.problems.length, 1)
    assert.ok(result.problems[0].includes('userAgent_nequal'))
  })
}

test('a dataset inside an inline or a named fragment under zones fails because the fence hides it', () => {
  const inline = 'query { viewer { zones(filter: { zoneTag: "z" }) { httpRequestsAdaptiveGroups(limit: 1) { count } ... on Zone { firewallEventsAdaptive(limit: 1) { count } } } } }'
  const named = 'query { viewer { zones { httpRequestsAdaptiveGroups(limit: 1) { count } ...Datasets } } } fragment Datasets on Zone { firewallEventsAdaptive(filter: { bogus: 1 }) { count } }'
  for (const query of [inline, named]) {
    const problems = check(`\`\`\`graphql\n${query}\n\`\`\`\n`)
    assert.equal(problems.length, 1)
    assert.ok(problems[0].includes('a fragment inside zones'))
  }
})

test('a fence with no Cloudflare dataset fails instead of passing unchecked', () => {
  const problems = check('```graphql\nquery { viewer { __typename } }\n```\n')
  assert.equal(problems.length, 1)
  assert.ok(problems[0].includes('no dataset'))
})

test('a markdown file with no graphql fence passes with no fence counted', () => {
  const result = checkMarkdown('# Title\n\n```json\n{"userAgent_nequal": 1}\n```\n', 'plain.md', record)
  assert.deepEqual(result, { problems: [], fences: 0 })
})

test('a fence that does not parse fails with the file name, the fence line and the parse error', () => {
  const problems = check('text\n\n```graphql\nquery { viewer { \n```\n', 'broken.md')
  assert.equal(problems.length, 1)
  assert.match(problems[0], /^broken\.md:3: .*Syntax Error/)
})

test('every graphql fence of every tracked markdown file matches the recorded introspection', () => {
  const { problems, fences, files } = checkRepository()
  assert.deepEqual(problems, [])
  assert.ok(files > 0)
  assert.ok(fences >= 1, 'the repository lost its Cloudflare query, so the check read nothing')
})

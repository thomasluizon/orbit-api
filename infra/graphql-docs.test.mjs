import { test } from 'node:test'
import { execFileSync } from 'node:child_process'
import { readFileSync } from 'node:fs'
import { fileURLToPath } from 'node:url'
import assert from 'node:assert/strict'
import { checkMarkdown } from './graphql-docs.mjs'

const root = fileURLToPath(new URL('../', import.meta.url))
const fixtures = 'infra/fixtures/graphql-docs/'
const read = file => readFileSync(`${root}${file}`, 'utf8')
const { datasets } = JSON.parse(read('infra/evidence/cloudflare-graphql-agent-queries.json'))
const check = (markdown, file = 'doc.md') => checkMarkdown(file, markdown, datasets)
const good = read(`${fixtures}good.md`)
const changed = (from, to) => {
  assert.ok(good.includes(from), from)
  return check(good.replace(from, to))
}
const unrecorded = (kind, name) => [`doc.md:1: ${kind} ${name} is not in the record`]

test('every graphql fence in every tracked Markdown file matches the recorded Cloudflare schema', () => {
  const files = execFileSync('git', ['ls-files', '-z', '*.md'], { cwd: root, encoding: 'utf8' })
    .split('\0')
    .filter(file => file && !file.startsWith(fixtures))
  assert.ok(files.includes('infra/email-and-bot-protection.md'))
  assert.deepEqual(files.flatMap(file => check(read(file), file)), [])
})

test('the real query passes and a filter field that the record does not list fails', () => {
  assert.deepEqual(check(good), [])
  assert.deepEqual(check(read(`${fixtures}bad-filter-field.md`)), unrecorded('filter field', 'userAgent_nequal'))
})

test('a dataset with no record fails', () => {
  assert.deepEqual(check(read(`${fixtures}unknown-dataset.md`)), [
    'doc.md:1: record the introspection of firewallEventsAdaptive in infra/evidence/ first',
  ])
})

test('a name that the record does not list fails in each checked position', () => {
  assert.deepEqual(changed('limit: 1000', 'first: 1000'), unrecorded('argument', 'first'))
  assert.deepEqual(changed('count_DESC', 'count_UP'), unrecorded('orderBy value', 'count_UP'))
  assert.deepEqual(changed('[count_DESC]', 'count_UP'), unrecorded('orderBy value', 'count_UP'))
  assert.deepEqual(changed('[count_DESC]', '"count_DESC"'), unrecorded('orderBy value', '"count_DESC"'))
  assert.deepEqual(changed('        count\n', '        total\n'), unrecorded('group field', 'total'))
  assert.deepEqual(changed('clientRequestQuery\n', 'clientQuery\n'), unrecorded('dimension', 'clientQuery'))
  assert.deepEqual(changed('        count\n', '        sum { visits }\n'), unrecorded('field', 'visits'))
})

test('a nested AND or OR list is checked', () => {
  assert.deepEqual(changed('datetime_lt: $until', 'AND: [{ OR: [{ datetime_lt: $until }] }]'), [])
  assert.deepEqual(changed('datetime_lt: $until', 'OR: [{ datetime_before: $until }]'), unrecorded('filter field', 'datetime_before'))
})

test('a name outside the zone datasets and a fragment fail', () => {
  assert.deepEqual(changed('zoneTag:', 'zoneId:'), unrecorded('filter field', 'zoneId'))
  assert.deepEqual(changed('zones(', 'accounts('), unrecorded('field', 'accounts'))
  assert.deepEqual(changed('        count\n', '        ...Totals\n'), unrecorded('fragment', 'Totals'))
})

test('a fence is found in a list, in a quote and with tildes', () => {
  const bad = read(`${fixtures}bad-filter-field.md`).trimEnd()
  const forms = [
    bad.replace(/^/gm, '   '),
    bad.replace(/^/gm, '> '),
    bad.replaceAll('```', '~~~~'),
    `- ${bad.replace(/\n/g, '\n  ')}`,
    `- > ${bad.replace(/\n/g, '\n  > ')}`,
    `- - ${bad.replace(/\n/g, '\n    ')}`,
  ]
  for (const form of forms) assert.deepEqual(check(form), unrecorded('filter field', 'userAgent_nequal'))
})

test('a file with no graphql fence passes and a fence that does not parse fails', () => {
  assert.deepEqual(check('# Title\n\n```sh\nnpm test\n```\n'), [])
  const failures = check('Text\n\n```graphql\nquery {\n```\n', 'broken.md')
  assert.equal(failures.length, 1)
  assert.match(failures[0], /^broken\.md:3: Syntax Error/)
})

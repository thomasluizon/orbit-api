import { test } from 'node:test'
import assert from 'node:assert/strict'
import { requireReason, requireCI, requireSmoke, productionCommit, migrationFiles, freshExport } from './release-admission.mjs'

const sha = 'a'.repeat(40)
const bot = { login: 'github-actions[bot]' }
test('override requires a written reason', () => {
  assert.throws(() => requireReason(true, ' \n'), /override_reason/)
  requireReason(true, 'Staging unavailable; emergency repair')
  requireReason(false, '')
})
for (const conclusion of ['failure', null, 'skipped']) {
  test(`CI refuses ${conclusion}`, async () => {
    await assert.rejects(requireCI(async () => ({ workflow_runs: [{ head_sha: sha, head_branch: 'main', event: 'push', status: 'completed', conclusion }] }), 'owner/repo', sha), /API Tests/)
  })
}
test('CI requires both successful workflows and their check runs', async () => {
  const paths = []
  await requireCI(async path => {
    paths.push(path)
    return path.includes('/check-suites/') ? { check_runs: [{ head_sha: sha, status: 'completed', conclusion: 'success' }] }
      : { workflow_runs: [{ head_sha: sha, head_branch: 'main', event: 'push', status: 'completed', conclusion: 'success', check_suite_id: 123 }] }
  }, 'owner/repo', sha)
  assert.equal(paths.length, 4)
  assert.match(paths[2], /guards.yml/)
  await assert.rejects(requireCI(async () => ({ workflow_runs: [] }), 'owner/repo', sha), /API Tests/)
})
const successfulRun = { head_sha: sha, head_branch: 'main', event: 'workflow_dispatch', status: 'completed', conclusion: 'success', check_suite_id: 123 }
function ciApi(runs) {
  return async path => {
    if (path.includes('/check-suites/')) return { check_runs: [{ head_sha: sha, status: 'completed', conclusion: 'success' }] }
    const query = new URL(path, 'https://api.github.com/').searchParams
    return { workflow_runs: runs.filter(run => !query.has('event') || run.event === query.get('event')) }
  }
}
test('CI accepts dispatched evidence at the selected main SHA', async () => {
  await requireCI(ciApi([successfulRun]), 'owner/repo', sha)
})
for (const [label, changes] of [
  ['another SHA', { head_sha: 'b'.repeat(40) }],
  ['a pull request', { event: 'pull_request' }],
  ['another branch', { head_branch: 'feature/other' }],
]) {
  test(`CI rejects dispatched evidence from ${label} with recovery instructions`, async () => {
    await assert.rejects(requireCI(ciApi([{ ...successfulRun, ...changes }]), 'owner/repo', sha), error => {
      assert.match(error.message, /API Tests.*test\.yml/)
      assert.ok(error.message.includes(sha))
      assert.match(error.message, /dispatch test\.yml and guards\.yml on main at that commit, then rerun the release/)
      return true
    })
  })
}
test('CI finds qualifying dispatch evidence among unrelated runs', async () => {
  await requireCI(ciApi([{ ...successfulRun, event: 'pull_request' }, { ...successfulRun, conclusion: 'failure' }, successfulRun]), 'owner/repo', sha)
})
const waits = { intervalMs: 30_000, limitMs: 120_000 }
function sequenceApi(statuses) {
  let reads = 0
  const pauses = []
  const api = async path => {
    if (path.includes('/check-suites/')) return { check_runs: [{ head_sha: sha, status: 'completed', conclusion: 'success' }] }
    const workflowRead = path.includes('/test.yml/') ? statuses[Math.min(reads++, statuses.length - 1)] : { status: 'completed', conclusion: 'success' }
    return { workflow_runs: [{ ...successfulRun, event: 'push', ...workflowRead }] }
  }
  return { api, pauses, pause: async ms => { pauses.push(ms) } }
}
test('CI waits for a run that is in progress and passes when it succeeds', async () => {
  const { api, pauses, pause } = sequenceApi([{ status: 'queued', conclusion: null }, { status: 'in_progress', conclusion: null }, { status: 'completed', conclusion: 'success' }])
  await requireCI(api, 'owner/repo', sha, { ...waits, pause })
  assert.deepEqual(pauses, [30_000, 30_000])
})
test('CI stops at once for a run that ended without success', async () => {
  const { api, pauses, pause } = sequenceApi([{ status: 'completed', conclusion: 'failure' }])
  await assert.rejects(requireCI(api, 'owner/repo', sha, { ...waits, pause }), /API Tests/)
  assert.deepEqual(pauses, [])
})
test('CI fails with the limit in the message when a run stays in progress', async () => {
  const { api, pauses, pause } = sequenceApi([{ status: 'in_progress', conclusion: null }])
  await assert.rejects(requireCI(api, 'owner/repo', sha, { ...waits, pause }), /API Tests.*still in progress after 2 minutes/)
  assert.equal(pauses.length, 4)
})
test('CI does not wait for a run that is not the selected evidence', async () => {
  const { api, pauses, pause } = sequenceApi([{ status: 'in_progress', conclusion: null, event: 'pull_request' }])
  await assert.rejects(requireCI(api, 'owner/repo', sha, { ...waits, pause }), /API Tests/)
  assert.deepEqual(pauses, [])
})
test('smoke requires latest trusted success, without a stale success fallback', async () => {
  for (const state of ['failure', 'pending']) {
    await assert.rejects(requireSmoke(async () => [
      { context: 'api-staging-smoke', state, creator: bot },
      { context: 'api-staging-smoke', state: 'success', creator: bot },
    ], 'owner/repo', sha, false), /api-staging-smoke/)
  }
  await assert.rejects(requireSmoke(async () => [], 'owner/repo', sha, false), /api-staging-smoke/)
  await requireSmoke(async () => [{ context: 'api-staging-smoke', state: 'success', creator: bot }], 'owner/repo', sha, false)
  await requireSmoke(() => { throw new Error('override must not call API') }, 'owner/repo', sha, true, 'Emergency')
})
test('finds production commit from the latest successful production deployment', async () => {
  const api = async path => path.includes('/statuses?')
    ? [{ state: path.includes('/2/') ? 'failure' : 'success' }]
    : [{ id: 2, environment: 'production', sha: 'b'.repeat(40), creator: bot }, { id: 1, environment: 'production', sha, creator: bot }]
  assert.equal(await productionCommit(api, 'owner/repo'), sha)
  await assert.rejects(productionCommit(async () => [], 'owner/repo'), /baseline/)
})
test('baseline looks past the inactive status that GitHub adds to a superseded success', async () => {
  const history = { 1: ['inactive', 'success'], 2: ['inactive', 'failure'], 3: ['inactive'] }
  const api = async path => {
    const match = path.match(/deployments\/(\d)\/statuses/)
    return match ? history[match[1]].map(state => ({ state })) : [3, 2, 1].map(id => ({ id, environment: 'production', sha: String(id).repeat(40), creator: bot }))
  }
  assert.equal(await productionCommit(api, 'owner/repo'), '1'.repeat(40))
  await assert.rejects(productionCommit(async path => path.includes('/statuses') ? [{ state: 'inactive' }] : [{ id: 1, environment: 'production', sha, creator: bot }], 'owner/repo'), /baseline/)
})
const files = migrationFiles('src/Orbit.Infrastructure/Migrations/new.cs\nsrc/Orbit.Application/file.cs\n')
test('migration changes require a fresh completed Render export id before deploy', async () => {
  assert.deepEqual(files, ['src/Orbit.Infrastructure/Migrations/new.cs'])
  await assert.rejects(freshExport(files, { request: async () => [] }), /RENDER_PRODUCTION_POSTGRES_ID.*new.cs/)
  await assert.rejects(freshExport(files, { postgresId: 'dpg-test', request: async () => [{ id: 'old', url: 'https://example.test/export' }], pause: async () => {} }), /No fresh completed Render export id.*new.cs/)
})
test('records a fresh export id only after completion', async () => {
  let polls = 0
  const methods = []
  const id = await freshExport(files, { postgresId: 'dpg-test', pause: async () => {}, request: async (_, method = 'GET') => {
    methods.push(method)
    if (method === 'POST') return
    polls++
    return [{ id: 'old', url: 'https://example.test/old' }, ...(polls > 1 ? [{ id: 'new', ...(polls > 2 ? { url: 'https://example.test/new' } : {}) }] : [])]
  } })
  assert.equal(id, 'new')
  assert.deepEqual(methods, ['GET', 'POST', 'GET', 'GET'])
})
test('release without migration changes needs no export', async () => {
  assert.equal(await freshExport([], { request: () => { throw new Error('must not call Render') } }), '')
})

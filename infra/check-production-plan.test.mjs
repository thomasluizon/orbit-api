import { test } from 'node:test'
import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import { spawnSync } from 'node:child_process'
import { fileURLToPath } from 'node:url'
import { checkProductionPlan } from './check-production-plan.mjs'
const generated = JSON.parse(readFileSync(new URL('./fixtures/production-plan.json', import.meta.url), 'utf8'))
const extraAddresses = [
  'render_static_site.landing', 'render_static_site.staging_landing', 'cloudflare_turnstile_widget.orbit',
  'cloudflare_workers_script.staging_assetlinks', 'cloudflare_workers_route.staging_assetlinks',
  'cloudflare_dns_record.existing["apex_cname"]', 'cloudflare_dns_record.staging["app_staging"]',
  'cloudflare_dns_record.ses_dkim["transactional-0"]', 'cloudflare_dns_record.ses_mail_from_mx["workspace"]',
  'cloudflare_dns_record.ses_mail_from_spf["workspace"]',
]
const withExtras = plan => {
  for (const address of extraAddresses) plan.resource_changes.push({ address, change: { actions: ['no-op'], before: { proxied: false }, after: { proxied: false } } })
  return plan
}
const clean = () => {
  const plan = withExtras(structuredClone(generated))
  for (const resource of plan.resource_changes) {
    resource.change.actions = ['no-op']
    resource.change.before = structuredClone(resource.change.after)
  }
  return plan
}
test('accepts unchanged production resources with reviewed sender and shutdown values', () => {
  assert.deepEqual(checkProductionPlan(clean()), [])
})
for (const address of [...generated.resource_changes.map(item => item.address), ...extraAddresses]) {
  test(`rejects a seeded update replacement and drift on ${address}`, () => {
    for (const actions of [['update'], ['delete', 'create'], ['delete'], ['create']]) {
      const plan = clean()
      plan.resource_changes.find(item => item.address === address).change.actions = actions
      assert.ok(checkProductionPlan(plan).some(issue => issue.includes(address)))
    }
    const drift = clean()
    drift.resource_drift = [structuredClone(drift.resource_changes.find(item => item.address === address))]
    drift.resource_drift[0].change.actions = ['update']
    assert.ok(checkProductionPlan(drift).some(issue => issue.includes('drift')))
  })
}
/**
 * Release-owned drift in the render-oss/render 1.9.1 schema (`terraform providers schema -json`):
 * `runtime_source` and `runtime_source.image` are single-nested attributes, so `terraform show -json`
 * renders `runtime_source.image.digest` and `runtime_source.image.tag` as nested object keys.
 */
const imageSource = (digest, tag) => ({
  docker: null,
  image: { digest, image_url: 'ghcr.io/orbit-habits/orbit-api', registry_credential_id: null, tag },
  native_runtime: null,
})
const imageDrift = (address, mutate = () => {}) => {
  const plan = clean()
  const resource = structuredClone(plan.resource_changes.find(item => item.address === address))
  const base = { ...resource.change.after, plan: 'starter', num_instances: 1, env_vars: { A: { value: 'one' } }, custom_domains: [{ name: 'api.useorbit.org' }] }
  resource.change = {
    actions: ['update'],
    before: { ...structuredClone(base), runtime_source: imageSource('sha256:aaa', 'old') },
    after: { ...structuredClone(base), runtime_source: imageSource('sha256:bbb', 'new') },
  }
  mutate(resource.change)
  plan.resource_drift = [resource]
  return plan
}
for (const address of ['render_web_service.production_api', 'render_web_service.production_web']) {
  test(`accepts release-owned image digest and tag drift on ${address}`, () => {
    assert.deepEqual(checkProductionPlan(imageDrift(address)), [])
    assert.deepEqual(checkProductionPlan(imageDrift(address, change => { change.after.runtime_source.image.tag = 'old' })), [])
  })
  test(`rejects drift beyond the release-owned image attributes on ${address}`, () => {
    for (const [kind, mutate] of [
      ['env vars', change => { change.after.env_vars.A.value = 'two' }],
      ['an added env var', change => { change.after.env_vars.B = { value: 'two' } }],
      ['plan', change => { change.after.plan = 'standard' }],
      ['instance count', change => { change.after.num_instances = 2 }],
      ['shutdown delay', change => { change.after.max_shutdown_delay_seconds = 30 }],
      ['domains', change => { change.after.custom_domains = [{ name: 'other.example' }] }],
      ['image url', change => { change.after.runtime_source.image.image_url = 'ghcr.io/other/image' }],
      ['registry credential', change => { change.after.runtime_source.image.registry_credential_id = 'rgc-1' }],
      ['runtime kind', change => { change.after.runtime_source = { docker: {}, image: null, native_runtime: null } }],
      ['a new attribute', change => { change.after.start_command = 'run' }],
      ['a replacement', change => { change.actions = ['delete', 'create'] }],
      ['a deletion', change => { change.actions = ['delete'] }],
      ['an update with no attribute difference', change => { change.after = structuredClone(change.before) }],
    ]) {
      assert.ok(checkProductionPlan(imageDrift(address, mutate)).some(issue => issue.includes(`drift detected on ${address}`)), kind)
    }
  })
}
test('rejects image-only drift on the guarded env group', () => {
  const plan = imageDrift('render_web_service.production_api')
  plan.resource_drift[0].address = 'render_env_group.production_api'
  assert.ok(checkProductionPlan(plan).some(issue => issue.includes('drift detected on render_env_group.production_api')))
})
test('rejects a landing headers change and an app_staging proxied change', () => {
  const headers = clean()
  Object.assign(headers.resource_changes.find(item => item.address === 'render_static_site.landing').change, { actions: ['update'], after: { headers: [{ name: 'Content-Security-Policy' }] } })
  assert.ok(checkProductionPlan(headers).some(issue => issue.includes('render_static_site.landing')))
  const proxied = clean()
  Object.assign(proxied.resource_changes.find(item => item.address === 'cloudflare_dns_record.staging["app_staging"]').change, { actions: ['update'], after: { proxied: false } })
  assert.ok(checkProductionPlan(proxied).some(issue => issue.includes('cloudflare_dns_record.staging["app_staging"]')))
})
test('guards a new for_each key and live drift of a DNS record by prefix', () => {
  const created = clean()
  created.resource_changes.push({ address: 'cloudflare_dns_record.existing["new_key"]', change: { actions: ['create'], before: null, after: {} } })
  assert.ok(checkProductionPlan(created).some(issue => issue.includes('existing["new_key"]')))
  const drift = clean()
  drift.resource_drift = [{ address: 'cloudflare_dns_record.staging["app_staging"]', change: { actions: ['update'], before: { proxied: true }, after: { proxied: false } } }]
  assert.ok(checkProductionPlan(drift).some(issue => issue.includes('drift detected on cloudflare_dns_record.staging["app_staging"]')))
})
test('ignores an address outside the guarded set and rejects a plan with no record of a guarded prefix', () => {
  const other = clean()
  other.resource_changes.push({ address: 'cloudflare_dns_record.unrelated["x"]', change: { actions: ['update'], before: {}, after: {} } })
  assert.deepEqual(checkProductionPlan(other), [])
  const missing = clean()
  missing.resource_changes = missing.resource_changes.filter(item => !item.address.startsWith('cloudflare_dns_record.ses_dkim'))
  assert.ok(checkProductionPlan(missing).some(issue => issue.includes('Missing guarded resource cloudflare_dns_record.ses_dkim')))
})
test('accepts a no-op Turnstile widget and rejects a mode drift on it', () => {
  const widget = plan => plan.resource_changes.find(item => item.address === 'cloudflare_turnstile_widget.orbit')
  assert.deepEqual(checkProductionPlan(clean()), [])
  const drift = clean()
  drift.resource_drift = [structuredClone(widget(drift))]
  drift.resource_drift[0].change.before.mode = 'managed'
  drift.resource_drift[0].change.actions = ['update']
  assert.deepEqual(checkProductionPlan(drift), ['Production drift detected on cloudflare_turnstile_widget.orbit: update (mode)'])
  const pending = clean()
  widget(pending).change.before.mode = 'managed'
  widget(pending).change.actions = ['update']
  assert.deepEqual(checkProductionPlan(pending), ['Unexpected production change to cloudflare_turnstile_widget.orbit: update (mode)'])
})
test('names the update action and headers path on staging_landing without values', () => {
  const plan = clean()
  const site = plan.resource_changes.find(item => item.address === 'render_static_site.staging_landing')
  site.change = {
    actions: ['update'],
    before: { headers: [{ path: '/*', name: 'Content-Security-Policy', value: 'old-csp-value' }] },
    after: { headers: [{ path: '/*', name: 'Content-Security-Policy', value: 'new-csp-value' }] },
    before_sensitive: {},
    after_sensitive: {},
  }
  const issues = checkProductionPlan(plan)
  assert.deepEqual(issues, ['Unexpected production change to render_static_site.staging_landing: update (headers)'])
  assert.ok(!issues.join('\n').includes('old-csp-value') && !issues.join('\n').includes('new-csp-value'))
})
test('names both changed paths on a two-path update without values', () => {
  const plan = clean()
  const site = plan.resource_changes.find(item => item.address === 'render_static_site.staging_landing')
  site.change = {
    actions: ['update'],
    before: { headers: [{ path: '/*', name: 'X-Frame-Options', value: 'SAMEORIGIN' }], publish_path: 'public-old' },
    after: { headers: [{ path: '/*', name: 'X-Frame-Options', value: 'DENY' }], publish_path: 'dist-new' },
    before_sensitive: {},
    after_sensitive: {},
  }
  const issues = checkProductionPlan(plan)
  assert.deepEqual(issues, ['Unexpected production change to render_static_site.staging_landing: update (headers, publish_path)'])
  for (const leaked of ['SAMEORIGIN', 'DENY', 'public-old', 'dist-new']) assert.ok(!issues.join('\n').includes(leaked))
})
test('prints only the action for a create without paths or values', () => {
  const created = clean()
  created.resource_changes.find(item => item.address === 'render_static_site.staging_landing').change = {
    actions: ['create'],
    before: null,
    after: { name: 'created-site-value', publish_path: 'created-dist-value' },
    before_sensitive: false,
    after_sensitive: {},
  }
  const createdIssues = checkProductionPlan(created)
  assert.deepEqual(createdIssues, ['Unexpected production change to render_static_site.staging_landing: create'])
  assert.ok(!createdIssues.join('\n').includes('created-site-value'))
})
test('prints only the action for a delete without paths or values', () => {
  const deleted = clean()
  deleted.resource_changes.find(item => item.address === 'render_static_site.staging_landing').change = {
    actions: ['delete'],
    before: { name: 'deleted-site-value', publish_path: 'deleted-dist-value' },
    after: null,
    before_sensitive: {},
    after_sensitive: false,
  }
  const deletedIssues = checkProductionPlan(deleted)
  assert.deepEqual(deletedIssues, ['Unexpected production change to render_static_site.staging_landing: delete'])
  assert.ok(!deletedIssues.join('\n').includes('deleted-site-value'))
})
test('marks sensitive paths from before_sensitive and after_sensitive without values', () => {
  const afterFlagged = clean()
  const group = afterFlagged.resource_changes.find(item => item.address === 'render_env_group.production_api')
  group.change = {
    actions: ['update'],
    before: { ...structuredClone(group.change.before), env_vars: { ...structuredClone(group.change.before.env_vars), AI__ApiKey: { value: 'before-secret-token' } } },
    after: { ...structuredClone(group.change.after), env_vars: { ...structuredClone(group.change.after.env_vars), AI__ApiKey: { value: 'after-secret-token' } } },
    before_sensitive: { env_vars: { AI__ApiKey: { value: false } } },
    after_sensitive: { env_vars: { AI__ApiKey: { value: true } } },
  }
  const afterIssues = checkProductionPlan(afterFlagged)
  assert.deepEqual(afterIssues, ['Unexpected production change to render_env_group.production_api: update (env_vars.AI__ApiKey.value (sensitive))'])
  assert.ok(!afterIssues.join('\n').includes('before-secret-token') && !afterIssues.join('\n').includes('after-secret-token'))

  const beforeAndNested = clean()
  beforeAndNested.resource_changes.find(item => item.address === 'cloudflare_turnstile_widget.orbit').change = {
    actions: ['update'],
    before: { domains: ['old-domain.example'], mode: 'managed', secret: 'old-widget-secret', metadata: { key: 'old-meta-secret' } },
    after: { domains: ['new-domain.example'], mode: 'invisible', secret: 'new-widget-secret', metadata: { key: 'new-meta-secret' } },
    before_sensitive: { domains: [true], secret: true },
    after_sensitive: { metadata: true },
  }
  const nestedIssues = checkProductionPlan(beforeAndNested)
  assert.deepEqual(nestedIssues, [
    'Unexpected production change to cloudflare_turnstile_widget.orbit: update (domains (sensitive), mode, secret (sensitive), metadata.key (sensitive))',
  ])
  for (const leaked of ['old-domain.example', 'new-domain.example', 'old-widget-secret', 'new-widget-secret', 'old-meta-secret', 'new-meta-secret']) {
    assert.ok(!nestedIssues.join('\n').includes(leaked))
  }
})
test('names the action and paths on guarded resource drift without values', () => {
  const drift = clean()
  drift.resource_drift = [
    {
      address: 'render_static_site.staging_landing',
      change: {
        actions: ['update'],
        before: { branch: 'main', headers: [{ path: '/*', name: 'Content-Security-Policy', value: 'live-csp-value' }] },
        after: { branch: 'preview-branch', headers: [{ path: '/*', name: 'Content-Security-Policy', value: 'tf-csp-value' }] },
        before_sensitive: {},
        after_sensitive: {},
      },
    },
    {
      address: 'cloudflare_workers_route.staging_assetlinks',
      change: {
        actions: ['delete'],
        before: { pattern: 'app-staging.useorbit.org/.well-known/*' },
        after: null,
        before_sensitive: {},
        after_sensitive: false,
      },
    },
  ]
  const issues = checkProductionPlan(drift)
  assert.deepEqual(issues, [
    'Production drift detected on render_static_site.staging_landing: update (branch, headers)',
    'Production drift detected on cloudflare_workers_route.staging_assetlinks: delete',
  ])
  for (const leaked of ['live-csp-value', 'tf-csp-value', 'preview-branch', 'app-staging.useorbit.org']) {
    assert.ok(!issues.join('\n').includes(leaked))
  }
})
test('rejects missing resources and changed shutdown or sender even on a no-op plan', () => {
  const missing = clean()
  missing.resource_changes.pop()
  assert.ok(checkProductionPlan(missing).some(issue => issue.includes('Missing')))
  const plan = clean()
  plan.resource_changes.find(item => item.address === 'render_web_service.production_api').change.after.max_shutdown_delay_seconds = 30
  plan.resource_changes.find(item => item.address === 'render_env_group.production_api').change.after.env_vars.Ses__FromEmail.value = 'Changed'
  const issues = checkProductionPlan(plan)
  assert.ok(issues.some(issue => issue.includes('Shutdown')))
  assert.ok(issues.some(issue => issue.includes('Ses__FromEmail')))
  assert.throws(() => checkProductionPlan({}), /resource_changes/)
})
test('CLI accepts clean plans, rejects guarded changes and fails closed on malformed input', () => {
  const script = fileURLToPath(new URL('./check-production-plan.mjs', import.meta.url))
  for (const [input, status, message] of [
    [JSON.stringify(clean()), 0, 'Production plan guard passed'],
    [JSON.stringify(generated), 1, 'Unexpected production change'],
    ['not JSON', 2, 'could not inspect plan JSON'],
  ]) {
    const result = spawnSync(process.execPath, [script], { input, encoding: 'utf8', timeout: 10_000 })
    assert.equal(result.status, status, result.stderr)
    assert.ok((result.stdout + result.stderr).includes(message))
    assert.ok(!(result.stdout + result.stderr).includes('contact@useorbit.org'), 'Diagnostics must not disclose plan values')
  }
})

import { test } from 'node:test'
import assert from 'node:assert/strict'
import { createHash } from 'node:crypto'
import { readdirSync, readFileSync } from 'node:fs'
import { join, resolve, sep } from 'node:path'
import { fileURLToPath } from 'node:url'
const text = name => readFileSync(process.env.INFRA_TEST_ROOT ? resolve(process.env.INFRA_TEST_ROOT, name) : new URL(name, import.meta.url), 'utf8')
const configuration = text('configuration.tf')
const production = text('production.tf')
const value = (source, key, expected) => {
  const assignments = [...source.matchAll(/^\s*(\w+)\s*=\s*"([^"\n]*)"\s*$/gm)]
  assert.equal(assignments.find(([, name]) => name === key)?.[2], expected, `${key} must match its reviewed value`)
}

test('production API values are pinned', () => {
  const api = configuration.split('  production_api_values = {')[1].split('  staging_api_values =')[0]
  for (const [key, expected] of Object.entries({
    ASPNETCORE_ENVIRONMENT: 'Production', Cors__AllowedOrigins__0: 'https://app.useorbit.org',
    Database__MigrateOnStartup: 'true', Google__AllowedRedirectUris__0: 'https://app.useorbit.org/auth-callback',
    Google__AllowedRedirectUris__1: 'https://api.useorbit.org/oauth/google/callback',
    Google__ClientId: '355604968359-tqco1o3l874mg7rvme91vniael7pn3tk.apps.googleusercontent.com',
    Jwt__Issuer: 'OrbitApi', Jwt__Audience: 'OrbitClient', Ses__Region: 'us-east-2',
    Ses__FromEmail: 'Orbit <contact@useorbit.org>', Sentry__Environment: 'production',
    Storage__S3__PublicBaseUrl: 'https://api.useorbit.org',
  })) value(api, key, expected)
  assert.match(api, /Storage__S3__Bucket\s*=\s*aws_s3_bucket.uploads\["production"\].bucket/)
  assert.match(text('uploads.tf'), /bucket\s*=\s*"orbit-uploads-\$\{each.key\}-713285551626"/)
})
test('production and staging explicitly enable bot protection', () => {
  const api = configuration.split('  production_api_values = {')[1].split('  staging_api_values =')[0]
  const staging = configuration.split('  staging_api_values = merge(local.production_api_values, {')[1].split('\n  })')[0]
  value(api, 'BotProtection__Enabled', 'true')
  value(staging, 'BotProtection__Enabled', 'true')
})
test('api_secret_keys covers every required API secret', () => {
  const keys = [...configuration.split('api_secret_keys = toset([')[1].split('])')[0].matchAll(/"([^"]+)"/g)].map(match => match[1])
  assert.deepEqual(keys.sort(), ['AI__ApiKey', 'Apns__PrivateKey', 'AppStore__PrivateKey', 'AppleSignIn__PrivateKey', 'Encryption__Key', 'Firebase__CredentialsJson', 'GooglePlay__ServiceAccountJson', 'Google__ClientSecret', 'Jwt__SecretKey', 'Marketing__UnsubscribeSigningKey', 'PostHog__ApiKey', 'SMOKE_TEST_CODE', 'SMOKE_TEST_EMAIL', 'Sentry__Dsn', 'Stripe__SecretKey', 'Stripe__WebhookSecret', 'Vapid__PrivateKey', 'Waitlist__SigningKey', 'Wns__ClientSecret'].sort())
  assert.match(configuration, /for_each = setunion\(local.api_secret_keys, local.api_eval_secret_keys\["production"\], local.production_api_review_keys\)/)
  const review = [...configuration.split('production_api_review_keys = toset([')[1].split('])')[0].matchAll(/"([^"]+)"/g)].map(match => match[1])
  assert.deepEqual(review.sort(), ['REVIEW_ACCOUNT_CODE', 'REVIEW_ACCOUNT_EMAIL'])
  assert.ok(!configuration.split('data "aws_ssm_parameter" "staging_api" {')[1].split('\n}')[0].includes('production_api_review_keys'),
    'the store-review sign-in is production only')
  assert.match(configuration, /for_each = setunion\(local.api_secret_keys, local.api_eval_secret_keys\["staging"\], toset\(\["TEST_ACCOUNTS"\]\)\)/)
  for (const key of ['BotProtection__SecretKey', 'BotProtection__SmokeBypassSecret', 'Auth__BffForwardingSecret', 'Storage__S3__AccessKeyId', 'Storage__S3__SecretAccessKey', 'OnboardingSecurity__SigningSecret', 'Ses__AccessKeyId', 'Ses__SecretAccessKey'])
    assert.ok(configuration.includes(key), `Terraform-managed secret ${key} must reach the API group`)
})
test('both API groups receive the widget site key and independent SSM smoke bypass secrets', () => {
  const password = configuration.split('resource "random_password" "smoke_bypass_secret" {')[1]?.split('\n}')[0]
  assert.ok(password)
  assert.match(password, /for_each = toset\(\["production", "staging"\]\)/)
  assert.match(password, /length\s*=\s*64/)
  assert.match(password, /special\s*=\s*false/)
  const parameter = configuration.split('resource "aws_ssm_parameter" "smoke_bypass_secret" {')[1]?.split('\n}')[0]
  assert.ok(parameter)
  assert.match(parameter, /name\s*=\s*"\/orbit\/\$\{each.key\}\/api\/BotProtection__SmokeBypassSecret"/)
  assert.match(parameter, /type\s*=\s*"SecureString"/)
  assert.match(parameter, /value\s*=\s*each.value.result/)
  for (const environment of ['production', 'staging']) {
    const group = configuration.split(`resource "render_env_group" "${environment}_api" {`)[1].split('\nresource ')[0]
    assert.match(group, /BotProtection__SiteKey\s*=\s*\{ value = cloudflare_turnstile_widget.orbit.sitekey \}/)
    assert.ok(group.includes(`BotProtection__SmokeBypassSecret = { value = aws_ssm_parameter.smoke_bypass_secret["${environment}"].value }`))
  }
})
test('the Turnstile widget runs in invisible mode, as the live widget does', () => {
  const widget = text('cloudflare.tf').split('resource "cloudflare_turnstile_widget" "orbit" {')[1].split('\n}')[0]
  value(widget, 'mode', 'invisible')
})
test('staging landing uses the widget and its host is admitted only by staging', () => {
  const host = 'orbit-landing-staging.onrender.com'
  const landing = text('staging.tf').split('resource "render_static_site" "staging_landing" {')[1].split('\nresource ')[0]
  assert.match(landing, /PUBLIC_TURNSTILE_SITE_KEY\s*=\s*\{ value = cloudflare_turnstile_widget.orbit.sitekey \}/)
  assert.doesNotMatch(landing, /1x00000000000000000000AA/)
  const widget = text('cloudflare.tf').split('resource "cloudflare_turnstile_widget" "orbit" {')[1].split('\n}')[0]
  assert.ok(widget.includes(`"${host}"`))
  const policy = text('onboarding.tf').split('  bot_protection_landing_hostnames = {')[1].split('\n  }')[0]
  assert.match(policy, /staging\s*=\s*\["orbit-landing-staging.onrender.com"\]/)
  assert.doesNotMatch(policy.split('staging')[0], /orbit-landing-staging/)
})
test('neither landing site sets NODE_VERSION, so Render builds with the landing .node-version', () => {
  for (const [file, resource] of [['staging.tf', 'staging_landing'], ['production.tf', 'landing']]) {
    const site = text(file).split(`resource "render_static_site" "${resource}" {`)[1].split('\nresource ')[0]
    assert.doesNotMatch(site, /NODE_VERSION/, `${resource} must not override the landing .node-version`)
  }
})
test('production web values point at production hosts', () => {
  const web = configuration.split('  production_web_values = {')[1].split('  staging_web_values =')[0]
  value(web, 'API_BASE', 'https://api.useorbit.org')
  value(web, 'NEXT_PUBLIC_SITE_URL', 'https://app.useorbit.org')
  value(web, 'NODE_ENV', 'production')
})
test('each production service links its env group', () => {
  for (const [service, group] of [['production_api', 'production-api'], ['production_web', 'production-web']]) {
    const resource = production.split(`resource "render_web_service" "${service}" {`)[1].split('\nresource ')[0]
    assert.match(resource, /ignore_changes\s*=\s*\[[^\]]*\benv_vars\b/, `${service} must preserve service-level environment variables`)
    assert.match(resource, new RegExp(`ORBIT_TERRAFORM_ENV_GROUP = \\{ value = "${group}" \\}`))
    assert.match(production, new RegExp(`resource "render_env_group_link" "${service}" \\{\\s*env_group_id = render_env_group\\.${service}\\.id\\s*service_ids  = \\[render_web_service\\.${service}\\.id\\]`))
  }
})
test('production database keeps plan version HA and non-empty allow-list', () => {
  const database = production.split('resource "render_postgres" "production" {')[1].split('\nresource ')[0]
  value(database, 'plan', 'basic_1gb')
  value(database, 'version', '17')
  assert.match(database, /high_availability_enabled\s*=\s*false/)
  assert.match(database, /ip_allow_list\s*=\s*var.production_postgres_ip_allow_list/)
  assert.match(database, /length\(var.production_postgres_ip_allow_list\) > 0/)
})
test('production database ignores later allow-list changes', () => {
  const database = production.split('resource "render_postgres" "production" {')[1].split('\nresource ')[0]
  assert.match(database, /ignore_changes\s*=\s*\[[^\]]*\bip_allow_list\b/)
})
test('every fixture that pins sourceHashes matches the repository files it pins', () => {
  const repoRoot = fileURLToPath(new URL('..', import.meta.url))
  const stale = []
  let pinned = 0
  for (const folder of ['tests', 'infra']) {
    const base = join(repoRoot, folder)
    for (const entry of readdirSync(base, { recursive: true })) {
      if (typeof entry !== 'string' || !entry.endsWith('.json')) continue
      const segments = entry.split(sep)
      if (segments.includes('bin') || segments.includes('obj') || segments.includes('node_modules')) continue
      const document = JSON.parse(readFileSync(join(base, entry), 'utf8'))
      if (!document || typeof document !== 'object' || Array.isArray(document) || !document.sourceHashes) continue
      for (const [sourcePath, expected] of Object.entries(document.sourceHashes)) {
        pinned++
        const actual = createHash('sha256').update(readFileSync(join(repoRoot, sourcePath))).digest('hex').toUpperCase()
        if (actual !== expected) stale.push(`${folder}/${segments.join('/')} pins a stale hash of ${sourcePath}`)
      }
    }
  }
  assert.ok(pinned > 0)
  assert.deepEqual(stale, [])
})

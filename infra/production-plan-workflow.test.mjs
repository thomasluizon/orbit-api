import { test } from 'node:test'
import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
const workflow = readFileSync(new URL('../.github/workflows/production-plan.yml', import.meta.url), 'utf8')
const oidc = readFileSync(new URL('./github_oidc.tf', import.meta.url), 'utf8')
test('production plan waits for credential provisioning and runs only on main with a read-only role', () => {
  assert.doesNotMatch(workflow, /^  push:/m)
  assert.match(workflow, /schedule:/)
  assert.match(workflow, /workflow_dispatch:/)
  assert.doesNotMatch(workflow, /pull_request:/)
  assert.match(workflow, /if: github.ref == 'refs\/heads\/main'/)
  assert.match(workflow, /environment: render-operations/)
  assert.match(workflow, /role-to-assume: arn:aws:iam::713285551626:role\/orbit-production-plan/)
  assert.match(workflow, /-lock=false/)
  for (const address of [
    'render_web_service.production_api', 'render_web_service.production_web', 'render_env_group.production_api',
    'render_static_site.landing', 'render_static_site.staging_landing', 'cloudflare_dns_record.existing', 'cloudflare_dns_record.staging',
    'cloudflare_dns_record.ses_dkim', 'cloudflare_dns_record.ses_mail_from_mx', 'cloudflare_dns_record.ses_mail_from_spf',
    'cloudflare_turnstile_widget.orbit', 'cloudflare_workers_script.staging_assetlinks', 'cloudflare_workers_route.staging_assetlinks',
  ]) assert.ok(workflow.includes(`-target=${address}`))
  assert.match(workflow, /show -json .*\| node infra\/check-web-plan.mjs/)
  assert.match(workflow, /show -json .*\| node infra\/check-production-plan.mjs/)
  assert.doesNotMatch(workflow, /upload-artifact|terraform .* apply|tee |cat .*plan/)
})
test('plan role authorizes the configured SSM hierarchy roots and retains child reads', () => {
  const onboarding = readFileSync(new URL('./onboarding.tf', import.meta.url), 'utf8')
    .split('data "aws_ssm_parameters_by_path" "onboarding_platform" {')[1].split('\n}')[0]
  const environments = JSON.parse(onboarding.match(/for_each\s*=\s*toset\((\[[^\]]+\])\)/)[1])
  const path = onboarding.match(/path\s*=\s*"([^"]+)"/)[1]
  const policy = oidc.split('data "aws_iam_policy_document" "production_plan" {')[1]
    .split('\nresource "aws_iam_role_policy"')[0]
  const statements = policy.split('  statement {').slice(1)
  const resourcesFor = action => statements.filter(statement => statement.includes(`"${action}"`)).flatMap(statement => {
    const resources = statement.match(/resources\s*=\s*\[for environment in (\[[^\]]+\]) : "([^"]+)"\]/)
    assert.ok(resources, `${action} must have explicitly scoped environment resources`)
    return JSON.parse(resources[1]).map(environment => resources[2].replace('${environment}', environment))
  })
  const roots = resourcesFor('ssm:GetParametersByPath')
  const children = resourcesFor('ssm:GetParameter')
  for (const environment of environments) {
    const arn = `arn:aws:ssm:us-east-2:713285551626:parameter${path.replace('${each.key}', environment)}`
    assert.ok(roots.includes(arn), `GetParametersByPath must authorize its requested root ${arn}`)
    assert.ok(children.includes(`${arn}/*`), `Parameter reads must retain the scoped children of ${arn}`)
  }
  assert.equal(roots.length, environments.length)
})
test('Sonar imports coverage generated for the production plan checker', () => {
  const sonar = readFileSync(new URL('../.github/workflows/test.yml', import.meta.url), 'utf8')
  const reports = sonar.match(/sonar.javascript.lcov.reportPaths="([^"]+)"/)[1].split(',')
  const report = 'coverage/production-plan.lcov'
  assert.ok(reports.includes(report), 'Production plan coverage must be imported into Sonar')
  assert.ok(sonar.includes(`--test-coverage-include=infra/check-production-plan.mjs --test-reporter=lcov --test-reporter-destination=${report} infra/check-production-plan.test.mjs`))
})
test('plan role grants only reads with one state object and bounded provider dependencies', () => {
  const role = oidc.split('resource "aws_iam_role" "production_plan"')[1]
  assert.match(role, /assume_role_policy = data.aws_iam_policy_document.staging_reseed_trust.json/)
  const subjects = oidc.match(/githubusercontent\.com:sub"\s*values\s*=\s*\[([^\]]*)\]/)[1].match(/"[^"]+"/g).map(value => value.slice(1, -1))
  assert.deepEqual(subjects, [
    'repo:thomasluizon/orbit-api:environment:render-operations',
    'repo:orbit-habits@362779983/orbit-api@1151866757:environment:render-operations',
  ], 'A transfer after 2026-07-15 moves the repository to the immutable subject with the owner ID and the repository ID')
  assert.match(role, /actions\s*=\s*\["s3:GetObject"\]\s*resources\s*=\s*\["arn:aws:s3:::orbit-terraform-state-713285551626\/render\/terraform.tfstate"\]/)
  assert.doesNotMatch(role, /:(?:Put|Delete|Create|Update|Send|Tag|Untag|Attach|Detach|AssumeRole)\w*"/)
  assert.match(role, /kms:ViaService/)
  assert.match(role, /kms:EncryptionContext:PARAMETER_ARN/)
})
test('image paths take the owner from ghcr_owner and the plan passes GHCR_OWNER in lowercase', () => {
  for (const file of ['production.tf', 'staging.tf']) {
    const source = readFileSync(new URL(`./${file}`, import.meta.url), 'utf8')
    const paths = [...source.matchAll(/image_url\s*=\s*"([^"]+)"/g)].map(match => match[1])
    assert.equal(paths.length, 2, file)
    for (const path of paths) assert.match(path, /^ghcr\.io\/\$\{var\.ghcr_owner\}\/orbit-(api|web)$/, file)
  }
  const variables = readFileSync(new URL('./variables.tf', import.meta.url), 'utf8')
  assert.match(variables, /variable "ghcr_owner" \{[^}]*default\s*=\s*"thomasluizon"/)
  assert.match(workflow, /GHCR_OWNER: \$\{\{ vars\.GHCR_OWNER \}\}/)
  assert.match(workflow, /if \[ -n "\$GHCR_OWNER" \]; then export TF_VAR_ghcr_owner="\$\{GHCR_OWNER,,\}"; fi/)
})
test('plan credentials grant each read that a targeted refresh makes', () => {
  const cloudflareReads = {
    cloudflare_dns_record: 'Zone DNS Read',
    cloudflare_turnstile_widget: 'Account Turnstile Read',
    cloudflare_workers_route: 'Zone Workers Routes Read',
    cloudflare_workers_script: 'Account Workers Scripts Read',
  }
  const readme = readFileSync(new URL('./README.md', import.meta.url), 'utf8')
  const token = readme.match(/`CLOUDFLARE_READ_ONLY_API_TOKEN` \(([^)]+)\)/)[1]
  const types = new Set([...workflow.matchAll(/-target=(cloudflare_\w+)\./g)].map(match => match[1]))
  for (const type of types) {
    assert.ok(cloudflareReads[type], `${type} needs a mapped Cloudflare read permission`)
    assert.ok(token.includes(cloudflareReads[type]), `The read-only token must list ${cloudflareReads[type]} for ${type}`)
  }
  const identity = oidc.split('  statement {').find(statement => statement.includes('aws_sesv2_email_identity.orbit'))
  for (const action of ['ses:GetEmailIdentity', 'ses:ListTagsForResource']) {
    assert.ok(identity.includes(`"${action}"`), `The SES identity refresh needs ${action}`)
  }
})

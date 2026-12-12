import { test } from 'node:test'
import assert from 'node:assert/strict'
import { spawnSync } from 'node:child_process'
import { readdirSync, readFileSync } from 'node:fs'
import { join, posix } from 'node:path'
import { fileURLToPath } from 'node:url'
const repoRoot = fileURLToPath(new URL('..', import.meta.url))
const ignoredDirs = new Set(['.git', '.terraform', 'TestResults', 'bin', 'coverage', 'node_modules', 'obj'])
const workflow = readFileSync(new URL('../.github/workflows/production-plan.yml', import.meta.url), 'utf8')
const oidc = readFileSync(new URL('./github_oidc.tf', import.meta.url), 'utf8')
function listJsFiles(directory = '') {
  const files = []
  for (const entry of readdirSync(join(repoRoot, directory), { withFileTypes: true })) {
    const relative = directory ? `${directory}/${entry.name}` : entry.name
    if (entry.isDirectory() && !ignoredDirs.has(entry.name)) files.push(...listJsFiles(relative))
    else if (entry.isFile() && /\.[cm]?[jt]sx?$/.test(entry.name)) files.push(relative)
  }
  return files
}
function parseCoverageCommands(workflowText) {
  return workflowText.split('\n')
    .map(line => line.trim())
    .filter(line => line.startsWith('node ') && line.includes('--experimental-test-coverage'))
    .map(line => {
      const tokens = line.split(/\s+/).map(token => token.replaceAll("'", '').replaceAll('"', ''))
      const includes = tokens.filter(t => t.startsWith('--test-coverage-include=')).map(t => t.slice('--test-coverage-include='.length))
      const reporters = tokens.filter(t => t.startsWith('--test-reporter=')).map(t => t.slice('--test-reporter='.length))
      const destinations = tokens.filter(t => t.startsWith('--test-reporter-destination=')).map(t => t.slice('--test-reporter-destination='.length))
      const testPatterns = tokens.slice(1).filter(t => !t.startsWith('-'))
      const lcovIndex = reporters.indexOf('lcov')
      return { includes, report: lcovIndex >= 0 ? destinations[lcovIndex] : null, testPatterns }
    })
}
function importsSource(testFile, source) {
  const content = readFileSync(join(repoRoot, testFile), 'utf8')
  const specifiers = [...content.matchAll(/from\s+['"](\.[^'"]+)['"]/g)].map(match => match[1])
  return specifiers.some(specifier => posix.normalize(`${posix.dirname(testFile)}/${specifier}`) === source)
}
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
test('Sonar imports LCOV coverage for every analyzed JavaScript source file', () => {
  const sonar = readFileSync(new URL('../.github/workflows/test.yml', import.meta.url), 'utf8')
  const reports = sonar.match(/sonar\.javascript\.lcov\.reportPaths="([^"]+)"/)[1].split(',')
  const exclusions = [
    ...sonar.match(/sonar\.exclusions="([^"]+)"/)[1].split(','),
    ...sonar.match(/sonar\.coverage\.exclusions="([^"]+)"/)[1].split(','),
    'tests/**',
    '**/*.test.*',
  ]
  const allJsFiles = listJsFiles()
  const sources = allJsFiles.filter(file => !exclusions.some(pattern => posix.matchesGlob(file, pattern)))
  assert.ok(sources.length > 0, 'Expected at least one Sonar-analyzed JavaScript source file')
  const commands = parseCoverageCommands(sonar)
  for (const report of reports) {
    assert.ok(commands.some(cmd => cmd.report === report), `No coverage command writes ${report}`)
  }
  for (const source of sources) {
    const matching = commands.filter(cmd => reports.includes(cmd.report) && cmd.includes.some(pattern => posix.matchesGlob(source, pattern)))
    assert.ok(matching.length > 0, `Sonar coverage must include ${source}`)
    const testFiles = matching.flatMap(cmd => allJsFiles.filter(file => cmd.testPatterns.some(pattern => posix.matchesGlob(file, pattern))))
    assert.ok(testFiles.some(testFile => importsSource(testFile, source)), `A covered test file must import ${source}`)
  }
})
test('plan role grants only reads with one state object and bounded provider dependencies', () => {
  const role = oidc.split('resource "aws_iam_role" "production_plan"')[1]
  assert.match(role, /assume_role_policy = data.aws_iam_policy_document.staging_reseed_trust.json/)
  const subjects = oidc.match(/githubusercontent\.com:sub"\s*values\s*=\s*\[([^\]]*)\]/)[1].match(/"[^"]+"/g).map(value => value.slice(1, -1))
  assert.deepEqual(subjects, [
    'repo:orbit-habits@362779983/orbit-api@1151866757:environment:render-operations',
  ], 'The role trusts only the immutable subject with the owner ID and the repository ID')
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
  assert.match(variables, /variable "ghcr_owner" \{[^}]*default\s*=\s*"orbit-habits"/)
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
test('the scan step runs only with both Sonar variables and names them when one is empty', () => {
  const step = readFileSync(new URL('../.github/workflows/test.yml', import.meta.url), 'utf8')
    .split('      - name: SonarScanner Begin\n')[1].split('\n\n')[0]
  assert.match(step, /SONAR_PROJECT_KEY: \$\{\{ vars\.SONAR_PROJECT_KEY \}\}\n/)
  assert.match(step, /SONAR_ORGANIZATION: \$\{\{ vars\.SONAR_ORGANIZATION \}\}\n/)
  const script = step.split('        run: |\n')[1].split('\n').map(line => line.slice(10)).join('\n')
  const run = (key, organization) => spawnSync('bash', ['-e', '-c', `dotnet() { printf '%s\\n' "$@"; }\n${script}`], {
    encoding: 'utf8',
    env: { PATH: process.env.PATH, SONAR_PROJECT_KEY: key, SONAR_ORGANIZATION: organization, SONAR_TOKEN: 'token' },
  })
  for (const [key, organization] of [['', ''], ['orbit-habits_orbit-api', ''], ['', 'orbit-habits']]) {
    const result = run(key, organization)
    assert.equal(result.status, 1)
    assert.match(result.stdout, /^::error::.*SONAR_PROJECT_KEY and SONAR_ORGANIZATION/)
    assert.doesNotMatch(result.stdout, /sonarscanner/)
  }
  const result = run('orbit-habits_orbit-api', 'orbit-habits')
  assert.equal(result.status, 0)
  assert.match(result.stdout, /^\/k:orbit-habits_orbit-api\n\/o:orbit-habits$/m)
})
test('both landing sites build from the organization repository', () => {
  for (const file of ['production.tf', 'staging.tf']) {
    const source = readFileSync(new URL(`./${file}`, import.meta.url), 'utf8')
    const urls = [...source.matchAll(/repo_url\s*=\s*"([^"]+)"/g)].map(match => match[1])
    assert.deepEqual(urls, ['https://github.com/orbit-habits/orbit-landing-page'], file)
  }
})
test('the agent-search job runs the check with a read-only token, no environment and no secret', () => {
  const job = workflow.split('\n  agent-search:\n')[1]
  assert.ok(job, 'The workflow needs the job agent-search')
  assert.match(job, /run: node infra\/check-agent-search\.mjs/)
  assert.match(job, /permissions:\n      contents: read/)
  assert.doesNotMatch(job, /environment:|secrets\.|id-token/)
})

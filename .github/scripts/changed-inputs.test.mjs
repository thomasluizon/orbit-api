import { test } from 'node:test'
import assert from 'node:assert/strict'
import { execFileSync, spawnSync } from 'node:child_process'
import { mkdirSync, mkdtempSync, readdirSync, readFileSync, renameSync, rmSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { dirname, join } from 'node:path'
import { fileURLToPath } from 'node:url'

const script = fileURLToPath(new URL('./changed-inputs.sh', import.meta.url))
const groups = ['tests', 'docker', 'openapi', 'csharp', 'actions', 'deps', 'infra']

function write(root, path, text = 'content\n') {
  mkdirSync(dirname(join(root, path)), { recursive: true })
  writeFileSync(join(root, path), text)
}

/** A repository whose HEAD merges a pull request branch into main, as actions/checkout presents it. */
function pullRequest(t, change, mainPath = 'docs-on-main.md') {
  const root = mkdtempSync(join(tmpdir(), 'orbit-changed-inputs-'))
  t.after(() => rmSync(root, { recursive: true, force: true }))
  const git = (...args) => execFileSync('git', args, { cwd: root, encoding: 'utf8' })
  git('init', '--quiet', '--initial-branch=main')
  git('config', 'user.name', 'Changed inputs test')
  git('config', 'user.email', 'changed-inputs@example.org')
  write(root, 'README.md')
  write(root, 'src/Orbit.Api/Controllers/HabitsController.cs')
  git('add', '.')
  git('commit', '--quiet', '-m', 'base')
  git('checkout', '--quiet', '-b', 'feature')
  change(root, git)
  git('add', '-A')
  git('commit', '--quiet', '-m', 'change')
  git('checkout', '--quiet', 'main')
  write(root, mainPath)
  git('add', '.')
  git('commit', '--quiet', '-m', 'main moved')
  git('merge', '--quiet', '--no-ff', '-m', 'merge', 'feature')
  return root
}

function run(root, event, args = groups) {
  const output = join(root === null ? mkdtempSync(join(tmpdir(), 'orbit-changed-inputs-output-')) : root, 'github-output')
  writeFileSync(output, '')
  const result = spawnSync('bash', [script, ...args], {
    cwd: root ?? tmpdir(),
    encoding: 'utf8',
    env: { ...process.env, GITHUB_EVENT_NAME: event, GITHUB_OUTPUT: output },
  })
  const flags = Object.fromEntries(readFileSync(output, 'utf8').trim().split('\n').filter(Boolean).map(line => line.split('=')))
  return { ...result, flags }
}

function changedOnly(t, path) {
  return run(pullRequest(t, root => write(root, path)), 'pull_request').flags
}

test('a docs change selects only the infrastructure tests, which read every Markdown file', t => {
  assert.deepEqual(changedOnly(t, 'docs/notes.md'), Object.fromEntries(groups.map(group => [group, String(group === 'infra')])))
})

test('a change on main after the branch point is not a change of the pull request', t => {
  const { flags } = run(pullRequest(t, root => write(root, 'docs/notes.md'), 'src/Orbit.Domain/Entities/Moved.cs'), 'pull_request')
  assert.equal(flags.tests, 'false')
  assert.equal(flags.csharp, 'false')
})

test('an API source change selects the tests, the image and the C# analysis', t => {
  const flags = changedOnly(t, 'src/Orbit.Api/Controllers/NewController.cs')
  assert.equal(flags.tests, 'true')
  assert.equal(flags.docker, 'true')
  assert.equal(flags.csharp, 'true')
  assert.equal(flags.openapi, 'false')
  assert.equal(flags.actions, 'false')
  assert.equal(flags.deps, 'false')
  assert.equal(flags.infra, 'false')
})

test('a published OpenAPI document selects the breaking-change gate', t => {
  const flags = changedOnly(t, 'src/Orbit.Api/openapi_v2-r2.json')
  assert.equal(flags.openapi, 'true')
  assert.equal(flags.tests, 'true')
})

for (const path of ['infra/configuration.tf', '.github/migration-locks.json', 'evals/astra/dates.json', 'coverlet.runsettings']) {
  test(`${path} is an input of the C# tests`, t => {
    assert.equal(changedOnly(t, path).tests, 'true')
  })
}

test('a path that carries the retired product name is an input of the legacy name guard', t => {
  assert.equal(changedOnly(t, 'docs/astra-notes.md').tests, 'true')
  assert.equal(changedOnly(t, 'docs/Astra.md').tests, 'true')
})

for (const path of ['Directory.Build.props', 'Directory.Build.targets']) {
  test(`${path} is an input of every C# build and the dependency review`, t => {
    const flags = changedOnly(t, path)
    assert.equal(flags.tests, 'true')
    assert.equal(flags.docker, 'true')
    assert.equal(flags.csharp, 'true')
    assert.equal(flags.deps, 'true')
  })
}

for (const path of ['src/Orbit.Api/Orbit.Api.csproj', 'tests/Orbit.Analyzers.Tests/Directory.Packages.props', 'infra/package-lock.json', '.config/dotnet-tools.json', '.github/workflows/test.yml', '.github/dependabot.yml']) {
  test(`${path} is an input of the dependency review`, t => {
    assert.equal(changedOnly(t, path).deps, 'true')
  })
}

for (const path of ['infra/configuration.tf', '.github/scripts/render-release.sh', '.github/scripts/staging-reseed-data.py', '.github/scripts/test-postgres-access.sh', '.github/workflows/release.yml', 'src/Orbit.Api/OpenApi/README.md']) {
  test(`${path} is an input of the Render infrastructure validation`, t => {
    assert.equal(changedOnly(t, path).infra, 'true')
  })
}

test('a memory guard script selects the image job but not the C# analysis', t => {
  const flags = changedOnly(t, '.github/scripts/api-memory-container.sh')
  assert.equal(flags.docker, 'true')
  assert.equal(flags.csharp, 'false')
})

test('a rename out of src counts the old path', t => {
  const flags = run(pullRequest(t, root => {
    mkdirSync(join(root, 'docs'), { recursive: true })
    renameSync(join(root, 'src/Orbit.Api/Controllers/HabitsController.cs'), join(root, 'docs/HabitsController.cs'))
  }), 'pull_request').flags
  assert.equal(flags.tests, 'true')
  assert.equal(flags.csharp, 'true')
})

test('a Guards workflow change selects every gate of Guards and the actions analysis', t => {
  const flags = changedOnly(t, '.github/workflows/guards.yml')
  assert.deepEqual(flags, { tests: 'false', docker: 'false', openapi: 'true', csharp: 'false', actions: 'true', deps: 'true', infra: 'true' })
})

test('the filter script is an input of every group', t => {
  assert.deepEqual(changedOnly(t, '.github/scripts/changed-inputs.sh'), Object.fromEntries(groups.map(group => [group, 'true'])))
})

for (const event of ['push', 'workflow_dispatch', 'schedule']) {
  test(`${event} selects every group without reading git`, () => {
    const result = run(null, event)
    assert.equal(result.status, 0, result.stderr)
    assert.deepEqual(result.flags, Object.fromEntries(groups.map(group => [group, 'true'])))
  })
}

const workflows = new URL('../workflows/', import.meta.url)
const read = file => readFileSync(new URL(file, workflows), 'utf8')

// Each job holds one of the shared slots of the account: https://docs.github.com/en/actions/reference/limits
test('a pull request starts only the listed jobs, so a new gate becomes a step of Guards', () => {
  const jobs = readdirSync(workflows)
    .filter(file => /^ {2}pull_request(_target)?:/m.test(read(file)))
    .flatMap(file => [...read(file).split(/^jobs:\n/m)[1].matchAll(/^ {2}([\w-]+):$/gm)].map(match => `${file}:${match[1]}`))
  assert.deepEqual(jobs.sort(), ['codeql.yml:analyze', 'guards.yml:guards','test.yml:docker-bundle', 'test.yml:migration-guard', 'test.yml:unit-tests'])
})

for (const [name, group] of [['OpenAPI Breaking-Change Gate', 'openapi'], ['Dependency Review', 'deps'], ['Validate Render infrastructure', 'infra']]) {
  test(`Guards runs ${name} on a pull request that changes the ${group} group`, () => {
    const guards = read('guards.yml')
    assert.match(guards, new RegExp(`run: bash \\.github/scripts/changed-inputs\\.sh .*\\b${group}\\b`))
    const step = guards.split(/^ {6}- /m).find(text => text.startsWith(`name: ${name}\n`))
    assert.ok(step?.includes(`if: \${{ !cancelled() && github.event_name == 'pull_request' && steps.inputs.outputs.${group} == 'true' }}\n`))
  })
}

test('an unknown group fails instead of skipping work', () => {
  const result = run(null, 'push', ['tests', 'everything'])
  assert.equal(result.status, 2)
  assert.match(result.stderr, /unknown input group: everything/)
})

/** orbit-drive sends a barrier failure to the owner by its step name: https://github.com/orbit-habits/orbit-ui-mobile/blob/main/tools/lib/github.mjs */
test('Unit Tests runs the migration guards on a pull request, with the deployment barriers after the build', () => {
  const workflow = readFileSync(new URL('../workflows/test.yml', import.meta.url), 'utf8')
  const job = workflow.split('\n    name: Unit Tests\n')[1].split(/^ {2}[\w-]+:$/m)[0]
  const steps = job.split(/^ {6}- /m)
  const index = name => steps.findIndex(step => step.startsWith(`name: ${name}\n`))
  const setup = index('Setup .NET')
  for (const name of ['Fail on edits to applied migrations', 'Fail on non-idempotent raw index SQL in new migrations']) {
    assert.ok(index(name) >= 0 && index(name) < setup, name)
    assert.ok(steps[index(name)].startsWith(`name: ${name}\n        if: github.event_name == 'pull_request'\n`), name)
  }
  const barrier = index('Require deployment barriers for schema contractions')
  assert.ok(barrier > index('Build'))
  assert.match(steps[barrier], /if: github\.event_name == 'pull_request' && steps\.inputs\.outputs\.tests == 'true'\n {8}env:\n {10}ORBIT_MIGRATION_GUARD_BASE: origin\/\$\{\{ github\.base_ref \}\}\n {8}run: dotnet test .*~RollingMigrationGateTests\|FullyQualifiedName~MigrationLockGateTests/)
  assert.equal(workflow.match(/ORBIT_MIGRATION_GUARD_BASE:/g).length, 1)
})

/** orbit-drive sends a barrier failure to the owner only on a failed check with this job name and step name: https://github.com/orbit-habits/orbit-ui-mobile/blob/main/tools/lib/github.mjs */
test('a failed deployment barrier of Unit Tests also fails a check named Guard Migrations', () => {
  const workflow = readFileSync(new URL('../workflows/test.yml', import.meta.url), 'utf8')
  const jobs = workflow.split(/^jobs:\n/m)[1].split(/^(?= {2}[\w-]+:$)/m)
  const job = name => jobs.find(text => text.includes(`\n    name: ${name}\n`)) ?? ''
  const unit = job('Unit Tests')
  assert.ok(unit.includes('\n    outputs:\n      barrier: ${{ steps.barrier.outcome }}\n'), 'Unit Tests publishes the barrier result')
  assert.ok(unit.includes('- name: Require deployment barriers for schema contractions\n        id: barrier\n'), 'the barrier step has the id')
  const signal = job('Guard Migrations')
  assert.ok(signal.includes("\n    needs: unit-tests\n    if: ${{ !cancelled() && needs.unit-tests.outputs.barrier == 'failure' }}\n"), 'Guard Migrations starts only after a failed barrier')
  const steps = signal.split(/^ {6}- /m).slice(1)
  assert.equal(steps.length, 1)
  assert.ok(steps[0].startsWith('name: Require deployment barriers for schema contractions\n'))
  assert.match(steps[0], /\n {10}exit 1\n/)
})

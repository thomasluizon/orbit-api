import { test } from 'node:test'
import assert from 'node:assert/strict'
import { readdirSync, readFileSync } from 'node:fs'

const workflows = new URL('../workflows/', import.meta.url)
const reference = /^(?!\s*#).*?\buses["']?\s*:\s*["']?(pullfrog\/pullfrog(?![\w.-])[^\s"',}\]]*)/gim
const frozen = /^pullfrog\/pullfrog\/pinned@[0-9a-f]{40}$/

const references = (text) => [...text.matchAll(reference)].map((match) => match[1])
const unfrozen = (text) => references(text).filter((ref) => !frozen.test(ref))
const sha = 'a'.repeat(40)

test('every Pullfrog action in a workflow is frozen on one release', () => {
  const found = readdirSync(workflows)
    .filter((name) => /\.ya?ml$/.test(name))
    .flatMap((name) => {
      const text = readFileSync(new URL(name, workflows), 'utf8')
      return references(text).map((ref) => ({ name, ref }))
    })
  assert.notEqual(found.length, 0, 'found no Pullfrog action to check')
  assert.deepEqual(found.filter(({ ref }) => !frozen.test(ref)), [])
})

test('accepts the pinned action at a full commit SHA', () => {
  assert.deepEqual(unfrozen(`        uses: pullfrog/pullfrog/pinned@${sha} # v0`), [])
})

test('rejects every form that can run a later npm release', () => {
  for (const ref of [
    `pullfrog/pullfrog@${sha}`,
    'pullfrog/pullfrog/pinned@v0',
    `pullfrog/pullfrog/pinned@${sha.slice(1)}`,
    `pullfrog/pullfrog/pinned@${sha}a`,
    `pullfrog/pullfrog/get-installation-token@${sha}`,
    `Pullfrog/Pullfrog@${sha}`,
  ]) {
    for (const line of [`  uses: ${ref}`, `  - uses: "${ref}" # v0`, `  - { uses: '${ref}' }`]) {
      assert.deepEqual(unfrozen(line), [ref], line)
    }
  }
})

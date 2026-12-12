import { execFileSync } from 'node:child_process'
import { readFileSync } from 'node:fs'
import { parse, visit } from 'graphql'
import MarkdownIt from 'markdown-it'

const repositoryRoot = new URL('..', import.meta.url)
const recordUrl = new URL('./evidence/cloudflare-graphql-agent-queries.json', import.meta.url)
const fixtureDirectory = 'infra/fixtures/graphql-docs/'
const markdownParser = new MarkdownIt()
const datasetParents = new Set(['zones', 'accounts'])
const filterCombinators = new Set(['AND', 'OR'])

export function readRecord() {
  return JSON.parse(readFileSync(recordUrl, 'utf8'))
}

export function listMarkdownFiles(root = repositoryRoot) {
  return execFileSync('/usr/bin/git', ['ls-files', '*.md'], { cwd: root, encoding: 'utf8' })
    .split('\n')
    .filter(file => file && !file.startsWith(fixtureDirectory))
}

export function extractFences(markdown) {
  return markdownParser
    .parse(markdown, {})
    .filter(token => token.type === 'fence' && ['graphql', 'gql'].includes(token.info.trim().split(/\s+/)[0].toLowerCase()))
    .map(token => ({ line: token.map[0] + 1, source: token.content }))
}

function childFields(field) {
  return field.selectionSet ? field.selectionSet.selections : []
}

function argumentValue(field, name) {
  const argument = (field.arguments ?? []).find(candidate => candidate.name.value === name)
  return argument ? argument.value : null
}

function filterFieldNames(value) {
  const names = []
  if (!value) return names
  visit(value, {
    ObjectField(node) {
      if (!filterCombinators.has(node.name.value)) names.push(node.name.value)
    },
  })
  return names
}

function orderByValues(value) {
  if (!value) return []
  const items = value.kind === 'ListValue' ? value.values : [value]
  return items.filter(item => item.kind === 'EnumValue').map(item => item.value)
}

function unlisted(names, listed) {
  return names.filter(name => !listed.includes(name))
}

function checkDataset(field, entry, where) {
  const problems = []
  const report = (kind, name) => problems.push(`${where}: ${kind} ${name} of ${field.name.value} is not in the recorded introspection`)
  const names = parent => childFields(parent).flatMap(child => {
    if (child.kind === 'Field') return [child]
    problems.push(`${where}: a fragment inside ${parent.name.value} hides its names from the check, write the fields out`)
    return []
  })
  for (const name of unlisted((field.arguments ?? []).map(argument => argument.name.value), entry.args)) report('argument', name)
  for (const name of unlisted(filterFieldNames(argumentValue(field, 'filter')), entry.filterFields)) report('filter field', name)
  for (const name of unlisted(orderByValues(argumentValue(field, 'orderBy')), entry.orderBy)) report('orderBy value', name)
  for (const child of names(field)) {
    if (!entry.groupFields.includes(child.name.value)) report('field', child.name.value)
    if (child.name.value !== 'dimensions') continue
    for (const dimension of names(child)) if (!entry.dimensions.includes(dimension.name.value)) report('dimension', dimension.name.value)
  }
  return problems
}

export function checkFence(source, record, where) {
  let document
  try {
    document = parse(source)
  } catch (error) {
    return [`${where}: the graphql fence does not parse: ${error.message}`]
  }
  const problems = []
  let datasets = 0
  visit(document, {
    Field(node) {
      const name = node.name.value
      if (Object.hasOwn(record.datasets, name)) {
        datasets += 1
        problems.push(...checkDataset(node, record.datasets[name], where))
      } else if (datasetParents.has(name)) {
        for (const child of childFields(node)) {
          if (child.kind !== 'Field') problems.push(`${where}: a fragment inside ${name} hides its names from the check, write the fields out`)
          else if (child.name.value !== '__typename' && !Object.hasOwn(record.datasets, child.name.value)) {
            datasets += 1
            problems.push(`${where}: record the introspection of ${child.name.value} in infra/evidence/ first`)
          }
        }
      }
    },
  })
  if (datasets === 0) problems.push(`${where}: no dataset found in the fence, so nothing in it is checked against infra/evidence/`)
  return problems
}

export function checkMarkdown(markdown, file, record) {
  const fences = extractFences(markdown)
  const problems = fences.flatMap(fence => checkFence(fence.source, record, `${file}:${fence.line}`))
  return { problems, fences: fences.length }
}

export function checkRepository(root = repositoryRoot, record = readRecord()) {
  const files = listMarkdownFiles(root)
  const result = { problems: [], fences: 0, files: files.length }
  for (const file of files) {
    const checked = checkMarkdown(readFileSync(new URL(file, root), 'utf8'), file, record)
    result.problems.push(...checked.problems)
    result.fences += checked.fences
  }
  return result
}

import assert from "node:assert/strict"
import { readdirSync, readFileSync } from "node:fs"
import { join, resolve } from "node:path"
import { test } from "node:test"

const directory = resolve(import.meta.dirname, "../../.github/workflows")

function actionsCacheLines(source) {
  return source.split("\n").filter(line => /\btype=gha\b/.test(line)).map(line => line.trim())
}

test("no workflow gives an image build the GitHub Actions cache", () => {
  const found = readdirSync(directory).flatMap(name =>
    actionsCacheLines(readFileSync(join(directory, name), "utf8")).map(line => `${name}: ${line}`))
  // https://github.com/moby/buildkit/blob/master/cache/remotecache/gha/gha.go downloads a cached layer with no time limit.
  assert.deepEqual(found, [], "Remove type=gha: a slow cached layer download can use the whole job limit")
})

test("the check finds a cache source and a conditional cache target", () => {
  const source = [
    "          cache-from: type=gha,scope=api-image",
    "          cache-to: ${{ github.event_name != 'pull_request' && 'type=gha,mode=max' || '' }}",
    "          push: true",
  ].join("\n")
  assert.deepEqual(actionsCacheLines(source), source.split("\n").slice(0, 2).map(line => line.trim()))
})

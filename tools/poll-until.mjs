/** Polls `read(timeoutMs)` until `accept(answer)` is true: the 180 s budget, 5 s interval and 10 s attempt timeout of a release. */
export async function pollUntil(read, accept, { budgetMs = 180_000, intervalMs = 5000 } = {}) {
  const started = performance.now()
  const deadline = started + budgetMs
  const poll = { attempts: 0, matched: false }
  while (!poll.matched && deadline - performance.now() >= 1) {
    poll.attempts += 1
    try {
      poll.last = await read(Math.floor(Math.min(10_000, deadline - performance.now())))
      poll.error = undefined
      poll.matched = accept(poll.last) && performance.now() < deadline
    } catch (error) {
      poll.error = error
    }
    const remaining = deadline - performance.now()
    if (!poll.matched && remaining > 0) await new Promise(resolve => setTimeout(resolve, Math.min(intervalMs, remaining)))
  }
  return { ...poll, elapsed: ((performance.now() - started) / 1000).toFixed(3) }
}

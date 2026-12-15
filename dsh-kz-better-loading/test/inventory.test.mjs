import assert from 'node:assert/strict'
import test from 'node:test'
import { installMetadataCache } from '../inventory-cache.mjs'

class Packages {
  calls = 0
  resolution = {}
  metaOf(specifier, parent) {
    this.calls++
    return { title: { en: `${specifier} at ${parent}` } }
  }
}

test('reuses metadata within the resolution base and keeps returned maps independent', () => {
  const service = new Packages()
  installMetadataCache(service)
  const first = service.metaOf('bundle/ui', 'a')
  first.title.en = 'edited'
  assert.equal(service.metaOf('bundle/ui', 'a').title.en, 'bundle/ui at a')
  service.metaOf('bundle/ui', 'b')
  service.metaOf('bundle', 'a')
  assert.equal(service.calls, 3)
})

test('generation changes and elapsed TTL each trigger a fresh read', () => {
  let time = 0
  const service = new Packages()
  installMetadataCache(service, { now: () => time, ttlMs: 20 })
  service.metaOf('pkg', 'a')
  service.resolution = {}
  service.metaOf('pkg', 'a')
  time = 19
  service.metaOf('pkg', 'a')
  time++
  service.metaOf('pkg', 'a')
  assert.equal(service.calls, 3)
})

test('absence, diagnostics and exceptions stay retryable', () => {
  const outcomes = [undefined, { error: 'invalid icon' }, new Error('failed'), { title: 'ok' }]
  const service = { metaOf() {
    const outcome = outcomes.shift()
    if (outcome instanceof Error) throw outcome
    return outcome
  } }
  installMetadataCache(service)
  const read = () => service.metaOf('pkg', 'a')
  assert.equal(read(), undefined)
  assert.deepEqual(read(), { error: 'invalid icon' })
  assert.throws(read, /failed/)
  assert.deepEqual(read(), { title: 'ok' })
  assert.deepEqual(read(), { title: 'ok' })
})

test('disposal restores the original descriptor and preserves later decorators', () => {
  const service = new Packages()
  const dispose = installMetadataCache(service)
  dispose()
  assert.equal(Object.hasOwn(service, 'metaOf'), false)
  const disposeAgain = installMetadataCache(service)
  const decorated = service.metaOf.bind(service)
  const later = service.metaOf = (...args) => decorated(...args)
  disposeAgain()
  assert.equal(service.metaOf, later)
  service.metaOf('pkg', 'a')
  service.metaOf('pkg', 'a')
  assert.equal(service.calls, 2)
})

test('reopening after several minutes is warm and updates hand-edited metadata asynchronously', async () => {
  let time = 0
  let title = 'old'
  const service = { calls: 0, metaOf() { this.calls++; return { title } } }
  const dispose = installMetadataCache(service, { now: () => time, stepMs: 1 })
  try {
    assert.equal(service.metaOf('p', 'a').title, 'old')
    time = 7 * 60_000
    title = 'edited'
    assert.equal(service.metaOf('p', 'a').title, 'old')
    assert.equal(service.metaOf('p', 'a').title, 'old')
    assert.equal(service.calls, 1)
    await new Promise(resolve => setTimeout(resolve, 40))
    assert.equal(service.metaOf('p', 'a').title, 'edited')
    assert.equal(service.calls, 2)
    time += 30 * 60_000
    title = 'hard expiry'
    assert.equal(service.metaOf('p', 'a').title, 'hard expiry')
  } finally { dispose() }
})

test('manager invalidation discards queued work and refreshes metadata immediately', async () => {
  let time = 0
  const service = new Packages()
  const dispose = installMetadataCache(service, { now: () => time, stepMs: 1 })
  try {
    service.metaOf('pkg', 'a')
    time = 6 * 60_000
    service.metaOf('pkg', 'a')
    dispose.invalidate()
    service.metaOf('pkg', 'a')
    await new Promise(resolve => setTimeout(resolve, 40))
    assert.equal(service.calls, 2)
  } finally { dispose() }
})

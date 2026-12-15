import assert from 'node:assert/strict'
import { createRequire } from 'node:module'
import { join } from 'node:path'
import { pathToFileURL } from 'node:url'
import test from 'node:test'
import * as plugin from '../host.js'

test('installed Cordis decorates a real inventory lookup and restores it on unload', {
  skip: !process.env.DSH_INSTALL_DIR && 'set DSH_INSTALL_DIR to the installed @deepseek-ai/dsh directory',
}, async () => {
  const anchor = join(process.env.DSH_INSTALL_DIR, 'package.json')
  const require = createRequire(anchor)
  const load = (name) => import(pathToFileURL(require.resolve(`@deepseek-ai/${name}`)))
  const { Context } = await load('cordis')
  const { PluginPackages } = await load('dsh-app-boot')
  const { readPluginInventory } = await load('dsh-host-plugin-inventory')
  const ctx = new Context()
  let calls = 0
  class MeasuredPackages extends PluginPackages {
    metaOf(...args) {
      calls++
      return super.metaOf(...args)
    }
  }
  const packages = new MeasuredPackages(ctx)
  const baseUrl = pathToFileURL(anchor).href
  const entry = { id: 'inventory', options: { name: '@deepseek-ai/dsh-host-plugin-inventory' }, parent: { tree: { ctx: { baseUrl } } }, fiber: { state: 2 } }
  const projected = { loader: { entries: () => [entry] }, get: () => undefined }
  const read = () => readPluginInventory(projected, (...args) => ctx.get('pluginPackages').metaOf(...args))
  const baseline = await read()
  assert.equal(baseline.entries[0].meta.error, undefined)
  assert.ok(baseline.entries[0].meta.title)
  const fiber = ctx.plugin(plugin)
  try {
    await fiber.await()
    assert.deepEqual(await read(), baseline)
    entry.disabled = true
    entry.fiber.state = 0
    const updated = await read()
    assert.equal(updated.entries[0].enabled, false)
    assert.equal(updated.entries[0].fiberPhase, 'pending')
    assert.deepEqual(updated.entries[0].meta, baseline.entries[0].meta)
    assert.equal(calls, 2)
    ctx.emit('plugin-manager/changed', { reason: 'install' })
    await read()
    assert.equal(calls, 3)
  } finally {
    await fiber.dispose()
  }
  assert.equal(Object.hasOwn(packages, 'metaOf'), false)
  await read()
  assert.equal(calls, 4)
})

test('warming defers all reads, processes one row at a time, and stops on disposal', t => {
  t.mock.timers.enable({ apis: ['setTimeout'] })
  const reads = []
  const entries = ['first', 'group', 'third'].map(name => ({
    options: { name, group: name === 'group' }, parent: { tree: { ctx: { baseUrl: 'base' } } },
  }))
  const dispose = plugin.warmLoader({ entries: () => entries }, { metaOf: id => reads.push(id) }, 4000, 40)
  assert.deepEqual(reads, [])
  t.mock.timers.tick(4000)
  assert.deepEqual(reads, ['first'])
  t.mock.timers.tick(40)
  assert.deepEqual(reads, ['first'])
  dispose()
  t.mock.timers.tick(10000)
  assert.deepEqual(reads, ['first'])
})

import { installMetadataCache } from './inventory-cache.mjs'

export const name = 'dsh-kz-better-loading'
export const inject = ['pluginPackages']

export function apply(ctx) {
  // Cordis returns a different traceable proxy at each use site. Only decorate
  // this service instance, retaining each caller's original method receiver.
  const proxy = ctx.get('pluginPackages')
  const service = proxy[Symbol.for('cordis.original')] ?? proxy
  let cache
  ctx.effect(() => {
    cache = installMetadataCache(service)
    return cache
  }, 'cache plugin display metadata')
  ctx.on('plugin-manager/changed', () => cache.invalidate())
  ctx.inject(['loader'], (scope) => {
    scope.effect(() => warmLoader(scope.loader, proxy), 'warm configured plugin metadata')
  })
}

// The Loader tree is the source used by pluginInventory.list. Warm only its
// configured rows. No synchronous boot scan and no agent/preset construction.
export function warmLoader(loader, packages, delayMs = 4000, stepMs = 40) {
  let rows
  const timer = (fn, ms) => setTimeout(fn, ms).unref()
  let handle = timer(next, delayMs)
  function next() {
    rows ??= loader.entries()[Symbol.iterator]()
    const { value: row, done } = rows.next()
    if (done) return
    if (!row.options.group && row.parent.tree.ctx.baseUrl !== undefined) {
      try { packages.metaOf(row.options.name, row.parent.tree.ctx.baseUrl) } catch { /* retry on demand */ }
    }
    handle = timer(next, stepMs)
  }
  return () => { clearTimeout(handle); rows = undefined }
}

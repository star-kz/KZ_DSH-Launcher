// rc.2's PluginLocalizedMeta consists of plain translation maps and an icon data URL.
// Strings are immutable, so a hit can share even a large icon without copying its bytes.
function copyMetadata(value) {
  const copy = { ...value }
  for (const field of ['title', 'description']) {
    if (typeof copy[field] === 'object') copy[field] = { ...copy[field] }
  }
  return copy
}

export function installMetadataCache(service, {
  ttlMs = 30 * 60_000, refreshMs = 5 * 60_000, stepMs = 40,
  maxEntries = 2048, maxBytes = 32 * 1024 * 1024,
  now = () => performance.now(),
} = {}) {
  const descriptor = Object.getOwnPropertyDescriptor(service, 'metaOf')
  const original = service.metaOf
  const entries = new Map()
  const pending = new Map()
  let timer
  let generation = service.resolution
  let bytes = 0
  let active = true

  function remove(key) {
    bytes -= entries.get(key).bytes
    entries.delete(key)
    pending.delete(key)
  }

  function invalidate() {
    clearTimeout(timer)
    timer = undefined
    entries.clear()
    pending.clear()
    bytes = 0
    generation = service.resolution
  }

  function scheduleRefresh() {
    if (timer || !pending.size) return
    timer = setTimeout(() => {
      timer = undefined
      if (generation !== service.resolution) return invalidate()
      if (!pending.size) return
      const [key, args] = pending.entries().next().value
      remove(key)
      // A failed background read stays evicted. A foreground caller gets a fresh attempt.
      try { metaOf.call(service, ...args) } catch { /* retry on demand */ }
      scheduleRefresh()
    }, stepMs)
    timer.unref()
  }

  function metaOf(specifier, parentURL) {
    if (!active || typeof specifier !== 'string' || typeof parentURL !== 'string') {
      return original.apply(this, arguments)
    }
    if (generation !== service.resolution) invalidate()
    const key = JSON.stringify([specifier, parentURL])
    const hit = entries.get(key)
    if (hit && now() < hit.expires) {
      if (now() >= hit.refresh && !pending.has(key)) {
        pending.set(key, [specifier, parentURL])
        scheduleRefresh()
      }
      return copyMetadata(hit.value)
    }
    if (hit) remove(key)

    const value = original.apply(this, arguments)
    if (!value || Object.keys(value).some(k => !['title', 'description', 'icon'].includes(k))) return value
    const size = 2 * (key.length + JSON.stringify(value).length)
    if (size > maxBytes || maxEntries < 1) return value
    while (entries.size >= maxEntries || bytes + size > maxBytes) remove(entries.keys().next().value)
    const created = now()
    entries.set(key, { value: copyMetadata(value), bytes: size, expires: created + ttlMs, refresh: created + refreshMs })
    bytes += size
    return value
  }

  Object.defineProperty(service, 'metaOf', { configurable: true, writable: true, enumerable: descriptor?.enumerable ?? false, value: metaOf })
  function dispose() {
    active = false
    invalidate()
    generation = undefined
    if (Object.getOwnPropertyDescriptor(service, 'metaOf')?.value !== metaOf) return
    if (descriptor) Object.defineProperty(service, 'metaOf', descriptor)
    else delete service.metaOf
  }
  return Object.assign(dispose, { invalidate })
}

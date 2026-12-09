// A minimal NuGet client for the self-hosted toolchain (SPEC 14): a project's package
// references resolved into a dependency graph from a NuGet V3 feed (nuget.org by default), each package downloaded,
// checked against the lock file, and extracted into the global-packages layout (<root>/<id>/<version>/, lower case) that
// the build reads. No .NET is needed: it runs on any host with fetch and DecompressionStream (Node 18+, a browser, a
// worker); the host gives it its files (`io`, below).
//
// What it does, as NuGet does it for the common case:
//   - versions: SemVer 2.0 (four-part legacy versions too), ranges `1.2`, `[1.2]`, `[1.2,2.0)`, `(,2.0]`. A reference's
//     version is its range's lower bound (NuGet picks the lowest version that satisfies a range);
//   - the graph: a direct reference wins over any transitive one (nearest wins); a package two parents ask for takes the
//     highest of their lower bounds (cousin dependencies); a package no chosen parent asks for any more is dropped;
//   - the framework: each package's dependency group and assets for the nearest compatible framework (net11.0 takes
//     net11.0, then net10.0 down to net5.0, netcoreapp3.1 down to 1.0, netstandard2.1 down to 1.0);
//   - pruning: a dependency the target framework already provides (the ref pack's data/PackageOverrides.txt, as the SDK's
//     conflict resolution reads it) at the asked version or later is not restored;
//   - the lock file (packages.lock.json's shape, version 1): each package's resolved version and the SHA-512 of its
//     .nupkg. A restore with a lock file takes its versions and refuses a package whose hash differs.
// Not done: authenticated or several feeds, floating versions (`1.*`), version conflicts reported as NU1605 (the higher
// version is taken), runtime-specific assets other than browser-wasm, content files, MSBuild props and targets in
// packages, analyzers and source generators.

export const NUGET_ORG = 'https://api.nuget.org/v3/index.json';

// ------------------------------------------------------------------ versions

/** A NuGet version: major.minor.patch[.revision][-prerelease][+metadata]. */
export function parseVersion(s) {
  const m = /^\s*(\d+)(?:\.(\d+))?(?:\.(\d+))?(?:\.(\d+))?(?:-([0-9A-Za-z.-]+))?(?:\+[0-9A-Za-z.-]+)?\s*$/.exec(s);
  if (!m) throw new Error(`nuget: not a version: '${s}'`);
  return { parts: [+m[1], +(m[2] ?? 0), +(m[3] ?? 0), +(m[4] ?? 0)], pre: m[5] ? m[5].split('.') : [], text: s.trim() };
}

export function compareVersions(a, b) {
  if (typeof a === 'string') a = parseVersion(a);
  if (typeof b === 'string') b = parseVersion(b);
  for (let i = 0; i < 4; i++) if (a.parts[i] !== b.parts[i]) return a.parts[i] < b.parts[i] ? -1 : 1;
  if (!a.pre.length || !b.pre.length) return Math.sign(b.pre.length - a.pre.length); // (a release sorts after its prereleases)
  for (let i = 0; i < Math.min(a.pre.length, b.pre.length); i++) {
    const x = a.pre[i], y = b.pre[i], nx = /^\d+$/.test(x), ny = /^\d+$/.test(y);
    if (nx && ny) { if (+x !== +y) return +x < +y ? -1 : 1; }
    else if (nx !== ny) return nx ? -1 : 1;
    else { const c = x.toLowerCase() < y.toLowerCase() ? -1 : x.toLowerCase() > y.toLowerCase() ? 1 : 0; if (c) return c; }
  }
  return Math.sign(a.pre.length - b.pre.length);
}

/** The normalized form NuGet uses in paths and URLs (no leading zeros, a fourth part only when it is not zero, no metadata). */
export function normalizeVersion(s) {
  const v = typeof s === 'string' ? parseVersion(s) : s;
  const p = v.parts[3] ? v.parts : v.parts.slice(0, 3);
  return p.join('.') + (v.pre.length ? '-' + v.pre.join('.') : '');
}

/** A version range: { min, minInclusive, max, maxInclusive } (min or max null when open). */
export function parseRange(s) {
  s = s.trim();
  if (!/^[[(]/.test(s)) return { min: parseVersion(s), minInclusive: true, max: null, maxInclusive: false };
  const open = s[0], close = s.at(-1), body = s.slice(1, -1);
  if (!body.includes(',')) { const v = parseVersion(body); return { min: v, minInclusive: true, max: v, maxInclusive: true }; }
  const [lo, hi] = body.split(',').map((x) => x.trim());
  return { min: lo ? parseVersion(lo) : null, minInclusive: open === '[', max: hi ? parseVersion(hi) : null, maxInclusive: close === ']' };
}

export function satisfies(range, v) {
  if (typeof v === 'string') v = parseVersion(v);
  if (range.min) { const c = compareVersions(v, range.min); if (c < 0 || (c === 0 && !range.minInclusive)) return false; }
  if (range.max) { const c = compareVersions(v, range.max); if (c > 0 || (c === 0 && !range.maxInclusive)) return false; }
  return true;
}

// ------------------------------------------------------------------ frameworks

/** A framework moniker (a folder name `net8.0`, `netstandard2.0`, `netcoreapp3.1`, or a nuspec's `.NETStandard2.0`,
 * `net8.0-windows7.0`) as { family: 'net' | 'netcoreapp' | 'netstandard' | 'netframework' | 'other', version, platform }. */
export function parseFramework(s) {
  let t = s.trim().toLowerCase();
  let platform = '';
  const dash = t.indexOf('-');
  if (dash > 0) { platform = t.slice(dash + 1); t = t.slice(0, dash); }
  let m;
  if ((m = /^\.?netstandard,?(?:version=v)?(\d+(?:\.\d+)*)$/.exec(t))) return { family: 'netstandard', version: m[1], platform };
  if ((m = /^\.?netcoreapp,?(?:version=v)?(\d+(?:\.\d+)*)$/.exec(t))) {
    return +m[1].split('.')[0] >= 5 ? { family: 'net', version: m[1], platform } : { family: 'netcoreapp', version: m[1], platform };
  }
  if ((m = /^net(\d+\.\d+)$/.exec(t)) && +m[1].split('.')[0] >= 5) return { family: 'net', version: m[1], platform };
  if ((m = /^(?:\.netframework|net)(\d+(?:\.\d+)*)$/.exec(t))) return { family: 'netframework', version: m[1], platform };
  return { family: 'other', version: '0', platform };
}

const verKey = (v) => v.split('.').map(Number).concat([0, 0, 0, 0]).slice(0, 4);
const verCmp = (a, b) => { const x = verKey(a), y = verKey(b); for (let i = 0; i < 4; i++) if (x[i] !== y[i]) return x[i] - y[i]; return 0; };

/** How near a framework is to the target: a number, higher is nearer, or -1 when it is not compatible. The target is a
 * `net*` framework (net5.0 and later) with no platform. */
export function frameworkScore(target, candidate) {
  const t = typeof target === 'string' ? parseFramework(target) : target;
  const c = typeof candidate === 'string' ? parseFramework(candidate) : candidate;
  if (t.family !== 'net') throw new Error(`nuget: target framework ${target} is not net5.0 or later`);
  if (c.platform) return -1;
  // (each family's versions spread over a band: net above netcoreapp above netstandard)
  const n = (v) => { const k = verKey(v); return k[0] * 100 + k[1]; };
  if (c.family === 'net') return verCmp(c.version, t.version) <= 0 ? 30000 + n(c.version) : -1;
  if (c.family === 'netcoreapp') return 20000 + n(c.version);
  if (c.family === 'netstandard') return verCmp(c.version, '2.1') <= 0 ? 10000 + n(c.version) : -1;
  return -1;
}

/** The nearest of a list of frameworks (strings), or null. */
export function nearestFramework(target, frameworks) {
  let best = null, bestScore = -1;
  for (const f of frameworks) { const s = frameworkScore(target, f); if (s > bestScore) { best = f; bestScore = s; } }
  return best;
}

// ------------------------------------------------------------------ nuspec

const xmlText = (s) => s.replace(/&lt;/g, '<').replace(/&gt;/g, '>').replace(/&quot;/g, '"').replace(/&apos;/g, "'").replace(/&amp;/g, '&');
const attr = (tag, name) => { const m = new RegExp(`\\s${name}\\s*=\\s*("([^"]*)"|'([^']*)')`, 'i').exec(tag); return m ? xmlText(m[2] ?? m[3]) : null; };

/** A nuspec's id, version and dependency groups ([{ framework, deps: [{ id, range, exclude }] }]; framework '' for the
 * ungrouped list, which applies to every framework). */
export function parseNuspec(xml) {
  xml = xml.replace(/<!--[\s\S]*?-->/g, '');
  const meta = /<metadata[^>]*>([\s\S]*?)<\/metadata>/i.exec(xml)?.[1] ?? '';
  const tagText = (name) => { const m = new RegExp(`<${name}>([^<]*)</${name}>`, 'i').exec(meta); return m ? xmlText(m[1]).trim() : null; };
  const out = { id: tagText('id'), version: tagText('version'), groups: [] };
  const deps = /<dependencies\s*>([\s\S]*?)<\/dependencies>|<dependencies\s*\/>/i.exec(meta)?.[1] ?? '';
  const parseDeps = (body) => [...body.matchAll(/<dependency\b[^>]*>/gi)].map((m) => ({
    id: attr(m[0], 'id'), range: attr(m[0], 'version') ?? '0.0.0', exclude: (attr(m[0], 'exclude') ?? '').toLowerCase(),
  }));
  const groups = [...deps.matchAll(/<group\b([^>]*?)(?:\/>|>([\s\S]*?)<\/group>)/gi)];
  if (groups.length) for (const g of groups) out.groups.push({ framework: attr(g[1], 'targetFramework') ?? '', deps: parseDeps(g[2] ?? '') });
  else out.groups.push({ framework: '', deps: parseDeps(deps) });
  return out;
}

/** The dependencies of a nuspec for the target framework: the nearest group's (an ungrouped list applies to all). */
export function dependenciesFor(nuspec, tfm) {
  const named = nuspec.groups.filter((g) => g.framework);
  const near = nearestFramework(tfm, named.map((g) => g.framework));
  if (near != null) return named.find((g) => g.framework === near).deps;
  return nuspec.groups.find((g) => !g.framework)?.deps ?? [];
}

// ------------------------------------------------------------------ zip

/** The entries of a zip archive (a .nupkg): [{ name, read() -> Promise<Uint8Array> }]. Stored and deflated entries. */
export function readZip(bytes) {
  const dv = new DataView(bytes.buffer, bytes.byteOffset, bytes.byteLength);
  let eocd = -1;
  for (let i = bytes.length - 22; i >= Math.max(0, bytes.length - 65557); i--) if (dv.getUint32(i, true) === 0x06054b50) { eocd = i; break; }
  if (eocd < 0) throw new Error('nuget: not a zip archive');
  const count = dv.getUint16(eocd + 10, true);
  let p = dv.getUint32(eocd + 16, true);
  const entries = [];
  const dec = new TextDecoder();
  for (let n = 0; n < count; n++) {
    if (dv.getUint32(p, true) !== 0x02014b50) throw new Error('nuget: bad zip central directory');
    const method = dv.getUint16(p + 10, true), csize = dv.getUint32(p + 20, true), usize = dv.getUint32(p + 24, true);
    const nlen = dv.getUint16(p + 28, true), xlen = dv.getUint16(p + 30, true), clen = dv.getUint16(p + 32, true);
    const local = dv.getUint32(p + 42, true);
    const name = dec.decode(bytes.subarray(p + 46, p + 46 + nlen));
    p += 46 + nlen + xlen + clen;
    entries.push({
      name, size: usize,
      async read() {
        const start = local + 30 + dv.getUint16(local + 26, true) + dv.getUint16(local + 28, true);
        const data = bytes.subarray(start, start + csize);
        if (method === 0) return data.slice();
        if (method !== 8) throw new Error(`nuget: zip method ${method} in ${name}`);
        const ds = new Blob([data]).stream().pipeThrough(new DecompressionStream('deflate-raw'));
        const out = new Uint8Array(await new Response(ds).arrayBuffer());
        if (out.length !== usize) throw new Error(`nuget: ${name} inflated to ${out.length} bytes, not ${usize}`);
        return out;
      },
    });
  }
  return entries;
}

/** NuGet's content hash of a .nupkg (the lock file's contentHash): the SHA-512, in base64, of the archive with the
 * package signature (.signature.p7s) taken out as if it had never been added (NuGet's
 * SignedPackageArchiveUtility.GetPackageContentHash), or of the whole file when the package is not signed. */
export async function contentHash(bytes) {
  const sha = async (b) => toBase64(new Uint8Array(await crypto.subtle.digest('SHA-512', b)));
  const dv = new DataView(bytes.buffer, bytes.byteOffset, bytes.byteLength);
  let eocd = -1;
  for (let i = bytes.length - 22; i >= Math.max(0, bytes.length - 65557); i--) if (dv.getUint32(i, true) === 0x06054b50) { eocd = i; break; }
  if (eocd < 0) throw new Error('nuget: not a zip archive');
  const count = dv.getUint16(eocd + 10, true), cdSize = dv.getUint32(eocd + 12, true), cdOffset = dv.getUint32(eocd + 16, true);
  const recs = [];
  for (let n = 0, p = cdOffset; n < count; n++) {
    const nlen = dv.getUint16(p + 28, true), size = 46 + nlen + dv.getUint16(p + 30, true) + dv.getUint16(p + 32, true);
    recs.push({ pos: p, size, local: dv.getUint32(p + 42, true), name: new TextDecoder().decode(bytes.subarray(p + 46, p + 46 + nlen)) });
    p += size;
  }
  const sig = recs.find((r) => r.name === '.signature.p7s');
  if (!sig) return sha(bytes);
  const byLocal = [...recs].sort((a, b) => a.local - b.local);
  byLocal.forEach((r, i) => { r.total = (i + 1 < byLocal.length ? byLocal[i + 1].local : cdOffset) - r.local; });
  const parts = [bytes.subarray(0, byLocal[0].local)];
  for (const r of byLocal) if (r !== sig) parts.push(bytes.subarray(r.local, r.local + r.total));
  for (const r of recs) {
    if (r === sig) continue;
    const rec = bytes.slice(r.pos, r.pos + r.size);
    if (r.local > sig.local) new DataView(rec.buffer).setUint32(42, r.local - sig.total, true);
    parts.push(rec);
  }
  const end = bytes.slice(eocd);
  const ev = new DataView(end.buffer);
  ev.setUint16(8, dv.getUint16(eocd + 8, true) - 1, true);
  ev.setUint16(10, count - 1, true);
  ev.setUint32(12, cdSize - sig.size, true);
  ev.setUint32(16, cdOffset - sig.total, true);
  parts.push(end);
  return sha(await new Blob(parts).arrayBuffer());
}

// ------------------------------------------------------------------ the feed

const toBase64 = (u8) => { let s = ''; for (let i = 0; i < u8.length; i += 0x8000) s += String.fromCharCode(...u8.subarray(i, i + 0x8000)); return btoa(s); };

/** A NuGet V3 feed: the flat container (PackageBaseAddress/3.0.0) of its service index. */
export class Feed {
  constructor(index = NUGET_ORG, fetchFn = globalThis.fetch, log = () => {}) { this.index = index; this.fetch = fetchFn; this.log = log; this.base = null; }
  async get(url, kind) {
    for (let attempt = 0; ; attempt++) {
      try {
        const r = await this.fetch(url);
        if (r.status === 404) return null;
        if (!r.ok) throw new Error(`HTTP ${r.status}`);
        return kind === 'json' ? await r.json() : kind === 'text' ? await r.text() : new Uint8Array(await r.arrayBuffer());
      } catch (e) {
        if (attempt >= 3) throw new Error(`nuget: ${url}: ${e.message}`);
        await new Promise((res) => setTimeout(res, 500 * 2 ** attempt));
      }
    }
  }
  async flat() {
    if (this.base) return this.base;
    const idx = await this.get(this.index, 'json');
    const r = idx?.resources?.find((x) => x['@type'] === 'PackageBaseAddress/3.0.0');
    if (!r) throw new Error(`nuget: ${this.index} has no PackageBaseAddress/3.0.0`);
    return (this.base = r['@id'].endsWith('/') ? r['@id'] : r['@id'] + '/');
  }
  async versions(id) {
    const j = await this.get(`${await this.flat()}${id.toLowerCase()}/index.json`, 'json');
    if (!j) throw new Error(`nuget: no package ${id} on ${this.index}`);
    return j.versions;
  }
  async nuspec(id, version) {
    const l = id.toLowerCase(), v = normalizeVersion(version).toLowerCase();
    const t = await this.get(`${await this.flat()}${l}/${v}/${l}.nuspec`, 'text');
    if (t == null) throw new Error(`nuget: no ${id} ${version} on ${this.index}`);
    return parseNuspec(t);
  }
  async nupkg(id, version) {
    const l = id.toLowerCase(), v = normalizeVersion(version).toLowerCase();
    this.log(`  GET ${l} ${v}`);
    const b = await this.get(`${await this.flat()}${l}/${v}/${l}.${v}.nupkg`, 'bytes');
    if (b == null) throw new Error(`nuget: no ${id} ${version} on ${this.index}`);
    return b;
  }
}

// ------------------------------------------------------------------ restore

/** The lowest listed version that satisfies a range (prereleases only when the range's bound is one), or null. */
export function lowestSatisfying(versions, range) {
  const pre = (range.min?.pre.length ?? 0) > 0 || (range.max?.pre.length ?? 0) > 0;
  const ok = versions.map(parseVersion).filter((v) => (pre || !v.pre.length) && satisfies(range, v)).sort(compareVersions);
  return ok.length ? normalizeVersion(ok[0]) : null;
}

/** The ref pack's PackageOverrides.txt: Map(id lower -> version the framework provides). */
export function parseOverrides(text) {
  const m = new Map();
  for (const line of text.split(/\r?\n/)) { const [id, v] = line.split('|'); if (id && v) m.set(id.trim().toLowerCase(), v.trim()); }
  return m;
}

/**
 * Resolve the graph.
 *   refs: [{ id, version }] (the project's PackageReferences; version a range or a version)
 *   tfm: the project's target framework (net5.0 or later)
 *   opts.overrides: Map from parseOverrides (the framework's packages, pruned)
 *   opts.lock: a lock object (readLock) whose versions are taken
 *   opts.localNuspec(id, version): a package's nuspec text from the packages folder, or null (then the feed's)
 * Returns [{ id, version, direct, deps: [{ id, range }] }] sorted by id.
 */
export async function resolve(feed, refs, tfm, opts = {}) {
  const overrides = opts.overrides ?? new Map();
  const locked = opts.lock ? new Map(Object.entries(opts.lock.packages).map(([k, v]) => [k.toLowerCase(), v])) : null;
  const nuspecs = new Map(); // id@version -> nuspec
  const versionsCache = new Map();
  const pick = async (id, range) => {
    const l = id.toLowerCase();
    if (locked?.has(l)) {
      const v = locked.get(l).resolved;
      if (!satisfies(parseRange(range), v)) throw new Error(`nuget: the lock file's ${id} ${v} does not satisfy ${range}; restore without the lock file to update it`);
      return v;
    }
    const r = parseRange(range);
    if (!versionsCache.has(l)) versionsCache.set(l, await feed.versions(id));
    const v = lowestSatisfying(versionsCache.get(l), r);
    if (!v) throw new Error(`nuget: no version of ${id} satisfies ${range}`);
    return v;
  };
  const spec = async (id, version) => {
    const k = `${id.toLowerCase()}@${version.toLowerCase()}`;
    if (!nuspecs.has(k)) {
      const local = opts.localNuspec ? await opts.localNuspec(id, version) : null;
      nuspecs.set(k, local != null ? parseNuspec(local) : await feed.nuspec(id, version));
    }
    return nuspecs.get(k);
  };
  const pruned = (id, range) => {
    const o = overrides.get(id.toLowerCase());
    if (!o) return false;
    const lo = parseRange(range).min;
    return !lo || compareVersions(lo, o) <= 0;
  };
  // the direct references, fixed (nearest wins)
  const direct = new Map();
  for (const r of refs) direct.set(r.id.toLowerCase(), { id: r.id, version: await pick(r.id, r.version), direct: true });
  // the transitive ones: iterate to a fixed point, each id at the highest lower bound its chosen parents ask for
  let chosen = new Map(direct);
  for (let round = 0; ; round++) {
    if (round > 100) throw new Error('nuget: the dependency graph does not settle');
    const asked = new Map(); // id lower -> { id, best version }
    const reach = new Set(direct.keys());
    const queue = [...direct.keys()];
    const depsOf = new Map();
    while (queue.length) {
      const l = queue.shift();
      const node = chosen.get(l);
      const ns = await spec(node.id, node.version);
      const deps = dependenciesFor(ns, tfm).filter((d) => !pruned(d.id, d.range));
      depsOf.set(l, deps);
      for (const d of deps) {
        const dl = d.id.toLowerCase();
        if (direct.has(dl)) continue;
        const v = await pick(d.id, d.range);
        const a = asked.get(dl);
        if (!a || compareVersions(v, a.version) > 0) asked.set(dl, { id: d.id, version: v });
        if (!reach.has(dl)) {
          reach.add(dl);
          if (!chosen.has(dl)) chosen.set(dl, { id: d.id, version: v, direct: false });
          queue.push(dl);
        }
      }
    }
    const next = new Map(direct);
    for (const [l, a] of asked) next.set(l, { id: chosen.get(l)?.id ?? a.id, version: a.version, direct: false });
    const same = next.size === chosen.size && [...next].every(([l, n]) => chosen.get(l)?.version === n.version);
    chosen = next;
    if (same) {
      return [...chosen.entries()].sort(([a], [b]) => (a < b ? -1 : a > b ? 1 : 0))
        .map(([l, n]) => ({ ...n, deps: (depsOf.get(l) ?? []).map((d) => ({ id: d.id, range: d.range })) }));
    }
  }
}

/** A range as NuGet writes it in a lock file: "[1.2.0, )", "[1.0.0, 2.0.0)", "[1.2.0]"; `short` (a package's
 * dependencies, NuGet's legacy short form) writes a range with only an inclusive lower bound as "1.2.0". */
export function formatRange(text, short = false) {
  const r = parseRange(text);
  if (short && r.min && r.minInclusive && !r.max) return normalizeVersion(r.min);
  if (r.min && r.max && r.minInclusive && r.maxInclusive && compareVersions(r.min, r.max) === 0) return `[${normalizeVersion(r.min)}]`;
  return `${r.minInclusive ? '[' : '('}${r.min ? normalizeVersion(r.min) : ''}, ${r.max ? normalizeVersion(r.max) : ''}${r.maxInclusive ? ']' : ')'}`;
}

/** The lock file's object (packages.lock.json, version 1, one target framework, as NuGet writes it: direct references
 * first, then the transitive ones, each sorted by id). */
export function makeLock(tfm, graph) {
  const packages = {};
  const byId = (a, b) => (a.id.toLowerCase() < b.id.toLowerCase() ? -1 : a.id.toLowerCase() > b.id.toLowerCase() ? 1 : 0);
  for (const p of [...graph.filter((g) => g.direct).sort(byId), ...graph.filter((g) => !g.direct).sort(byId)]) {
    const e = { type: p.direct ? 'Direct' : 'Transitive' };
    if (p.direct) e.requested = formatRange(p.requested ?? p.version);
    e.resolved = normalizeVersion(p.version);
    e.contentHash = p.contentHash;
    if (p.deps.length) e.dependencies = Object.fromEntries(p.deps.map((d) => [d.id, formatRange(d.range, true)]));
    packages[p.id] = e;
  }
  return { version: 1, dependencies: { [tfm]: packages } };
}

export function readLock(json, tfm) {
  const j = typeof json === 'string' ? JSON.parse(json) : json;
  if (j.version !== 1 || !j.dependencies?.[tfm]) return null;
  return { packages: j.dependencies[tfm] };
}

/**
 * Download and extract the packages of a graph into the global-packages layout, verifying each against the lock.
 *   io: { exists(path), readFile(path) -> Uint8Array, writeFile(path, Uint8Array), mkdir(path) } (paths with '/')
 *   root: the packages folder
 * Sets each package's contentHash (contentHash above) and dir. Already extracted packages are kept (the marker
 * .il2native.contenthash: not NuGet's own .nupkg.sha512, since only the parts a build reads are extracted).
 */
export async function extract(feed, graph, io, root, lock = null) {
  for (const p of graph) {
    const l = p.id.toLowerCase(), v = normalizeVersion(p.version).toLowerCase();
    const dir = `${root}/${l}/${v}`;
    const marker = `${dir}/.il2native.contenthash`;
    p.dir = dir;
    let hash;
    if (await io.exists(marker)) hash = new TextDecoder().decode(await io.readFile(marker)).trim();
    else {
      const bytes = await feed.nupkg(p.id, p.version);
      hash = await contentHash(bytes);
      const want = lock?.packages[p.id]?.contentHash ?? Object.entries(lock?.packages ?? {}).find(([k]) => k.toLowerCase() === l)?.[1].contentHash;
      if (want && want !== hash) throw new Error(`nuget: ${p.id} ${p.version}: the download's hash ${hash} is not the lock file's ${want}`);
      for (const e of readZip(bytes)) {
        if (e.name.endsWith('/')) continue;
        // (what a build reads: the nuspec, the assemblies of lib/ and ref/, the browser-wasm runtime assets, the build's
        // own data such as a ref pack's PackageOverrides.txt and FrameworkList.xml, and build/<id>.props, which names a source
        // generator's compiler-visible properties)
        const n = e.name;
        const lower = n.toLowerCase();
        if (!(lower.endsWith('.nuspec') && !n.includes('/')) && !/^(lib|ref|data|runtimes\/browser-wasm)\//.test(lower) && !/^build\/[^/]+\.props$/.test(lower)) continue;
        if (n.includes('..') || n.startsWith('/')) throw new Error(`nuget: ${p.id}: bad entry name ${n}`);
        const target = `${dir}/${lower.endsWith('.nuspec') ? `${l}.nuspec` : decodeURIComponent(n)}`;
        await io.mkdir(target.slice(0, target.lastIndexOf('/')));
        await io.writeFile(target, await e.read());
      }
      await io.writeFile(marker, new TextEncoder().encode(hash));
    }
    const want = lock?.packages[p.id]?.contentHash;
    if (want && want !== hash) throw new Error(`nuget: ${p.id} ${p.version}: the packages folder's hash ${hash} is not the lock file's ${want}`);
    p.contentHash = hash;
  }
  return graph;
}

/** A package's assemblies for a framework from a listing of its files (paths relative to the package directory):
 * { compile: [...], runtime: [...] } (compile: ref/<tfm> when the package has ref/, else lib/<tfm>; runtime: lib/<tfm>,
 * with runtimes/browser-wasm/lib/<tfm> in its place when present). A `_._` placeholder means none. */
export function assetsFor(files, tfm) {
  const pick = (prefix) => {
    const byTfm = new Map();
    for (const f of files) {
      if (!f.toLowerCase().startsWith(prefix)) continue;
      const rest = f.slice(prefix.length).split('/');
      if (rest.length !== 2) continue;
      if (!byTfm.has(rest[0])) byTfm.set(rest[0], []);
      byTfm.get(rest[0]).push(f);
    }
    const near = nearestFramework(tfm, [...byTfm.keys()]);
    if (near == null) return null;
    return byTfm.get(near).filter((f) => f.toLowerCase().endsWith('.dll')).sort();
  };
  const lib = pick('lib/') ?? [];
  const rt = pick('runtimes/browser-wasm/lib/');
  const ref = pick('ref/');
  return { compile: ref ?? lib, runtime: rt ?? lib };
}

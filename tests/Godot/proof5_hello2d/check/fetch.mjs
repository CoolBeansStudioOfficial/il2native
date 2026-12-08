// Proof 5, the stock engine (node tools/proof5.mjs fetch [--dir <dir>]): stock Godot 4.7.2 .NET from Godot's official
// GitHub release (github.com/godotengine/godot, release 4.7.2-stable), unmodified:
//   - the .NET editor for this machine (Linux x86_64 or Windows x86_64), checked against the release's SHA512-SUMS.txt
//     and unpacked into <dir> (default: the cache, godot-4.7.2/editor);
//   - the web export template without threads (templates/web_nothreads_release.zip of
//     Godot_v4.7.2-stable_export_templates.tpz, the archive whose web templates the .NET editor's export uses: the .NET
//     templates archive has none), taken out of the archive by HTTP range requests (the archive is 1.2 GB) and checked
//     against the archive's CRC-32, installed where the editor looks for its templates;
//   - the engine's API description (extension_api.json, the editor's --dump-extension-api), which the oracle's logger
//     and the bridge read.
// Prints the editor's path; the other steps find it through IL2NATIVE_GODOT_EDITOR (export it) or the cache.
import { createHash } from 'node:crypto';
import { chmodSync, existsSync, mkdirSync, readdirSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { crc32, inflateRawSync } from 'node:zlib';
import { dirname } from 'node:path';
import { cache, version, api, run } from './common.mjs';
import { templates } from './web.mjs';

const release = `https://github.com/godotengine/godot/releases/download/${version}-stable`;
export const editorDir = join(cache, 'godot-' + version, 'editor');
const editorZip = process.platform === 'win32' ? `Godot_v${version}-stable_mono_win64.zip` : `Godot_v${version}-stable_mono_linux_x86_64.zip`;

async function get(url, range) {
  for (let attempt = 1; ; attempt++) {
    try {
      const r = await fetch(url, range ? { headers: { Range: `bytes=${range[0]}-${range[1]}` } } : {});
      if (!r.ok) throw new Error(`${url}: HTTP ${r.status}`);
      const b = Buffer.from(await r.arrayBuffer());
      if (range && b.length !== range[1] - range[0] + 1) throw new Error(`${url}: a range of ${b.length} bytes, not ${range[1] - range[0] + 1}`);
      return { bytes: b, size: Number(r.headers.get('content-range')?.split('/')[1] ?? b.length) };
    } catch (e) {
      if (attempt >= 4) throw e;
      console.log(`fetch: ${e.message}; again in ${2 ** attempt} s`);
      await new Promise((ok) => setTimeout(ok, 2000 * 2 ** (attempt - 1)));
    }
  }
}

/** The editor executable under dir, if it is there. */
export function findEditor(dir = editorDir) {
  if (!existsSync(dir)) return null;
  const walk = (d) => readdirSync(d, { withFileTypes: true }).flatMap((e) => e.isDirectory() ? walk(join(d, e.name)) : [join(d, e.name)]);
  return walk(dir).find((f) => process.platform === 'win32' ? /_console\.exe$/.test(f) : new RegExp(`Godot_v${version}-stable_mono_linux\\.x86_64$`).test(f)) ?? null;
}

/** One member of a zip archive on a server, by range requests: its bytes, checked against the archive's CRC-32. */
async function zipMember(url, member) {
  const head = await get(url, [0, 0]);
  const size = head.size;
  const tailLen = Math.min(size, 65536 + 22);
  const tail = (await get(url, [size - tailLen, size - 1])).bytes;
  let end = tail.length - 22;
  while (end >= 0 && tail.readUInt32LE(end) !== 0x06054b50) end--;
  if (end < 0) throw new Error(`${url}: not a zip archive`);
  let cdSize = tail.readUInt32LE(end + 12), cdAt = tail.readUInt32LE(end + 16), count = tail.readUInt16LE(end + 10);
  // (zip64: the archive is over 4 GB or has many entries; this one is not, but its directory may be zip64 all the same)
  if (cdAt === 0xffffffff) {
    const loc = tail.readUInt32LE(end - 20) === 0x07064b50 ? Number(tail.readBigUInt64LE(end - 20 + 8)) : -1;
    const rec = (await get(url, [loc, loc + 55])).bytes;
    count = Number(rec.readBigUInt64LE(32)); cdSize = Number(rec.readBigUInt64LE(40)); cdAt = Number(rec.readBigUInt64LE(48));
  }
  const cd = (await get(url, [cdAt, cdAt + cdSize - 1])).bytes;
  for (let at = 0, n = 0; n < count; n++) {
    const method = cd.readUInt16LE(at + 10), crc = cd.readUInt32LE(at + 16);
    let csize = cd.readUInt32LE(at + 20), usize = cd.readUInt32LE(at + 24);
    const nameLen = cd.readUInt16LE(at + 28), extra = cd.readUInt16LE(at + 30), comment = cd.readUInt16LE(at + 32);
    let local = cd.readUInt32LE(at + 42);
    const name = cd.subarray(at + 46, at + 46 + nameLen).toString('utf8');
    if (name === member) {
      // (zip64 sizes and offset in the extra field, in this order, for the fields that are 0xffffffff)
      for (let e = at + 46 + nameLen; e < at + 46 + nameLen + extra;) {
        const id = cd.readUInt16LE(e), len = cd.readUInt16LE(e + 2);
        if (id === 1) { let p = e + 4; if (usize === 0xffffffff) { usize = Number(cd.readBigUInt64LE(p)); p += 8; } if (csize === 0xffffffff) { csize = Number(cd.readBigUInt64LE(p)); p += 8; } if (local === 0xffffffff) local = Number(cd.readBigUInt64LE(p)); }
        e += 4 + len;
      }
      const lh = (await get(url, [local, local + 29])).bytes;
      const data = local + 30 + lh.readUInt16LE(26) + lh.readUInt16LE(28);
      const raw = (await get(url, [data, data + csize - 1])).bytes;
      const bytes = method === 0 ? raw : inflateRawSync(raw);
      if (bytes.length !== usize || crc32(bytes) >>> 0 !== crc) throw new Error(`${member} of ${url}: the CRC-32 or the size does not match the archive's`);
      return bytes;
    }
    at += 46 + nameLen + extra + comment;
  }
  throw new Error(`${url} has no ${member}`);
}

export async function fetchGodot(args) {
  const di = args.indexOf('--dir');
  const dir = di >= 0 ? args[di + 1] : editorDir;
  let editor = findEditor(dir);
  if (!editor) {
    const sums = (await get(`${release}/SHA512-SUMS.txt`)).bytes.toString('utf8');
    const want = sums.split('\n').map((l) => l.trim().split(/\s+/)).find((p) => p[1] === editorZip)?.[0];
    if (!want) throw new Error(`SHA512-SUMS.txt of ${version}-stable has no ${editorZip}`);
    console.log(`fetch: ${release}/${editorZip}`);
    const zip = (await get(`${release}/${editorZip}`)).bytes;
    const have = createHash('sha512').update(zip).digest('hex');
    if (have !== want) throw new Error(`${editorZip}: SHA-512 ${have}, the release says ${want}`);
    mkdirSync(dir, { recursive: true });
    const file = join(dir, editorZip);
    writeFileSync(file, zip);
    if (run(process.platform === 'win32' ? 'tar' : 'unzip', process.platform === 'win32' ? ['-xf', file, '-C', dir] : ['-q', '-o', file, '-d', dir]) !== 0) throw new Error('unzip failed');
    editor = findEditor(dir);
    if (!editor) throw new Error(`no editor executable in ${editorZip}`);
    if (process.platform !== 'win32') chmodSync(editor, 0o755);
    console.log(`fetch: the editor's SHA-512 matches the release's; unpacked in ${dir}`);
  }
  const target = join(templates(), 'web_nothreads_release.zip');
  if (!existsSync(target)) {
    const tpz = `${release}/Godot_v${version}-stable_export_templates.tpz`;
    console.log(`fetch: templates/web_nothreads_release.zip out of ${tpz} (range requests)`);
    const bytes = await zipMember(tpz, 'templates/web_nothreads_release.zip');
    mkdirSync(templates(), { recursive: true });
    writeFileSync(target, bytes);
    console.log(`fetch: ${target}: ${bytes.length.toLocaleString('en-US')} bytes, the archive's CRC-32`);
  }
  if (!existsSync(api)) {
    mkdirSync(dirname(api), { recursive: true });
    if (run(editor, ['--headless', '--dump-extension-api'], { cwd: dirname(api) }) !== 0 || !existsSync(api)) throw new Error('the editor did not write extension_api.json');
    console.log(`fetch: ${api}`);
  }
  console.log(`fetch: the stock editor: ${editor}\nfetch: export IL2NATIVE_GODOT_EDITOR=${editor}`);
  return 0;
}

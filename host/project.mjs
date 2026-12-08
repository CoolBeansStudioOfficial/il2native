// A .NET project as the self-hosted toolchain builds it (SPEC 14): the part of MSBuild and the
// .NET SDK a plain C# project needs, without MSBuild. It reads the .csproj, restores its packages (host/nuget.mjs),
// writes the files the SDK generates (global usings, assembly attributes, the runtime config), and gives the C#
// compiler's command line (tools/selfhost-il/Csc) and the output folder il2native compiles. Host-agnostic: the host
// gives it files and fetch (`io`, as host/nuget.mjs takes it, plus list(dir) -> relative file paths).
//
// Read from the .csproj (Sdk="Microsoft.NET.Sdk"): OutputType, TargetFramework (net5.0 or later), AssemblyName,
// RootNamespace, Nullable, ImplicitUsings, LangVersion, AllowUnsafeBlocks, DefineConstants, NoWarn (CS codes), InvariantGlobalization,
// Version, Company, Product, Title, Configuration; PackageReference (Include, Version as an attribute or element),
// Using (Include, Alias, Static), Compile Remove. Sources are **/*.cs outside bin/ and obj/, as the SDK globs them.
// Godot.NET.Sdk/<version> is read as Microsoft.NET.Sdk plus what it adds: its implicit GodotSharp and Godot.SourceGenerators
// packages, GodotProjectDir (the project's directory), and its define constants (GODOT, the target platform's, default web, and
// the version's). A condition of the form '$(Name)' == 'value' (or !=) is evaluated over the global properties (opts.properties,
// MSBuild's -p:) and the project's own. Source generators run only where the C# compiler has them linked in
// (tools/selfhost-il/Csc: Godot.SourceGenerators), with the properties their package's build props make compiler-visible.
// Not read: Directory.Build.props/targets, imports, other conditions, ProjectReference, other SDKs (Web, Razor), MSBuild
// tasks and targets in packages, other analyzers and source generators.
import { Feed, resolve, extract, makeLock, readLock, parseOverrides, assetsFor, normalizeVersion } from './nuget.mjs';

/** The project's properties and items from the .csproj's text. */
export function parseProject(xml, fileName, globals = {}) {
  xml = xml.replace(/<!--[\s\S]*?-->/g, '');
  const sdkAttr = /<Project\b[^>]*\bSdk\s*=\s*"([^"]+)"/i.exec(xml)?.[1];
  const godot = /^Godot\.NET\.Sdk\/(\d+\.\d+\.\d+)$/.exec(sdkAttr ?? '');
  if (sdkAttr !== 'Microsoft.NET.Sdk' && !godot) throw new Error(`project: ${fileName}: only Sdk="Microsoft.NET.Sdk" and Godot.NET.Sdk projects are read (this one is ${sdkAttr ?? 'not an SDK project'})`);
  const props = {};
  // (a condition: '$(Name)' == 'value' or !=, over the global properties and the project's own so far; any other is refused)
  const holds = (attrs, what) => {
    const c = /\bCondition\s*=\s*"([^"]*)"/i.exec(attrs)?.[1];
    if (c == null) return true;
    const m = /^\s*'\$\((\w+)\)'\s*(==|!=)\s*'([^']*)'\s*$/.exec(c);
    if (!m) throw new Error(`project: ${fileName}: the condition of ${what} is not read: ${c}`);
    const v = (globals[m[1]] ?? props[m[1]] ?? '').toLowerCase(), want = m[3].toLowerCase();
    return m[2] === '==' ? v === want : v !== want;
  };
  for (const g of xml.matchAll(/<PropertyGroup\b([^>]*)>([\s\S]*?)<\/PropertyGroup>/gi)) {
    if (!holds(g[1], 'a PropertyGroup')) continue;
    for (const p of g[2].matchAll(/<(\w+)\b([^>]*)>([^<]*)<\/\1>/g)) {
      if (!holds(p[2], p[1])) continue;
      props[p[1]] = p[3].trim();
    }
  }
  for (const [k, v] of Object.entries(globals)) props[k] = v;
  if (props.TargetFrameworks) throw new Error(`project: ${fileName}: one TargetFramework, not TargetFrameworks`);
  const attr = (tag, name) => new RegExp(`\\s${name}\\s*=\\s*"([^"]*)"`, 'i').exec(tag)?.[1] ?? null;
  const items = (name) => [...xml.matchAll(new RegExp(`<${name}\\b([^>]*?)(?:/>|>([\\s\\S]*?)</${name}>)`, 'g'))].filter((m) => holds(m[1], name)).map((m) => {
    const o = {};
    for (const a of ['Include', 'Remove', 'Version', 'Alias', 'Static', 'Update']) { const v = attr(m[1], a); if (v != null) o[a] = v; }
    for (const c of (m[2] ?? '').matchAll(/<(\w+)>([^<]*)<\/\1>/g)) o[c[1]] = c[2].trim();
    return o;
  });
  if (/<ItemGroup\b[^>]*\bCondition/i.test(xml)) throw new Error(`project: ${fileName}: an ItemGroup's condition is not read`);
  const bad = /<(ProjectReference|Reference|Import|Target)\b/.exec(xml);
  if (bad) throw new Error(`project: ${fileName}: ${bad[1]} is not read`);
  return {
    props,
    sdk: godot ? { name: 'Godot.NET.Sdk', version: godot[1] } : { name: 'Microsoft.NET.Sdk' },
    packages: items('PackageReference').map((p) => {
      if (!p.Include || !p.Version) throw new Error(`project: ${fileName}: a PackageReference needs Include and Version`);
      return { id: p.Include, version: p.Version };
    }),
    usings: items('Using'),
    compileRemove: items('Compile').filter((c) => c.Remove).map((c) => c.Remove),
  };
}

// (what the SDK defines for each target framework: Microsoft.NET.Sdk's BeforeCommon.targets and the TFM's default C#)
const LANG_FOR = { 5: '9.0', 6: '10.0', 7: '11.0', 8: '12.0', 9: '13.0', 10: '14.0', 11: '15.0' };
export function frameworkDefines(tfm) {
  const m = /^net(\d+)\.(\d+)$/.exec(tfm);
  if (!m || +m[1] < 5) throw new Error(`project: target framework ${tfm}: net5.0 or later`);
  const major = +m[1], d = ['NET', `NET${major}_0`, 'NETCOREAPP'];
  for (let v = 5; v <= major; v++) d.push(`NET${v}_0_OR_GREATER`);
  for (const v of ['1_0', '1_1', '2_0', '2_1', '2_2', '3_0', '3_1']) d.push(`NETCOREAPP${v}_OR_GREATER`);
  return d;
}

const IMPLICIT_USINGS = ['System', 'System.Collections.Generic', 'System.IO', 'System.Linq', 'System.Net.Http', 'System.Net.Http.Json', 'System.Threading', 'System.Threading.Tasks'];
const HEADER = `//------------------------------------------------------------------------------
// <auto-generated>
//     This code was generated by a tool.
//
//     Changes to this file may cause incorrect behavior and will be lost if
//     the code is regenerated.
// </auto-generated>
//------------------------------------------------------------------------------
`;
const csString = (s) => '"' + s.replace(/\\/g, '\\\\').replace(/"/g, '\\"') + '"';

/** The files the SDK generates into obj/ (the same text as the SDK 11 writes): { name: text }. */
export function generatedSources(project, name, tfm, configuration) {
  const p = project.props, out = {};
  const enabled = (v) => v === 'enable' || v === 'true';
  const usings = [];
  if (enabled(p.ImplicitUsings)) for (const u of IMPLICIT_USINGS) usings.push({ Include: u });
  for (const u of project.usings) {
    if (u.Remove) { for (let i = usings.length - 1; i >= 0; i--) if (usings[i].Include === u.Remove) usings.splice(i, 1); }
    else if (u.Include && !usings.some((x) => x.Include === u.Include && x.Alias === u.Alias && x.Static === u.Static)) usings.push(u);
  }
  if (usings.length) {
    const line = (u) => `global using ${u.Static === 'true' ? 'static ' : ''}${u.Alias ? u.Alias + ' = ' : ''}${u.Include};`;
    out[`${name}.GlobalUsings.g.cs`] = '// <auto-generated/>\n' + usings.map(line).join('\n') + '\n';
  }
  const ver = /^net(\d+\.\d+)$/.exec(tfm)[1];
  out[`.NETCoreApp,Version=v${ver}.AssemblyAttributes.cs`] = `// <autogenerated />\nusing System;\nusing System.Reflection;\n[assembly: global::System.Runtime.Versioning.TargetFrameworkAttribute(".NETCoreApp,Version=v${ver}", FrameworkDisplayName = ".NET ${ver}")]\n`;
  const version = p.Version ?? '1.0.0';
  const numeric = version.split('-')[0].split('+')[0];
  const four = (numeric.split('.').concat(['0', '0', '0', '0'])).slice(0, 4).join('.');
  const attrs = [
    ['AssemblyCompanyAttribute', p.Company ?? name],
    ['AssemblyConfigurationAttribute', configuration],
    ['AssemblyFileVersionAttribute', p.FileVersion ?? four],
    ['AssemblyInformationalVersionAttribute', p.InformationalVersion ?? version],
    ['AssemblyProductAttribute', p.Product ?? name],
    ['AssemblyTitleAttribute', p.Title ?? name],
    ['AssemblyVersionAttribute', p.AssemblyVersion ?? four],
  ];
  out[`${name}.AssemblyInfo.cs`] = HEADER + '\nusing System;\nusing System.Reflection;\n\n'
    + attrs.map(([a, v]) => `[assembly: System.Reflection.${a}(${csString(v)})]\n`).join('') + '\n// Generated by the MSBuild WriteCodeFragment class.\n\n';
  return out;
}

/** The runtime config the SDK writes next to the program (il2native reads its feature switches). */
export function runtimeConfig(project, tfm, frameworkVersion) {
  const p = project.props, cfg = {};
  if (p.InvariantGlobalization === 'true') { cfg['System.Globalization.Invariant'] = true; cfg['System.Globalization.PredefinedCulturesOnly'] = true; }
  cfg['System.Reflection.Metadata.MetadataUpdater.IsSupported'] = false;
  cfg['System.Runtime.Serialization.EnableUnsafeBinaryFormatterSerialization'] = false;
  return JSON.stringify({ runtimeOptions: { tfm, framework: { name: 'Microsoft.NETCore.App', version: frameworkVersion }, configProperties: cfg } }, null, 2) + '\n';
}

/** The source generators tools/selfhost-il/Csc has linked in (a module loads no analyzer assembly at run time). */
export const LINKED_GENERATORS = ['Godot.SourceGenerators'];

/** Godot.NET.Sdk's define constants (its Sdk.props and SdkPackageVersions.props): GODOT, the platform's, the version's. */
export function godotDefines(version, platform) {
  const platforms = { windows: 'GODOT_WINDOWS;GODOT_PC', linuxbsd: 'GODOT_LINUXBSD;GODOT_PC', macos: 'GODOT_OSX;GODOT_MACOS;GODOT_PC',
    android: 'GODOT_ANDROID;GODOT_MOBILE', ios: 'GODOT_IPHONE;GODOT_IOS;GODOT_MOBILE', web: 'GODOT_JAVASCRIPT;GODOT_HTML5;GODOT_WASM;GODOT_WEB' };
  const [ma, mi, pa] = version.split('.').map(Number);
  const d = ['GODOT', ...(platforms[platform] ?? '').split(';').filter(Boolean), `GODOT${ma}`, `GODOT${ma}_${mi}`, `GODOT${ma}_${mi}_${pa}`, `GODOT${ma}_OR_GREATER`];
  for (let i = 0; i <= mi; i++) d.push(`GODOT${ma}_${i}_OR_GREATER`);
  for (let i = 0; i <= pa; i++) d.push(`GODOT${ma}_${mi}_${i}_OR_GREATER`);
  return d;
}

// (MSBuild's: ** is any number of folders, * and ? stay within one name; a trailing ** is everything below)
const globToRegex = (g) => new RegExp('^' + g.replace(/\\/g, '/').replace(/[.+^${}()|[\]]/g, '\\$&').replace(/\*\*\//g, '\u0001').replace(/\*\*$/, '\u0002')
  .replace(/\*/g, '[^/]*').replace(/\?/g, '[^/]').replace(/\u0001/g, '(?:.*/)?').replace(/\u0002/g, '.*') + '$');

/**
 * Restore a project and lay out its build: returns the plan
 *   { name, tfm, outputKind, sources: [abs paths], references: [abs paths or dirs], cscArgs(outDll): [...], binDir,
 *     dll, runtimeFiles: [{ from, to }], packages: graph }
 * opts: { io, fetch, feed (service index URL), packagesRoot, configuration, refPackVersion, frameworkVersion, log,
 *         useLock (default true), writeLock (default true) }
 */
export async function planBuild(projectFile, opts) {
  const io = opts.io, log = opts.log ?? (() => {});
  const dir = projectFile.slice(0, projectFile.lastIndexOf('/'));
  const fileName = projectFile.slice(dir.length + 1);
  const project = parseProject(new TextDecoder().decode(await io.readFile(projectFile)), fileName, opts.properties ?? {});
  const p = project.props;
  // Godot.NET.Sdk: its implicit packages, the project's directory, and the platform the build is for (web, by default)
  if (project.sdk.name === 'Godot.NET.Sdk') {
    const v = project.sdk.version;
    for (const id of ['Godot.SourceGenerators', 'GodotSharp'])
      if (!project.packages.some((x) => x.id.toLowerCase() === id.toLowerCase())) project.packages.push({ id, version: v });
    p.GodotProjectDir ??= dir + '/';
    p.GodotProjectDirBase64 ??= btoa(String.fromCharCode(...new TextEncoder().encode(p.GodotProjectDir)));
    p.GodotTargetPlatform ??= 'web';
  }
  const tfm = p.TargetFramework;
  if (!tfm) throw new Error(`project: ${fileName}: no TargetFramework`);
  const name = p.AssemblyName ?? fileName.replace(/\.csproj$/i, '');
  const configuration = opts.configuration ?? p.Configuration ?? 'Release';
  const major = /^net(\d+)\./.exec(tfm)?.[1];
  const refPackVersion = opts.refPackVersion ?? `${major}.0.0`;
  const feed = new Feed(opts.feed, opts.fetch, log);
  const root = opts.packagesRoot;

  // restore: the framework's reference pack (a package like any other: no .NET install), then the project's packages
  log(`restore: Microsoft.NETCore.App.Ref ${refPackVersion}`);
  const refPack = (await extract(feed, [{ id: 'Microsoft.NETCore.App.Ref', version: refPackVersion, deps: [] }], io, root))[0];
  const overridesPath = `${refPack.dir}/data/PackageOverrides.txt`;
  const overrides = (await io.exists(overridesPath)) ? parseOverrides(new TextDecoder().decode(await io.readFile(overridesPath))) : new Map();
  const lockPath = `${dir}/packages.lock.json`;
  const lock = opts.useLock !== false && (await io.exists(lockPath)) ? readLock(new TextDecoder().decode(await io.readFile(lockPath)), tfm) : null;
  log(`restore: ${project.packages.map((x) => `${x.id} ${x.version}`).join(', ') || 'no packages'}${lock ? ' (lock file)' : ''}`);
  const localNuspec = async (id, version) => {
    const l = id.toLowerCase(), v = normalizeVersion(version).toLowerCase(), f = `${root}/${l}/${v}/${l}.nuspec`;
    return (await io.exists(`${root}/${l}/${v}/.il2native.contenthash`)) ? new TextDecoder().decode(await io.readFile(f)) : null;
  };
  const graph = await resolve(feed, project.packages, tfm, { overrides, lock, localNuspec });
  for (const g of graph) if (g.direct) g.requested = project.packages.find((x) => x.id.toLowerCase() === g.id.toLowerCase()).version;
  await extract(feed, graph, io, root, lock);
  for (const g of graph) log(`  ${g.direct ? 'direct    ' : 'transitive'} ${g.id} ${g.version}`);
  if (opts.writeLock !== false) {
    const text = JSON.stringify(makeLock(tfm, graph), null, 2); // (as NuGet writes it: no newline at the end)
    const old = (await io.exists(lockPath)) ? new TextDecoder().decode(await io.readFile(lockPath)) : null;
    if (old !== text) await io.writeFile(lockPath, new TextEncoder().encode(text));
  }

  // the references: the ref pack's assemblies, then each package's compile assets
  const refDir = `${refPack.dir}/ref/${tfm}`;
  if (!(await io.exists(refDir))) throw new Error(`project: Microsoft.NETCore.App.Ref ${refPackVersion} has no ref/${tfm}`);
  const references = [refDir];
  const runtimeFiles = [];
  for (const g of graph) {
    const a = assetsFor(await io.list(g.dir), tfm);
    for (const f of a.compile) references.push(`${g.dir}/${f}`);
    for (const f of a.runtime) runtimeFiles.push({ from: `${g.dir}/${f}`, name: f.slice(f.lastIndexOf('/') + 1) });
  }

  // the sources: **/*.cs outside bin/, obj/ and dot folders, less Compile Remove, in ordinal order; then the generated files
  const obj = `${dir}/obj/${configuration}/${tfm}`;
  const removes = project.compileRemove.flatMap((r) => r.split(';')).map(globToRegex);
  // (the SDK's DefaultItemExcludes: bin/, obj/ and every folder whose name starts with a dot, such as Godot's .godot/)
  const own = (await io.list(dir)).filter((f) => f.endsWith('.cs') && !/^(bin|obj)\//i.test(f) && !/(^|\/)\.[^/]*\//.test(f) && !removes.some((r) => r.test(f)))
    .sort((a, b) => (a < b ? -1 : a > b ? 1 : 0)).map((f) => `${dir}/${f}`);
  await io.mkdir(obj);
  const generated = [];
  for (const [n, text] of Object.entries(generatedSources(project, name, tfm, configuration))) {
    const f = `${obj}/${n}`;
    const bytes = new TextEncoder().encode(text);
    const old = (await io.exists(f)) ? await io.readFile(f) : null;
    if (!old || old.length !== bytes.length || old.some((b, i) => b !== bytes[i])) await io.writeFile(f, bytes);
    generated.push(f);
  }
  const outputKind = (p.OutputType ?? 'Library').toLowerCase() === 'exe' ? 'exe' : 'library';
  const defines = ['TRACE', configuration.toUpperCase(), ...frameworkDefines(tfm), ...(p.DefineConstants ?? '').split(';').map((x) => x.trim()).filter(Boolean)];
  if (project.sdk.name === 'Godot.NET.Sdk') defines.push(...godotDefines(project.sdk.version, p.GodotTargetPlatform));
  // the source generators the C# compiler has linked in, from the packages that ship them, with their compiler-visible properties
  const generatorArgs = [];
  for (const g of graph) {
    if (!LINKED_GENERATORS.includes(g.id)) continue;
    generatorArgs.push(`-generators:${g.id}`);
    const props = `${g.dir}/build/${g.id}.props`;
    const visible = (await io.exists(props)) ? [...new TextDecoder().decode(await io.readFile(props)).matchAll(/<CompilerVisibleProperty\s+Include="([^"]+)"/g)].map((m) => m[1]) : [];
    for (const name of visible) generatorArgs.push(`-property:${name}=${p[name] ?? ''}`);
  }
  const nullable = p.Nullable ?? 'disable';
  let langversion = p.LangVersion ?? LANG_FOR[major] ?? 'latest';
  const binDir = `${dir}/bin/${configuration}/${tfm}`;
  const dll = `${binDir}/${name}.dll`;
  const sources = [...own, ...generated];
  const cscArgs = (outDll) => [...sources, '-r', ...references.flatMap((r, i) => (i ? ['-r', r] : [r])), '-out', outDll,
    '-target', outputKind, `-define:${defines.join(';')}`, `-nullable:${nullable}`, `-langversion:${langversion}`,
    p.AllowUnsafeBlocks === 'true' ? '-unsafe+' : '-unsafe-', ...generatorArgs, `-nowarn:${['1701', '1702', ...(p.NoWarn ?? '').split(/[;,]/).map((x) => x.trim().replace(/^CS/i, '')).filter((x) => /^\d+$/.test(x))].join(';')}`,
    '-pathmap', `${dir}/=/_/`];
  return {
    name, tfm, configuration, outputKind, dir, obj, binDir, dll, sources, references, runtimeFiles, packages: graph, cscArgs,
    // (il2native's own project properties: Il2NativeKeepMetadata, as the CLI reads it from a project)
    il2nativeArgs: (p.Il2NativeKeepMetadata ?? '').split(';').map((x) => x.trim()).filter(Boolean).flatMap((x) => ['--keep-metadata', x]),
    runtimeConfig: runtimeConfig(project, tfm, opts.frameworkVersion ?? refPackVersion),
  };
}

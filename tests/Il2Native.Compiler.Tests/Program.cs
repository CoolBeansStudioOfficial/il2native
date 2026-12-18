using System.Diagnostics;
using System.Buffers.Binary;
using System.Reflection;
using Il2Native.Compiler;
using Il2Native.Compiler.Tests.ScalarBaseline;

static byte[] Compile()
{
    using var input = File.OpenRead(typeof(Fixture).Assembly.Location);
    return BaselineCompilation.CompileWasm(input);
}

if (args is ["--import-baseline" or "--wasm-baseline", var report])
{
    ImportBaseline.Run(report, args[0] == "--wasm-baseline");
    return;
}
if (args is ["--compaction-vectors", var outputPath])
{
    CompactionChecks.Run(outputPath);
    return;
}
if (args is ["--pe-vectors", var peOutput])
{
    PeHeaderChecks.Run(peOutput);
    return;
}
if (args is ["--resident-determinism", var manifestPath])
{
    ResidentWasmChecks.WriteDeterminismManifest(manifestPath);
    return;
}

RunResidentChecks();
// The independent scalar reference stays covered without counting it as resident.
FreezeChecks.Run();
if (args is ["--resident-only"]) return;

static void RunResidentChecks()
{
    PeHeaderChecks.Run(null);
    ResidentWasmChecks.CheckEncoderInputs();
    ResidentWasmChecks.Run();
    EntryExecutionChecks.Run();
    ClosureChecks.Run();
    CompactionChecks.Run(null);
}

Console.WriteLine("Legacy BaselineCompilation.CompileWasm comparisons (excluded from resident coverage)");
var bytes = Compile();
using var contractInput = File.OpenRead(typeof(Fixture).Assembly.Location);
var requiredBytes = BaselineCompilation.CompileWasm(new WasmTarget(Exceptions: FeaturePolicy.Required), contractInput);
// Verify the optimized fixture still contains a real switch and reject malformed tables.
var dispatch = typeof(Fixture).GetMethod("Dispatch", BindingFlags.Static | BindingFlags.NonPublic)!;
var il = dispatch.GetMethodBody()!.GetILAsByteArray()!;
int selector = il.AsSpan().IndexOf((ReadOnlySpan<byte>)[0x02, 0x45]);
if (selector < 0) throw new Exception("Expected ldarg.0 followed by switch");
var image = File.ReadAllBytes(typeof(Fixture).Assembly.Location);
int bodyOffset = image.AsSpan().IndexOf(il);
if (bodyOffset < 0 || image.AsSpan().LastIndexOf(il) != bodyOffset)
    throw new Exception("Expected unique dispatch body");
int caseCount = BinaryPrimitives.ReadInt32LittleEndian(il.AsSpan(selector + 2));
foreach (var (offset, replacement, diagnostic) in new[]
{
    (2, -1, "Truncated switch table"),
    (6, int.MaxValue, "Invalid switch target"),
    (6, -caseCount * 4, "Invalid branch target")
})
{
    var invalid = (byte[])image.Clone();
    BinaryPrimitives.WriteInt32LittleEndian(invalid.AsSpan(bodyOffset + selector + offset), replacement);
    try
    {
        BaselineCompilation.CompileWasm(new MemoryStream(invalid));
        throw new Exception("Malformed switch accepted");
    }
    catch (BadImageFormatException e) when (e.Message == diagnostic) { }
}
// Erasing conv.i8 preserves height but leaves one arm of the join with an int32.
var pick = typeof(Fixture).GetMethod("Pick", BindingFlags.Static | BindingFlags.NonPublic)!;
var pickIL = pick.GetMethodBody()!.GetILAsByteArray()!;
int convert = pickIL.AsSpan().IndexOf((ReadOnlySpan<byte>)[0x04, 0x6a]);
int pickOffset = image.AsSpan().IndexOf(pickIL);
if (convert < 0 || pickOffset < 0 || image.AsSpan().LastIndexOf(pickIL) != pickOffset)
    throw new Exception("Expected a unique mixed-width join");
var mismatched = (byte[])image.Clone();
mismatched[pickOffset + convert + 1] = 0;
try
{
    BaselineCompilation.CompileWasm(new MemoryStream(mismatched));
    throw new Exception("Inconsistent stack types accepted");
}
catch (BadImageFormatException e) when (e.Message == "Inconsistent stack types at join") { }

// This runner's entry takes string[] and cannot use the fixture's calling convention.
using (var runner = File.OpenRead(typeof(Program).Assembly.Location))
{
    try
    {
        BaselineCompilation.CompileWasm(runner);
        throw new Exception("Unsupported entry signature was accepted");
    }
    catch (NotSupportedException e) when (e.Message == "Unsupported signature element 0x1D")
    {
        if (!runner.CanRead) throw new Exception("Compiler closed the caller's stream");
    }
}
Parallel.For(0, 8, _ =>
{
    if (!Compile().SequenceEqual(bytes)) throw new Exception("Non-deterministic module");
});

using var library = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "Library.dll"));
var libraryBytes = BaselineCompilation.CompileWasm(library);
library.Position = 0;
if (!BaselineCompilation.CompileWasm(library).SequenceEqual(libraryBytes))
    throw new Exception("Non-deterministic library");

// Both names occupy seven UTF-8 bytes, so the custom attribute blob length stays valid.
var duplicate = (byte[])image.Clone();
int nameOffset = duplicate.AsSpan().IndexOf("wide_64"u8);
if (nameOffset < 0 || duplicate.AsSpan().LastIndexOf("wide_64"u8) != nameOffset)
    throw new Exception("Expected one export name in metadata");
"bits_λ"u8.CopyTo(duplicate.AsSpan(nameOffset));
try
{
    BaselineCompilation.CompileWasm(new MemoryStream(duplicate));
    throw new Exception("Duplicate export accepted");
}
catch (BadImageFormatException e) when (e.Message == "Duplicate export 'bits_λ'") { }

static byte[] CompileMulti(bool reverse, WasmTarget? target = null)
{
    using var root = File.OpenRead(typeof(Multi).Assembly.Location);
    using var bridge = File.OpenRead(typeof(Samples.Arithmetic).Assembly.Location);
    using var leaf = File.OpenRead(typeof(Fixture).Assembly.Location);
    var module = BaselineCompilation.CompileWasm(target ?? new(), root, reverse ? leaf : bridge, reverse ? bridge : leaf);
    if (!root.CanRead || !bridge.CanRead || !leaf.CanRead) throw new Exception("Compilation closed a stream");
    return module;
}
var multiBytes = CompileMulti(false);
var target64 = new WasmTarget(AddressWidth.Bits64, InitialPages: 2, MaximumPages: 65537,
    BulkMemory: FeaturePolicy.Forbidden);
try { CompileMulti(false, new(StackBytes: 65536)); throw new Exception("Oversized stack accepted"); }
catch (ArgumentException e) when (e.Message.Contains("Stack region exceeds")) { }
var multi64 = CompileMulti(false, target64);
if (!multi64.SequenceEqual(CompileMulti(true, target64))) throw new Exception("Unstable wasm64 output");
foreach (var invalidTarget in new WasmTarget[] { new(InitialPages: 65537), new(MaximumPages: 0),
    new(HostPageLimit: 2, MaximumPages: 3), new(AddressWidth.Bits64, MaximumPages: (1L << 48) + 1) })
{
    try { CompileMulti(false, invalidTarget); throw new Exception("Invalid memory accepted"); }
    catch (ArgumentOutOfRangeException) { }
}
try { CompileMulti(false, target64 with { Memory64 = FeaturePolicy.Forbidden }); throw new Exception("Forbidden memory64"); }
catch (NotSupportedException e) when (e.Message.Contains("requires memory64")) { }
try { CompileMulti(false, new(Exceptions: FeaturePolicy.Forbidden)); throw new Exception("Forbidden exceptions"); }
catch (NotSupportedException e) when (e.Message.Contains("require WASM exception")) { }
using (var root = File.OpenRead(typeof(Multi).Assembly.Location))
using (var bridge = File.OpenRead(typeof(Samples.Arithmetic).Assembly.Location))
using (var leaf = File.OpenRead(typeof(Fixture).Assembly.Location))
using (var modules = new AssemblySet(root, [bridge, leaf]))
{
    var program = Import.Read(modules);
    var solution = Solution.Solve(program);
    var plan = EmissionPlan.Create(solution);
    try { Wasm.Emit(plan, target64); throw new Exception("Changed layout after freeze"); }
    catch (InvalidOperationException e) when (e.Message.Contains("frozen layout")) { }
    if (!solution.InitialValues.Values.Order().SequenceEqual(new long[] { long.MinValue + 123, -321, 41, BitConverter.SingleToInt32Bits(1.25f) }))
        throw new Exception("Unexpected static initial values");
    if (program.Bodies.Count(b => b.IsInitializer) != 5 || plan.Jobs.Count(j => j.Body.IsInitializer) != 3)
        throw new Exception("Expected only the constant initializer to be eliminated");
}
Parallel.For(0, 8, i =>
{
    if (!CompileMulti(i % 2 == 0).SequenceEqual(multiBytes))
        throw new Exception("Reference order changed output");
});
using (var root = File.OpenRead(typeof(Multi).Assembly.Location))
using (var bridge = File.OpenRead(typeof(Samples.Arithmetic).Assembly.Location))
{
    try
    {
        BaselineCompilation.CompileWasm(root, bridge);
        throw new Exception("Missing transitive assembly silently resolved");
    }
    catch (FileNotFoundException e) when (e.FileName == typeof(Fixture).Assembly.FullName) { }
    root.Position = bridge.Position = 0;
    using var copy = File.OpenRead(typeof(Samples.Arithmetic).Assembly.Location);
    try
    {
        BaselineCompilation.CompileWasm(root, bridge, copy);
        throw new Exception("Duplicate assembly accepted");
    }
    catch (BadImageFormatException e) when (e.Message.StartsWith("Duplicate assembly identity:", StringComparison.Ordinal)) { }
}

var vectors = from x in new[] { int.MinValue, -65537, -32768, -129, -1, 0, 1, 127, 255, 65535, int.MaxValue }
              from count in new[] { -65, -1, 0, 1, 7, 15, 31, 32, 33, 63, 64, 65 }
              select new[] { x, count, Fixture.Bits(x, count), Multi.Evaluate(x, count) };
var wide = from x in new[] { long.MinValue, -4294967297L, -1, 0, 1, 4294967297L, long.MaxValue }
           from count in new[] { 0, 1, 3 }
           select new[] { x.ToString(), count.ToString(), Fixture.Accumulate(count, x).ToString() };
var steps = new[] { 0, 1, -1, 32768, 65535, int.MinValue, int.MaxValue, 17, 0 }
    .Select(delta => new { delta, expected = Multi.Step(delta).ToString() }).ToArray();
var initialization = new[] { 0, 5, 1, 2, 1, 2, 0, 3, 3, 0, 5 }
    .Select(stage => new { stage, expected = Multi.Init(stage).ToString() }).ToArray();
static string Bits64(double x) => (double.IsNaN(x) ? 0x7ff8000000000000L : BitConverter.DoubleToInt64Bits(x)).ToString("x16");
static string Bits32(float x) => (float.IsNaN(x) ? 0x7fc00000 : BitConverter.SingleToInt32Bits(x)).ToString("x8");
double[] samples = [0.0, -0.0, 1, -1, 1.125, Math.PI, double.Epsilon, float.Epsilon,
    double.MaxValue, float.MaxValue, double.NegativeInfinity, double.PositiveInfinity, double.NaN];
var floats = (from x in samples from y in samples select new
{
    x = Bits64(x), y = Bits64(y), single = Bits32(Multi.Single((float)x, (float)y)),
    ratio = Bits64(Multi.Ratio(x, y)), order = Multi.Order(x, y)
}).ToArray();
var conversions = from x in new[] { long.MinValue, -1, 0, 123456789, long.MaxValue }
                  from y in samples
                  select new { x = x.ToString(), y = Bits64(y), expected = Bits64(Multi.ConvertWidths(x, y)) };
var boundaries = from exponent in new[] { 7, 8, 15, 16, 31, 32, 63, 64 }
                 from sign in new[] { -1, 1 }
                 let limit = Math.ScaleB(sign, exponent)
                 from x in new[] { Math.BitDecrement(limit), limit, Math.BitIncrement(limit) }
                 select x;
var truncations = (from x in samples.Concat(boundaries)
                   from mode in Enumerable.Range(0, 12)
                   select new { x = Bits64(x), mode, expected = Multi.Truncate(x, mode).ToString() }).ToArray();
var integerMethod = typeof(Multi).GetMethod(nameof(Multi.Integer))!;
var integerRow = integerMethod.MetadataToken & 0xffffff;
var integerIL = integerMethod.GetMethodBody()!.GetILAsByteArray();
var integers = new List<object>();
long[] operands = [long.MinValue, int.MinValue, -17, -1, 0, 1, 2, 3, 17, 46340, 46341,
    int.MaxValue, 3037000499, 3037000500, uint.MaxValue, 1L << 32, long.MaxValue];
foreach (long x in operands)
foreach (long y in operands)
for (int mode = 0; mode < 20; mode++)
{
    long actual = 0;
    ArithmeticException? fault = null;
    try { actual = Multi.Integer(x, y, mode); }
    catch (ArithmeticException ex) { fault = ex; }
    integers.Add(new { x = x.ToString(), y = y.ToString(), mode, expected = actual.ToString(),
        type = fault?.GetType().FullName });
}
var casts = new List<object>();
void CheckCast(long x, double y, int mode)
{
    long actual = 0;
    bool overflow = false;
    try { actual = Multi.Cast(x, y, mode); }
    catch (OverflowException) { overflow = true; }
    casts.Add(new { x = x.ToString(), y = Bits64(y), mode, expected = actual.ToString(), overflow });
}
foreach (long x in operands.Concat(new long[] { -32769, -32768, -129, -128, 127, 128, 255, 256, 32767, 32768, 65535, 65536 }))
for (int mode = 0; mode < 32; mode++) CheckCast(x, 0, mode);
foreach (double y in samples.Concat(boundaries).Concat(new[] { -0.75, -128.75, 255.75, -32768.5, -2147483648.5 }))
for (int mode = 32; mode < 48; mode++) CheckCast(0, y, mode);
var node = new ProcessStartInfo("node") { RedirectStandardInput = true, RedirectStandardOutput = true };
node.ArgumentList.Add("-e");
node.ArgumentList.Add("""
    const assert = require('node:assert/strict');
    const { bytes, libraryBytes, multiBytes, vectors, wide, steps, initialization, floats, conversions, truncations,
            integers, integerRow, integerIL, casts, multi64, requiredBytes } =
        JSON.parse(require('fs').readFileSync(0, 'utf8'));
    const reports = [];
    const contract = mod => JSON.parse(Buffer.from(WebAssembly.Module.customSections(mod, 'il2native.target')[0]).toString());
    const required = contract(new WebAssembly.Module(Buffer.from(requiredBytes, 'base64')));
    assert.equal(required.required.exceptions, true);
    assert.equal(required.used.exceptions, false);
    const memories = new WeakMap();
    const load = data => {
        const mod = new WebAssembly.Module(Buffer.from(data, 'base64'));
        const sections = WebAssembly.Module.customSections(mod, 'il2native.exceptions');
        const config = contract(mod);
        const wide = data === multi64;
        assert.equal(config.addressBits, wide ? 64 : 32);
        assert.equal(config.used.memory64, wide);
        assert.equal(config.used.exceptions, data === multiBytes || wide);
        assert.deepEqual(config.required, config.used);
        assert.deepEqual(WebAssembly.Module.imports(mod)[0], {module:'il2native', name:'memory', kind:'memory'});
        assert.equal(WebAssembly.Module.imports(mod).length, config.used.exceptions ? 2 : 1);
        const memory = new WebAssembly.Memory(wide ? {address:'i64', initial:2n, maximum:65537n} : {initial:1});
        if (wide) {
            for (const limits of [{initial:2, maximum:8}, {address:'i64', initial:1n, maximum:8n},
                                  {address:'i64', initial:2n, maximum:65538n}]) {
                const incompatible = new WebAssembly.Memory(limits);
                assert.throws(() => new WebAssembly.Instance(mod,
                    {il2native: {memory:incompatible, report_exception() {}}}), WebAssembly.LinkError);
            }
        }
        const sites = sections.length ? JSON.parse(Buffer.from(sections[0]).toString()) : [];
        const instance = new WebAssembly.Instance(mod, {il2native: {memory, report_exception(id) { reports.push(sites[id]); }}});
        memories.set(instance.exports, memory);
        return instance.exports;
    };
    const app = load(bytes), lib = load(libraryBytes);
    assert.deepEqual(Object.keys(lib), ['bits_λ', 'wide_64']);
    const multi = load(multiBytes);
    assert.deepEqual(Object.keys(multi), ['address', 'allocations', 'attempt', 'cast', 'convert', 'distance', 'evaluate', 'frame', 'index', 'init', 'integer', 'native', 'order', 'peek', 'poke', 'progress', 'ratio', 'reset', 'scan', 'single', 'step', 'swap', 'truncate']);
    const large = load(multi64);
    assert.equal(memories.get(large).grow(65535n), 2n);
    for (const instance of [multi, large]) {
        const wide = instance === large;
        const pointer = x => wide ? BigInt(x) : x;
        const view = new DataView(memories.get(instance).buffer);
        const layout = contract(new WebAssembly.Module(Buffer.from(wide ? multi64 : multiBytes, 'base64')));
        assert.equal(layout.used.bulkMemory, !wide);
        assert.equal(layout.stackBytes, 32768);
        new Uint8Array(view.buffer, layout.stackBase, layout.stackBytes).fill(0xff);
        assert.equal(instance.frame(0, 0, 0), 1);
        for (let i = 0; i < 8; i++) {
            assert.equal(instance.frame(2047, 3, 0), 0);
            assert.equal(reports.pop().Type, 'System.DivideByZeroException');
            assert.equal(instance.frame(2047, 3, 2), 84);
        }
        assert.equal(instance.frame(8192, 0, 1), 107);
        assert.equal(instance.allocations(2048), 1);
        assert.equal(instance.allocations(2048), 1);
        assert.throws(() => load(wide ? multi64 : multiBytes).allocations(2049), WebAssembly.RuntimeError);
        assert.throws(() => load(wide ? multi64 : multiBytes).frame(8193, 0, 1), WebAssembly.RuntimeError);
        const p = (wide ? 2**32 : 0) + 43;
        const addr = pointer(p);
        const stride = wide ? 8 : 4;
        for (const index of [-3, 0, 5]) {
            const offset = p + index * stride;
            view.setBigInt64(offset, -9n, true);
            const replacement = wide ? 0x123456789abcd123n : 1234;
            assert.equal(instance.index(addr, index, replacement), -9n);
            assert.equal(view.getBigUint64(offset, true), wide ? replacement : 0xffffffff000004d2n);
            assert.equal(instance.distance(pointer(offset), addr), BigInt(index));
        }
        const base = wide ? 2**32 - 8 : 64;
        [3, -4, 9, -17, 28].forEach((n,i) => view.setInt32(base + i * 4, n, true));
        assert.equal(instance.scan(pointer(base), 5), 19n);
        assert.equal(instance.scan(pointer(base), 0), 0n);
        if (wide) {
            // A positive scaled offset crosses the boundary from below, then a negative one crosses back.
            assert.equal(instance.index(0xfffffff8n, 1, 17n), (-17n << 32n) | 9n);
            assert.equal(view.getBigInt64(2**32, true), 17n);
            assert.equal(instance.index(0x100000000n, -1, 19n), (-4n << 32n) | 3n);
            assert.equal(view.getBigInt64(2**32 - 8, true), 19n);
        }
        view.setBigInt64(p, -2n, true);
        const reads = [-2n, 254n, -2n, 65534n, -2n, 4294967294n, -2n, -2n];
        reads.forEach((expected, mode) => assert.equal(instance.peek(addr, mode), expected));
        [8, 16, 32, 64, wide ? 64 : 32].forEach((bits, mode) => {
            view.setBigUint64(p, 0n, true);
            instance.poke(addr, -3n, mode);
            assert.equal(view.getBigUint64(p, true), BigInt.asUintN(bits, -3n));
        });
        view.setFloat64(p, 1.125, true);
        assert.equal(instance.swap(addr, Math.PI, 0), 1.125);
        assert.equal(view.getFloat64(p, true), Math.PI);
        view.setFloat32(p, -1.5, true);
        assert.equal(instance.swap(addr, Math.PI, 1), -1.5);
        assert.equal(view.getFloat32(p, true), Math.fround(Math.PI));
        if (wide) assert.equal(view.getBigUint64(43, true), 0n);
        const end = view.byteLength;
        instance.poke(pointer(end - 8), 37n, 3);
        assert.equal(view.getBigInt64(end - 8, true), 37n);
        for (const bad of [0, end - 7, end, -1]) {
            const type = bad === 0 ? 'System.NullReferenceException' : 'System.AccessViolationException';
            assert.equal(instance.peek(pointer(bad), 6), 0n);
            assert.equal(reports.pop().Type, type);
            instance.poke(pointer(bad), -1n, 3);
            assert.equal(reports.pop().Type, type);
        }
        assert.equal(view.getBigInt64(end - 8, true), 37n);
        assert.equal(view.getBigInt64(0, true), 0n);
    }
    assert.equal(large.address(0x123456789abcd123n), 0x123456789abcd123n);
    assert.equal(multi.address(-1), -1);
    for (const [instance, width] of [[multi, 32], [large, 64]])
    for (const x of [-9223372036854775808n, -1n, 0n, 2147483648n, 4294967295n, 4294967296n, 9223372036854775807n])
    for (let mode = 0; mode < 6; mode++) {
        const source = mode >= 4 ? BigInt.asUintN(64, x) : x;
        const converted = mode % 2 ? BigInt.asUintN(width, source) : BigInt.asIntN(width, source);
        const failure = mode >= 2 && source !== converted;
        assert.equal(instance.native(x, mode), failure ? 0n : BigInt.asIntN(64, converted), [width,x,mode].join());
        assert.equal(reports.length, failure ? 1 : 0);
        if (failure) assert.equal(reports.pop().Type, 'System.OverflowException');
    }
    const il = Buffer.from(integerIL, 'base64');
    for (const {x, y, mode, expected, type} of integers) {
        assert.equal(multi.integer(BigInt(x), BigInt(y), mode), BigInt(expected));
        assert.equal(reports.length, type ? 1 : 0);
        if (type) {
            const site = reports.pop();
            assert.equal(site.Type, type);
            assert.equal(site.Message, type === 'System.DivideByZeroException'
                ? 'Attempted to divide by zero.' : 'Arithmetic operation resulted in an overflow.');
            assert.equal(site.Method, integerRow);
            assert.equal(il[site.Offset], mode < 8 ? [0x5b, 0x5d, 0x5c, 0x5e][mode % 4] : 0xd6 + (mode - 8) % 6);
        }
    }
    multi.attempt(0);
    assert.equal(multi.progress(), 1);
    assert.equal(reports.length, 1);
    assert.equal(reports.pop().Type, 'System.DivideByZeroException');
    multi.attempt(2);
    assert.equal(multi.progress(), 2);
    assert.equal(reports.length, 0);
    const value = hex => Buffer.from(hex, 'hex').readDoubleBE();
    const bits = Buffer.alloc(8);
    for (const {x, y, mode, expected, overflow} of casts) {
        const context = 'checked cast ' + x + ',' + y + ' mode ' + mode;
        assert.equal(multi.cast(BigInt(x), value(y), mode), BigInt(expected), context);
        assert.equal(reports.length, overflow ? 1 : 0, context);
        if (overflow) assert.equal(reports.pop().Type, 'System.OverflowException', context);
    }
    for (const {x, mode, expected} of truncations)
        assert.equal(multi.truncate(value(x), mode), BigInt(expected), 'truncate ' + x + ' mode ' + mode);
    for (const test of floats) {
        const x = value(test.x), y = value(test.y);
        bits.writeFloatBE(multi.single(x,y));
        assert.equal(bits.toString('hex',0,4), test.single);
        bits.writeDoubleBE(multi.ratio(x,y));
        assert.equal(bits.toString('hex'), test.ratio);
        assert.equal(multi.order(x,y), test.order);
    }
    for (const test of conversions) {
        bits.writeDoubleBE(multi.convert(BigInt(test.x), value(test.y)));
        assert.equal(bits.toString('hex'), test.expected);
    }
    const other = load(multiBytes);
    for (const {stage, expected} of initialization)
        assert.equal(multi.init(stage), BigInt(expected), 'initialization step ' + stage);
    // The chosen beforefieldinit policy waits for the field, even if a method runs earlier.
    assert.equal(other.init(4), 13n);
    assert.equal(other.init(5), BigInt.asIntN(64, -(1n << 63n) + 123n - 321n + 41n));
    assert.equal(other.init(0), 0n);
    assert.equal(other.init(3), 7n);
    assert.equal(other.init(2), 203n);
    assert.equal(other.init(0), 3n);
    assert.equal(other.init(3), 7n);
    function checkState(instance) {
        for (const {delta, expected} of steps)
            assert.equal(instance.step(delta), BigInt(expected), 'static state after ' + delta);
    }
    checkState(multi);
    checkState(other);
    multi.reset();
    checkState(multi);
    for (const [x, n, , expected] of vectors)
        assert.equal(multi.evaluate(x, n), expected, 'multi ' + x + ',' + n);
    for (const exports of [app, lib]) {
        for (const [x, n, expected] of vectors)
            assert.equal(exports['bits_λ'](x, n), expected, 'bits ' + x + ',' + n);
        for (const [x, n, expected] of wide)
            assert.equal(exports.wide_64(+n, BigInt(x)), BigInt(expected), 'wide ' + x + ',' + n);
    }
    console.log(app.main());
    """);
using var process = Process.Start(node)!;
System.Text.Json.JsonSerializer.Serialize(process.StandardInput.BaseStream,
    new { bytes, libraryBytes, multiBytes, vectors, wide, steps, initialization, floats, conversions, truncations,
        integers, integerRow, integerIL, casts, multi64, requiredBytes });
process.StandardInput.Close();
var read = process.StandardOutput.ReadToEndAsync();
if (!process.WaitForExit(5000))
{
    process.Kill();
    throw new TimeoutException("WASM fixture did not terminate");
}
var output = read.GetAwaiter().GetResult();
if (process.ExitCode != 0 || !int.TryParse(output, out int result) || result != Fixture.Main())
    throw new Exception($"Expected {Fixture.Main()}, received {output}");
Console.WriteLine($"PASS: .NET and WASM returned {result}, {bytes.Length} identical bytes across nine compilations.");
Console.WriteLine($"PASS: {vectors.Count() + wide.Count()} export cases each on executable and library.");
Console.WriteLine($"PASS: {vectors.Count()} transitive calls, {multiBytes.Length} identical bytes across reference orders.");
Console.WriteLine($"PASS: {integers.Count} integer arithmetic cases, including exception sites and recovery.");
Console.WriteLine($"PASS: {casts.Count} checked conversion cases.");
Console.WriteLine("PASS: aligned stackalloc in loops and recursive calls, fault unwinding, zeroing and exhaustion.");
Console.WriteLine("PASS: wasm32 and wasm64 native casts, indirect memory access above 4 GiB on wasm64, bounds and feature contracts.");
Console.WriteLine($"PASS: {floats.Length * 3 + conversions.Count() + truncations.Length} floating-point comparisons.");

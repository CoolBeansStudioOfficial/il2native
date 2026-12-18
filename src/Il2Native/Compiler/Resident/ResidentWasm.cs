using System.Runtime.CompilerServices;
using static Il2Native.Compiler.Resident.RegisterPlan;

namespace Il2Native.Compiler.Resident;

// Integer and frame-owned array module. The internal ABI uses one i64 per register, with
// canonical sign extension of i32 values. Main has the public () -> i32 ABI.
internal static class ResidentWasm
{
    internal const uint OutputFull = 17, InvalidRegion = 20;
    // The two feature bytes use the same bit assignments. A feature used by
    // emitted code also becomes part of the minimum host contract.
    private const uint Memory64 = 1, BulkMemory = 2, ExceptionHandling = 4;
    [InlineArray(1)]
    internal struct Cursor<T> { private T first; }

    internal static void Define<T, TOps, TSource>(TOps dst, TOps src, TOps roots, TSource image, int planWidth, ReadOnlySpan<T> lowered,
        WasmTarget target, Span<T> publication) where TOps : IQueueWords<T> where TSource : IByteSlice<T>, allows ref struct
    {
        T C(uint n) => dst.Literal(n);
        T zero = C(0), one = C(1), end = C((uint)(planWidth - 1));
        T count = src.Load(end);
        T managed = dst.And(lowered[1], C(HasArrays));
        T faults = dst.IfEqual(dst.And(lowered[1], C(HasFaults)), zero, zero, one);
        T prior = lowered[0];
        if (!WasmArrays.Fits(target))
            prior = dst.IfEqual(prior, zero, dst.IfEqual(managed, zero, zero, C(InvalidRegion)), prior);
        T main = roots.Load(C(2)), helpers = dst.Add(dst.Add(count, main), one);
        T first = dst.Add(helpers, dst.Multiply(managed, C(WasmArrays.Helpers)));
        T named = dst.IfEqual(prior, zero, roots.Load(one), zero);
        T total = dst.Add(first, named);
        var w = new WasmWriter<T, TOps>(dst, zero);
        foreach (byte b in "\0asm\u0001\0\0\0"u8) w.B(b);

        w.B(1);
        T types = w.Begin();
        w.U(total);
        Cursor<T> cursor = default;
        cursor[0] = w.Position;
        dst.Fold(count, cursor, new Function<T, TOps>(dst, src, end, helpers, managed, Section.Type));
        w.Position = cursor[0];
        w.Optional(main, 0x60, 0, 1, 0x7f);
        w.B(0x60); w.B(0); w.B(0);
        WasmArrays.Types(ref w, managed);
        cursor[0] = w.Position;
        dst.Fold(named, cursor, new WasmExports<T, TOps, TSource>(dst, roots, image, first, managed, ExportSection.Types, target.Width == AddressWidth.Bits64));
        w.Position = cursor[0];
        w.End(types);

        w.B(2);
        T imports = w.Begin();
        w.B(1);
        foreach (byte b in "\u0003env\u0006memory"u8) w.B(b);
        w.B(2);
        w.B((target.Width == AddressWidth.Bits64 ? 4u : 0u) | (target.MaximumPages.HasValue ? 1u : 0u));
        WriteLimit(ref w, target.InitialPages);
        if (target.MaximumPages is long max) WriteLimit(ref w, max);
        w.End(imports);

        w.B(3);
        T functions = w.Begin();
        w.U(total);
        cursor[0] = w.Position;
        dst.Fold(total, cursor, new Function<T, TOps>(dst, src, end, helpers, managed, Section.Index));
        w.Position = cursor[0];
        w.End(functions);

        WasmArrays.Globals(ref w, faults, dst, target);
        w.B(7);
        T exports = w.Begin();
        w.U(dst.Add(dst.Add(named, main), dst.IfEqual(faults, one, C(4), one)));
        w.Optional(main, "\u0004main\0"u8);
        w.Number(main, count);
        foreach (byte b in "\u0005start\0"u8) w.B(b);
        w.U(dst.Add(count, main));
        WasmArrays.Exports(ref w, faults);
        cursor[0] = w.Position;
        dst.Fold(named, cursor, new WasmExports<T, TOps, TSource>(dst, roots, image, first, managed, ExportSection.Names));
        w.Position = cursor[0];
        w.End(exports);

        w.B(10);
        T code = w.Begin();
        w.U(total);
        cursor[0] = w.Position;
        dst.Fold(count, cursor, new Function<T, TOps>(dst, src, end, helpers, managed, Section.Body, target.Width == AddressWidth.Bits64, faults));
        w.Position = cursor[0];
        // main wraps the first directory method. No static initialization
        // effects are admitted yet, so start has no work.
        w.Byte(dst.IfEqual(faults, one, C(17), C(5)), main);
        w.When(main, 0);
        for (byte g = WasmArrays.Fault; g <= WasmArrays.Offset; g++)
            w.Optional(dst.And(main, faults), 0x41, 0, 0x24, g);
        w.Optional(main, 0x10, 0, 0xa7, 0x0b);
        w.Bytes(2, 0, 0x0b);
        cursor[0] = w.Position;
        dst.Fold(managed, cursor, new WasmArrays.Bodies<T, TOps>(dst, target));
        dst.Fold(named, cursor, new WasmExports<T, TOps, TSource>(dst, roots, image, first, faults, ExportSection.Bodies, target.Width == AddressWidth.Bits64));
        w.Position = cursor[0];
        w.End(code);

        w.B(0);
        T version = w.Begin();
        foreach (byte b in "\u0009il2native"u8) w.B(b);
        w.B(1); w.B(1); w.B((uint)target.Width);
        // The resident array backend emits scalar fills, and protected
        // normal exits use ordinary branches, not WASM exception opcodes.
        uint used = target.Width == AddressWidth.Bits64 ? Memory64 : 0;
        uint required = used;
        if (target.Memory64 == FeaturePolicy.Required) required |= Memory64;
        if (target.BulkMemory == FeaturePolicy.Required) required |= BulkMemory;
        if (target.Exceptions == FeaturePolicy.Required) required |= ExceptionHandling;
        w.B(required);
        w.B(used);
        w.End(version);
        T overflow = dst.IfLess(C(checked((uint)dst.Capacity * 4)), w.Position, C(OutputFull), zero);
        T status = dst.IfEqual(prior, zero, overflow, prior);
        publication[0] = status;
        publication[1] = dst.IfEqual(status, zero, w.Position, zero);
    }

    private static void WriteLimit<T, TOps>(ref WasmWriter<T, TOps> w, long pages) where TOps : IQueueWords<T>
    {
        do
        {
            uint bits = (uint)(pages & 127);
            pages >>= 7;
            w.B(pages == 0 ? bits : bits | 128);
        } while (pages != 0);
    }

    private enum Section { Type, Index, Body }

    private readonly struct Function<T, TOps>(TOps op, TOps src, T end, T helpers, T managed, Section section, bool wide = false, T faults = default!) : IRowStep<T>
        where TOps : IQueueWords<T>
    {
        private T C(uint n) => op.Literal(n);
        public void Apply(T index, scoped Span<T> state)
        {
            var w = new WasmWriter<T, TOps>(op, state[0]);
            if (section == Section.Index)
            {
                w.U(index);
                state[0] = w.Position;
                return;
            }
            T entry = op.Subtract(end, op.Multiply(op.Add(index, C(1)), C(Method)));
            T args = src.Load(op.Add(entry, C(2)));
            if (section == Section.Type)
            {
                w.B(0x60); w.U(args);
                state[0] = w.Position;
                op.Fold(args, state, new Repeat<T, TOps>(op, C(0x7e)));
                w.Position = state[0];
                w.B(1); w.B(0x7e);
            }
            else
            {
                T mark = w.Begin();
                T registers = src.Load(op.Add(entry, C(3)));
                T flags = src.Load(op.Add(entry, C(4)));
                T resumes = op.IfEqual(op.And(flags, C(FinallyResume)), C(0), C(0), C(1));
                resumes = op.IfEqual(op.And(flags, C(InnerFinallyResume)), C(0), resumes, C(2));
                T mode = op.IfEqual(managed, C(1), op.And(flags, C(OwnershipMask)), C(0));
                T owns = op.IfEqual(mode, C(0), C(0), C(1));
                w.Byte(op.Add(C(2), owns), C(1));
                w.U(op.Subtract(registers, args)); w.B(0x7e);
                w.U(op.Add(C(1), resumes)); w.B(0x7f);
                w.Optional(owns, 1, 0x7e, 0x23, WasmArrays.Top);
                w.Index(owns, 0x21, op.Add(op.Add(registers, C(1)), resumes));
                w.B(0x03); w.B(0x40);
                state[0] = w.Position;
                op.Fold(src.Load(op.Add(entry, C(1))), state,
                    new Block<T, TOps>(op, src, src.Load(entry), registers, index, helpers, managed, faults, resumes, wide));
                w.Position = state[0];
                w.B(0); w.B(0x0b); w.B(0); w.B(0x0b);
                w.End(mark);
            }
            state[0] = w.Position;
        }
    }

    private readonly struct Repeat<T, TOps>(TOps op, T value) : IRowStep<T> where TOps : IQueueWords<T>
    {
        public void Apply(T index, scoped Span<T> state)
        {
            op.StoreByte(state[0], value, op.Literal(1));
            state[0] = op.Add(state[0], op.Literal(1));
        }
    }

    private readonly struct Block<T, TOps>(TOps op, TOps src, T start, T ip, T method, T helpers, T managed, T faults, T resumes, bool wide) : IRowStep<T>
        where TOps : IQueueWords<T>
    {
        public void Apply(T pc, scoped Span<T> state)
        {
            T row = op.Multiply(op.Add(start, pc), op.Literal(Stride));
            T enabled = op.IfEqual(src.Load(row), op.Literal(0), op.Literal(0), op.Literal(1));
            op.Fold(enabled, state, new WasmInstruction<T, TOps>(op, src, row, ip, pc, method, helpers, managed, faults, resumes, wide));
        }
    }
}

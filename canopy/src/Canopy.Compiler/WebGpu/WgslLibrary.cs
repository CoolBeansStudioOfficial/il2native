using Canopy.Compiler.Rules;

namespace Canopy.Compiler.WebGpu;

/// <summary>A function or a type of the library.</summary>
/// <param name="Text">Its text for kernels of which no thread works with what others change.</param>
/// <param name="Shared">The same for those of which some do. Then all that they do with the heap is atomic.</param>
/// <param name="Needs">What else of the library it calls.</param>
sealed record LibraryFunction(LibraryPart Part, string Text, string Shared, IReadOnlyList<LibraryPart> Needs)
{
    public LibraryFunction(LibraryPart part, string text, params IReadOnlyList<LibraryPart> needs) : this(part, Lines(text), Lines(text), needs)
    {
    }

    public static string Lines(string text) => text.Replace("\r", "") + "\n";
}

/// <summary>
/// The functions that WGSL lacks: 64-bit integers as pairs of 32-bit values, low first, and .NET's floating point as
/// integer arithmetic on its bits. A kernel gets only those it uses.
/// </summary>
static class WgslLibrary
{
    /// <summary>A function that reads the heap.</summary>
    static LibraryFunction Reading(LibraryPart part, Func<Func<string, string>, string> text, params IReadOnlyList<LibraryPart> needs) =>
        new(part, LibraryFunction.Lines(text(place => $"heap[{place}]")), LibraryFunction.Lines(text(place => $"atomicLoad(&heap[{place}])")), needs);

    /// <summary>All of them, in the order in which kernels have them.</summary>
    public static IReadOnlyList<LibraryFunction> Functions { get; } =
    [
        Reading(LibraryPart.NarrowAt, read => $$"""
            fn narrow_at(column: u32, size: u32, row: i32) -> u32 {
                let i = bitcast<u32>(row);
                if (i < size) { return {{read("column + i")}}; }
                return 0u;
            }
            """),

        new(LibraryPart.HashWord, """
            fn hash_word(hash: u32, word: u32) -> u32 {
                let mixed = (hash ^ word) * 0x9E3779B1u;
                return mixed ^ (mixed >> 15u);
            }
            """),

        new(LibraryPart.IsSampled, """
            fn is_sampled(row: i32) -> bool {
                var mixed = bitcast<u32>(row);
                mixed = (mixed ^ (mixed >> 16u)) * 0x85EBCA6Bu;
                mixed = (mixed ^ (mixed >> 13u)) * 0xC2B2AE35u;
                return ((mixed ^ (mixed >> 16u)) & 31u) == 0u;
            }
            """),

        Reading(LibraryPart.NextOfSet, read => $$"""
            fn next_of_set(next: u32, row: i32, is_unknown: bool, everything: i32) -> i32 {
                if (is_unknown) { return select(-1i, row + 1i, row + 1i < everything); }
                return bitcast<i32>({{read("next + bitcast<u32>(row)")}});
            }
            """),

        Reading(LibraryPart.BitAt, read => $$"""
            fn bit_at(column: u32, size: u32, row: i32) -> bool {
                let i = bitcast<u32>(row);
                if (i / 32u < size) { return (({{read("column + i / 32u")}} >> (i & 31u)) & 1u) != 0u; }
                return false;
            }
            """),

        Reading(LibraryPart.WideAt, read => $$"""
            fn wide_at(column: u32, size: u32, row: i32) -> vec2<u32> {
                let i = bitcast<u32>(row);
                if (i < size / 2u) { return vec2<u32>({{read("column + 2u * i")}}, {{read("column + 2u * i + 1u")}}); }
                return vec2<u32>(0u, 0u);
            }
            """),

        Reading(LibraryPart.ByteAt, read => $$"""
            fn byte_at(column: u32, size: u32, row: i32) -> u32 {
                let i = bitcast<u32>(row);
                if (i / 4u < size) { return ({{read("column + i / 4u")}} >> (8u * (i & 3u))) & 255u; }
                return 0u;
            }
            """),

        new(LibraryPart.Widen, """
            fn widen(a: i32) -> vec2<u32> {
                return vec2<u32>(bitcast<u32>(a), bitcast<u32>(a >> 31u));
            }
            """),

        // The carry and the borrow are found from the bits. Where one thread does several rows in a loop, the driver of an Intel Arc 140T (32.0.101.8132)
        // takes a wrong one for some of them if they are found by a comparison.
        new(LibraryPart.Add64, """
            fn add64(a: vec2<u32>, b: vec2<u32>) -> vec2<u32> {
                let low = a.x + b.x;
                return vec2<u32>(low, a.y + b.y + (((a.x & b.x) | ((a.x | b.x) & ~low)) >> 31u));
            }
            """),

        new(LibraryPart.Sub64, """
            fn sub64(a: vec2<u32>, b: vec2<u32>) -> vec2<u32> {
                let low = a.x - b.x;
                return vec2<u32>(low, a.y - b.y - (((~a.x & b.x) | (~(a.x ^ b.x) & low)) >> 31u));
            }
            """),

        new(LibraryPart.Mul32, """
            fn mul32(a: u32, b: u32) -> vec2<u32> {
                let ll = (a & 0xffffu) * (b & 0xffffu);
                let lh = (a & 0xffffu) * (b >> 16u);
                let hl = (a >> 16u) * (b & 0xffffu);
                let middle = (ll >> 16u) + (lh & 0xffffu) + (hl & 0xffffu);
                return vec2<u32>((ll & 0xffffu) | (middle << 16u), (a >> 16u) * (b >> 16u) + (lh >> 16u) + (hl >> 16u) + (middle >> 16u));
            }
            """),

        new(LibraryPart.Mul64, """
            fn mul64(a: vec2<u32>, b: vec2<u32>) -> vec2<u32> {
                let low = mul32(a.x, b.x);
                return vec2<u32>(low.x, low.y + a.x * b.y + a.y * b.x);
            }
            """, LibraryPart.Mul32),

        new(LibraryPart.Shl64, """
            fn shl64(a: vec2<u32>, by: u32) -> vec2<u32> {
                let s = by & 63u;
                if (s == 0u) { return a; }
                if (s >= 32u) { return vec2<u32>(0u, a.x << (s - 32u)); }
                return vec2<u32>(a.x << s, (a.y << s) | (a.x >> (32u - s)));
            }
            """),

        new(LibraryPart.Shr64, """
            fn shr64(a: vec2<u32>, by: u32) -> vec2<u32> {
                let s = by & 63u;
                if (s == 0u) { return a; }
                if (s >= 32u) { return vec2<u32>(a.y >> (s - 32u), 0u); }
                return vec2<u32>((a.x >> s) | (a.y << (32u - s)), a.y >> s);
            }
            """),

        new(LibraryPart.Sar64, """
            fn sar64(a: vec2<u32>, by: u32) -> vec2<u32> {
                let s = by & 63u;
                let high = bitcast<i32>(a.y);
                if (s == 0u) { return a; }
                if (s >= 32u) { return vec2<u32>(bitcast<u32>(high >> (s - 32u)), bitcast<u32>(high >> 31u)); }
                return vec2<u32>((a.x >> s) | (a.y << (32u - s)), bitcast<u32>(high >> s));
            }
            """),

        new(LibraryPart.Rotl32, """
            fn rotl32(a: u32, by: u32) -> u32 {
                let s = by & 31u;
                return (a << s) | (a >> ((32u - s) & 31u));
            }
            """),

        new(LibraryPart.Rotl64, """
            fn rotl64(a: vec2<u32>, by: u32) -> vec2<u32> {
                let s = by & 63u;
                return shl64(a, s) | select(shr64(a, 64u - s), vec2<u32>(0u, 0u), s == 0u);
            }
            """, LibraryPart.Shl64, LibraryPart.Shr64),

        new(LibraryPart.Ltu64, """
            fn ltu64(a: vec2<u32>, b: vec2<u32>) -> bool {
                // Written with || and &&, NVIDIA's compiler (driver 596.49) can get the second of two such comparisons wrong.
                return select(a.x < b.x, a.y < b.y, a.y != b.y);
            }
            """),

        new(LibraryPart.Lts64, """
            fn lts64(a: vec2<u32>, b: vec2<u32>) -> bool {
                return select(a.x < b.x, bitcast<i32>(a.y) < bitcast<i32>(b.y), a.y != b.y);
            }
            """),

        new(LibraryPart.Clz64, """
            fn clz64(a: vec2<u32>) -> u32 {
                return select(countLeadingZeros(a.y), 32u + countLeadingZeros(a.x), a.y == 0u);
            }
            """),

        new(LibraryPart.Ctz64, """
            fn ctz64(a: vec2<u32>) -> u32 {
                return select(countTrailingZeros(a.x), 32u + countTrailingZeros(a.y), a.x == 0u);
            }
            """),

        new(LibraryPart.Quotient, """
            struct Quotient { quotient: vec2<u32>, remainder: vec2<u32> }
            """),

        new(LibraryPart.Div32, """
            // 64 bits by 32, whose first ones are less than what they are divided by: the quotient, and what is left. Each half of the quotient is guessed
            // from the first half of the divisor, and is at most two too large (Warren, Hacker's Delight, 9-4). There is no loop, not even a short one:
            // drivers write out every call and loops whose length they know. AMD's took 10 s for a kernel with 60 divisions bit by bit, and takes 2 with these.
            fn div32(high: u32, low: u32, by: u32) -> vec2<u32> {
                let s = countLeadingZeros(by);
                let v = by << s;
                let first = v >> 16u;
                let second = v & 0xffffu;
                let u = (high << s) | ((low >> 1u) >> (31u - s));
                let rest = low << s;
                let q = half_quotient(u, rest >> 16u, first, second);
                let left = ((u << 16u) | (rest >> 16u)) - q * v;
                let p = half_quotient(left, rest & 0xffffu, first, second);
                return vec2<u32>((q << 16u) + p, (((left << 16u) | (rest & 0xffffu)) - p * v) >> s);
            }
            """, LibraryPart.HalfQuotient),

        new(LibraryPart.HalfQuotient, """
            fn half_quotient(u: u32, next: u32, first: u32, second: u32) -> u32 {
                var q = u / first;
                var r = u - q * first;
                if (q >= 0x10000u || q * second > ((r << 16u) | next)) {
                    q -= 1u;
                    r += first;
                    if (r < 0x10000u && (q >= 0x10000u || q * second > ((r << 16u) | next))) { q -= 1u; }
                }
                return q;
            }
            """),

        new(LibraryPart.Divu64, """
            // The quotient by a divisor of more than 32 bits comes from its first 32, and is at most one too small then (9-5).
            fn divu64(a: vec2<u32>, b: vec2<u32>) -> Quotient {
                if (b.y == 0u) {
                    if (a.y == 0u) { return Quotient(vec2<u32>(a.x / b.x, 0u), vec2<u32>(a.x % b.x, 0u)); }
                    let low = div32(a.y % b.x, a.x, b.x);
                    return Quotient(vec2<u32>(low.x, a.y / b.x), vec2<u32>(low.y, 0u));
                }
                let s = countLeadingZeros(b.y);
                let half = shr64(a, 1u);
                var q = div32(half.y, half.x, shl64(b, s).y).x >> (31u - s);
                if (q != 0u) { q -= 1u; }
                let r = sub64(a, mul64(vec2<u32>(q, 0u), b));
                if (ltu64(r, b)) { return Quotient(vec2<u32>(q, 0u), r); }
                return Quotient(vec2<u32>(q + 1u, 0u), sub64(r, b));
            }
            """, LibraryPart.Sub64, LibraryPart.Mul64, LibraryPart.Shl64, LibraryPart.Shr64, LibraryPart.Ltu64, LibraryPart.Quotient, LibraryPart.Div32),

        new(LibraryPart.NegateIf, """
            fn negate_if(a: vec2<u32>, negative: bool) -> vec2<u32> {
                return select(a, sub64(vec2<u32>(0u, 0u), a), negative);
            }
            """, LibraryPart.Sub64),

        new(LibraryPart.Divs64, """
            fn divs64(a: vec2<u32>, b: vec2<u32>) -> Quotient {
                let na = (a.y >> 31u) != 0u;
                let nb = (b.y >> 31u) != 0u;
                let result = divu64(negate_if(a, na), negate_if(b, nb));
                return Quotient(negate_if(result.quotient, na != nb), negate_if(result.remainder, na));
            }
            """, LibraryPart.Quotient, LibraryPart.Divu64, LibraryPart.NegateIf),

        new(LibraryPart.AddSatI32, """
            fn add_sat_i32(a: i32, b: i32) -> i32 {
                let sum = a + b;
                return select(sum, select(bitcast<i32>(0x7fffffffu), bitcast<i32>(0x80000000u), a < 0i), ((a ^ sum) & (b ^ sum)) < 0i);
            }
            """),

        new(LibraryPart.SubSatI32, """
            fn sub_sat_i32(a: i32, b: i32) -> i32 {
                let difference = a - b;
                return select(difference, select(bitcast<i32>(0x7fffffffu), bitcast<i32>(0x80000000u), a < 0i), ((a ^ b) & (a ^ difference)) < 0i);
            }
            """),

        new(LibraryPart.AddSatU32, """
            fn add_sat_u32(a: u32, b: u32) -> u32 {
                return select(a + b, 0xffffffffu, a + b < a);
            }
            """),

        new(LibraryPart.SubSatU32, """
            fn sub_sat_u32(a: u32, b: u32) -> u32 {
                return select(a - b, 0u, a < b);
            }
            """),

        new(LibraryPart.LimitI64, """
            fn limit_i64(negative: bool) -> vec2<u32> {
                return select(vec2<u32>(0xffffffffu, 0x7fffffffu), vec2<u32>(0u, 0x80000000u), negative);
            }
            """),

        new(LibraryPart.AddSatI64, """
            fn add_sat_i64(a: vec2<u32>, b: vec2<u32>) -> vec2<u32> {
                let sum = add64(a, b);
                return select(sum, limit_i64((a.y >> 31u) != 0u), (((a.y ^ sum.y) & (b.y ^ sum.y)) >> 31u) != 0u);
            }
            """, LibraryPart.Add64, LibraryPart.LimitI64),

        new(LibraryPart.SubSatI64, """
            fn sub_sat_i64(a: vec2<u32>, b: vec2<u32>) -> vec2<u32> {
                let difference = sub64(a, b);
                return select(difference, limit_i64((a.y >> 31u) != 0u), (((a.y ^ b.y) & (a.y ^ difference.y)) >> 31u) != 0u);
            }
            """, LibraryPart.Sub64, LibraryPart.LimitI64),

        new(LibraryPart.AddSatU64, """
            fn add_sat_u64(a: vec2<u32>, b: vec2<u32>) -> vec2<u32> {
                let sum = add64(a, b);
                return select(sum, vec2<u32>(0xffffffffu, 0xffffffffu), ltu64(sum, a));
            }
            """, LibraryPart.Add64, LibraryPart.Ltu64),

        new(LibraryPart.SubSatU64, """
            fn sub_sat_u64(a: vec2<u32>, b: vec2<u32>) -> vec2<u32> {
                return select(sub64(a, b), vec2<u32>(0u, 0u), ltu64(a, b));
            }
            """, LibraryPart.Sub64, LibraryPart.Ltu64),

        new(LibraryPart.Leb, """
            struct Leb { size: i32, first: u32, second: u32, third: u32 }
            """),

        new(LibraryPart.LebUnsigned, """
            fn leb_unsigned(value: vec2<u32>) -> Leb {
                var rest = value;
                var words = array<u32, 3>(0u, 0u, 0u);
                var size = 0u;
                while (rest.y != 0u || rest.x > 127u) {
                    words[size / 4u] |= ((rest.x & 127u) | 128u) << (8u * (size & 3u));
                    rest = shr64(rest, 7u);
                    size++;
                }
                words[size / 4u] |= rest.x << (8u * (size & 3u));
                return Leb(bitcast<i32>(size + 1u), words[0], words[1], words[2]);
            }
            """, LibraryPart.Shr64, LibraryPart.Leb),

        new(LibraryPart.LebSigned, """
            fn leb_signed(value: vec2<u32>) -> Leb {
                var rest = value;
                var words = array<u32, 3>(0u, 0u, 0u);
                var size = 0u;
                while (!((rest.y == 0u && rest.x < 64u) || (rest.y == 0xffffffffu && rest.x >= 0xffffffc0u))) {
                    words[size / 4u] |= ((rest.x & 127u) | 128u) << (8u * (size & 3u));
                    rest = sar64(rest, 7u);
                    size++;
                }
                words[size / 4u] |= (rest.x & 127u) << (8u * (size & 3u));
                return Leb(bitcast<i32>(size + 1u), words[0], words[1], words[2]);
            }
            """, LibraryPart.Sar64, LibraryPart.Leb),

        new(LibraryPart.StickyShr64, """
            fn sticky_shr64(a: vec2<u32>, by: u32) -> vec2<u32> {
                if (by == 0u) { return a; }
                if (by >= 64u) { return vec2<u32>(select(0u, 1u, any(a != vec2<u32>(0u, 0u))), 0u); }
                let shifted = shr64(a, by);
                return vec2<u32>(shifted.x | select(0u, 1u, any(shl64(shifted, by) != a)), shifted.y);
            }
            """, LibraryPart.Shl64, LibraryPart.Shr64),

        new(LibraryPart.IsNan64, """
            fn is_nan64(a: vec2<u32>) -> bool {
                return (a.y & 0x7fffffffu) > 0x7ff00000u || ((a.y & 0x7fffffffu) == 0x7ff00000u && a.x != 0u);
            }
            """),

        new(LibraryPart.IsInf64, """
            fn is_inf64(a: vec2<u32>) -> bool {
                return (a.y & 0x7fffffffu) == 0x7ff00000u && a.x == 0u;
            }
            """),

        new(LibraryPart.IsZero64, """
            fn is_zero64(a: vec2<u32>) -> bool {
                return (a.y & 0x7fffffffu) == 0u && a.x == 0u;
            }
            """),

        new(LibraryPart.Quiet64, """
            fn quiet64(a: vec2<u32>) -> vec2<u32> {
                return vec2<u32>(a.x, a.y | 0x80000u);
            }
            """),

        new(LibraryPart.Unpacked, """
            struct Unpacked { exponent: i32, bits: vec2<u32> }
            """),

        new(LibraryPart.Unpack64, """
            fn unpack64(a: vec2<u32>) -> Unpacked {
                let field = (a.y >> 20u) & 2047u;
                let high = (a.y & 0xfffffu) | select(0u, 0x100000u, field != 0u);
                let zeros = clz64(vec2<u32>(a.x, high));
                return Unpacked(max(bitcast<i32>(field), 1i) + 11i - bitcast<i32>(zeros), shl64(vec2<u32>(a.x, high), zeros));
            }
            """, LibraryPart.Shl64, LibraryPart.Clz64, LibraryPart.Unpacked),

        new(LibraryPart.Pack64, """
            fn pack64(sign: u32, exponent: i32, bits: vec2<u32>) -> vec2<u32> {
                if (exponent >= 2047i) { return vec2<u32>(0u, sign | 0x7ff00000u); }
                var m = bits;
                var base = 0u;
                if (exponent <= 0i) { m = sticky_shr64(bits, bitcast<u32>(1i - exponent)); }
                else { base = bitcast<u32>(exponent - 1i) << 20u; }
                let rest = m.x & 2047u;
                let kept = shr64(m, 11u);
                let up = rest > 1024u || (rest == 1024u && (kept.x & 1u) != 0u);
                let rounded = add64(kept, vec2<u32>(select(0u, 1u, up), base));
                return vec2<u32>(rounded.x, rounded.y | sign);
            }
            """, LibraryPart.Add64, LibraryPart.Shr64, LibraryPart.StickyShr64),

        new(LibraryPart.AddF64, """
            fn add_f64(a: vec2<u32>, b: vec2<u32>) -> vec2<u32> {
                if (is_nan64(a)) { return quiet64(a); }
                if (is_nan64(b)) { return quiet64(b); }
                if (is_inf64(a)) { return select(a, vec2<u32>(0u, 0xfff80000u), is_inf64(b) && a.y != b.y); }
                if (is_inf64(b)) { return b; }
                if (is_zero64(b)) { return select(a, vec2<u32>(0u, a.y & b.y), is_zero64(a)); }
                if (is_zero64(a)) { return b; }
                var x = a;
                var y = b;
                if (ltu64(vec2<u32>(a.x, a.y & 0x7fffffffu), vec2<u32>(b.x, b.y & 0x7fffffffu))) {
                    x = b;
                    y = a;
                }
                let p = unpack64(x);
                let q = unpack64(y);
                let sign = x.y & 0x80000000u;
                let large = shr64(p.bits, 1u);
                let small = sticky_shr64(q.bits, bitcast<u32>(p.exponent - q.exponent) + 1u);
                var m = add64(large, small);
                if (((x.y ^ y.y) >> 31u) != 0u) { m = sub64(large, small); }
                if (m.x == 0u && m.y == 0u) { return vec2<u32>(0u, 0u); }
                let zeros = clz64(m);
                return pack64(sign, p.exponent + 1i - bitcast<i32>(zeros), shl64(m, zeros));
            }
            """, LibraryPart.Add64, LibraryPart.Sub64, LibraryPart.Shl64, LibraryPart.Shr64, LibraryPart.Ltu64, LibraryPart.Clz64, LibraryPart.StickyShr64, LibraryPart.IsNan64, LibraryPart.IsInf64, LibraryPart.IsZero64, LibraryPart.Quiet64, LibraryPart.Unpack64, LibraryPart.Pack64),

        new(LibraryPart.SubF64, """
            fn sub_f64(a: vec2<u32>, b: vec2<u32>) -> vec2<u32> {
                return add_f64(a, select(vec2<u32>(b.x, b.y ^ 0x80000000u), b, is_nan64(b)));
            }
            """, LibraryPart.IsNan64, LibraryPart.AddF64),

        new(LibraryPart.MulF64, """
            fn mul_f64(a: vec2<u32>, b: vec2<u32>) -> vec2<u32> {
                if (is_nan64(a)) { return quiet64(a); }
                if (is_nan64(b)) { return quiet64(b); }
                let sign = (a.y ^ b.y) & 0x80000000u;
                if (is_inf64(a) || is_inf64(b)) {
                    return select(vec2<u32>(0u, sign | 0x7ff00000u), vec2<u32>(0u, 0xfff80000u), is_zero64(a) || is_zero64(b));
                }
                if (is_zero64(a) || is_zero64(b)) { return vec2<u32>(0u, sign); }
                let p = unpack64(a);
                let q = unpack64(b);
                let ll = mul32(p.bits.x, q.bits.x);
                let lh = mul32(p.bits.x, q.bits.y);
                let hl = mul32(p.bits.y, q.bits.x);
                let middle = add64(add64(vec2<u32>(lh.x, 0u), vec2<u32>(hl.x, 0u)), vec2<u32>(ll.y, 0u));
                var high = add64(mul32(p.bits.y, q.bits.y), add64(add64(vec2<u32>(lh.y, 0u), vec2<u32>(hl.y, 0u)), vec2<u32>(middle.y, 0u)));
                var low = vec2<u32>(ll.x, middle.x);
                var exponent = p.exponent + q.exponent - 1022i;
                if ((high.y >> 31u) == 0u) {
                    high = shl64(high, 1u) | vec2<u32>(low.y >> 31u, 0u);
                    low = shl64(low, 1u);
                    exponent -= 1i;
                }
                if (any(low != vec2<u32>(0u, 0u))) { high.x |= 1u; }
                return pack64(sign, exponent, high);
            }
            """, LibraryPart.Add64, LibraryPart.Mul32, LibraryPart.Shl64, LibraryPart.IsNan64, LibraryPart.IsInf64, LibraryPart.IsZero64, LibraryPart.Quiet64, LibraryPart.Unpack64, LibraryPart.Pack64),

        new(LibraryPart.DivF64, """
            fn div_f64(a: vec2<u32>, b: vec2<u32>) -> vec2<u32> {
                if (is_nan64(a)) { return quiet64(a); }
                if (is_nan64(b)) { return quiet64(b); }
                let sign = (a.y ^ b.y) & 0x80000000u;
                if (is_inf64(a)) { return select(vec2<u32>(0u, sign | 0x7ff00000u), vec2<u32>(0u, 0xfff80000u), is_inf64(b)); }
                if (is_inf64(b)) { return vec2<u32>(0u, sign); }
                if (is_zero64(b)) { return select(vec2<u32>(0u, sign | 0x7ff00000u), vec2<u32>(0u, 0xfff80000u), is_zero64(a)); }
                if (is_zero64(a)) { return vec2<u32>(0u, sign); }
                let p = unpack64(a);
                let q = unpack64(b);
                let high = next_digit(shr64(p.bits, 1u), p.bits.x << 31u, q.bits);
                let low = next_digit(high.remainder, 0u, q.bits);
                var m = vec2<u32>(low.quotient.x, high.quotient.x);
                let zeros = clz64(m);
                m = shl64(m, zeros);
                if (any(low.remainder != vec2<u32>(0u, 0u))) { m.x |= 1u; }
                return pack64(sign, p.exponent - q.exponent + 1023i - bitcast<i32>(zeros), m);
            }
            """, LibraryPart.Shl64, LibraryPart.Shr64, LibraryPart.Clz64, LibraryPart.IsNan64, LibraryPart.IsInf64, LibraryPart.IsZero64, LibraryPart.Quiet64, LibraryPart.Unpack64, LibraryPart.Pack64, LibraryPart.NextDigit),

        new(LibraryPart.NextDigit, """
            // One step of a long division by 64 bits, of which the first is set (Knuth, The Art of Computer Programming 2, 4.3.1, algorithm D): the next 32
            // bits of the quotient. The guess is at most two too large.
            fn next_digit(r: vec2<u32>, next: u32, by: vec2<u32>) -> Quotient {
                var q = 0xffffffffu;
                if (r.y < by.y) { q = div32(r.y, r.x, by.y).x; }
                let first = mul32(q, by.y);
                let second = mul32(q, by.x);
                let middle = add64(first, vec2<u32>(second.y, 0u));
                let taken = vec2<u32>(second.x, middle.x);
                let rest = vec2<u32>(next, r.x);
                var left = sub64(rest, taken);
                var over = r.y - middle.y - select(0u, 1u, ltu64(rest, taken));
                if (over != 0u) {
                    q -= 1u;
                    left = add64(left, by);
                    over += select(0u, 1u, ltu64(left, by));
                    if (over != 0u) {
                        q -= 1u;
                        left = add64(left, by);
                    }
                }
                return Quotient(vec2<u32>(q, 0u), left);
            }
            """, LibraryPart.Add64, LibraryPart.Sub64, LibraryPart.Mul32, LibraryPart.Ltu64, LibraryPart.Quotient, LibraryPart.Div32),

        new(LibraryPart.EqF64, """
            fn eq_f64(a: vec2<u32>, b: vec2<u32>) -> bool {
                return !is_nan64(a) && !is_nan64(b) && (all(a == b) || (is_zero64(a) && is_zero64(b)));
            }
            """, LibraryPart.IsNan64, LibraryPart.IsZero64),

        new(LibraryPart.OrderF64, """
            fn order_f64(a: vec2<u32>) -> vec2<u32> {
                return select(vec2<u32>(a.x, a.y ^ 0x80000000u), sub64(vec2<u32>(0u, 0x80000000u), vec2<u32>(a.x, a.y & 0x7fffffffu)), (a.y >> 31u) != 0u);
            }
            """, LibraryPart.Sub64),

        new(LibraryPart.LtF64, """
            fn lt_f64(a: vec2<u32>, b: vec2<u32>) -> bool {
                return !is_nan64(a) && !is_nan64(b) && ltu64(order_f64(a), order_f64(b));
            }
            """, LibraryPart.Ltu64, LibraryPart.IsNan64, LibraryPart.OrderF64),

        new(LibraryPart.LeF64, """
            fn le_f64(a: vec2<u32>, b: vec2<u32>) -> bool {
                return !is_nan64(a) && !is_nan64(b) && !ltu64(order_f64(b), order_f64(a));
            }
            """, LibraryPart.Ltu64, LibraryPart.IsNan64, LibraryPart.OrderF64),

        new(LibraryPart.F64FromU64, """
            fn f64_from_u64(a: vec2<u32>) -> vec2<u32> {
                if (a.x == 0u && a.y == 0u) { return a; }
                let zeros = clz64(a);
                return pack64(0u, 1086i - bitcast<i32>(zeros), shl64(a, zeros));
            }
            """, LibraryPart.Shl64, LibraryPart.Clz64, LibraryPart.Pack64),

        new(LibraryPart.F64FromI64, """
            fn f64_from_i64(a: vec2<u32>) -> vec2<u32> {
                let result = f64_from_u64(negate_if(a, (a.y >> 31u) != 0u));
                return vec2<u32>(result.x, result.y | (a.y & 0x80000000u));
            }
            """, LibraryPart.NegateIf, LibraryPart.F64FromU64),

        new(LibraryPart.WholeF64, """
            fn whole_f64(a: vec2<u32>) -> vec2<u32> {
                let exponent = bitcast<i32>((a.y >> 20u) & 2047u) - 1023i;
                if (exponent < 0i) { return vec2<u32>(0u, 0u); }
                let bits = vec2<u32>(a.x, (a.y & 0xfffffu) | 0x100000u);
                if (exponent <= 52i) { return shr64(bits, bitcast<u32>(52i - exponent)); }
                return shl64(bits, bitcast<u32>(exponent - 52i));
            }
            """, LibraryPart.Shl64, LibraryPart.Shr64),

        new(LibraryPart.U64FromF64, """
            fn u64_from_f64(a: vec2<u32>) -> vec2<u32> {
                if (is_nan64(a) || (a.y >> 31u) != 0u) { return vec2<u32>(0u, 0u); }
                if (((a.y >> 20u) & 2047u) >= 1087u) { return vec2<u32>(0xffffffffu, 0xffffffffu); }
                return whole_f64(a);
            }
            """, LibraryPart.IsNan64, LibraryPart.WholeF64),

        new(LibraryPart.I64FromF64, """
            fn i64_from_f64(a: vec2<u32>) -> vec2<u32> {
                if (is_nan64(a)) { return vec2<u32>(0u, 0u); }
                let negative = (a.y >> 31u) != 0u;
                if (((a.y >> 20u) & 2047u) >= 1086u) { return limit_i64(negative); }
                return negate_if(whole_f64(a), negative);
            }
            """, LibraryPart.NegateIf, LibraryPart.LimitI64, LibraryPart.IsNan64, LibraryPart.WholeF64),

        new(LibraryPart.I32FromF64, """
            fn i32_from_f64(a: vec2<u32>) -> i32 {
                let whole = i64_from_f64(a);
                if (lts64(whole, vec2<u32>(0x80000000u, 0xffffffffu))) { return bitcast<i32>(0x80000000u); }
                if (lts64(vec2<u32>(0x7fffffffu, 0u), whole)) { return bitcast<i32>(0x7fffffffu); }
                return bitcast<i32>(whole.x);
            }
            """, LibraryPart.Lts64, LibraryPart.I64FromF64),

        new(LibraryPart.U32FromF64, """
            fn u32_from_f64(a: vec2<u32>) -> u32 {
                let whole = u64_from_f64(a);
                return select(whole.x, 0xffffffffu, whole.y != 0u);
            }
            """, LibraryPart.U64FromF64),

        new(LibraryPart.F64FromF32, """
            fn f64_from_f32(a: u32) -> vec2<u32> {
                let sign = a & 0x80000000u;
                let field = (a >> 23u) & 255u;
                let bits = a & 0x7fffffu;
                if (field == 255u) { return vec2<u32>(bits << 29u, sign | 0x7ff00000u | (bits >> 3u) | select(0u, 0x80000u, bits != 0u)); }
                if (field != 0u) { return vec2<u32>(bits << 29u, sign | ((field + 896u) << 20u) | (bits >> 3u)); }
                if (bits == 0u) { return vec2<u32>(0u, sign); }
                let zeros = countLeadingZeros(bits);
                return pack64(sign, 905i - bitcast<i32>(zeros), vec2<u32>(0u, bits << zeros));
            }
            """, LibraryPart.Pack64),

        new(LibraryPart.Pack32, """
            fn pack32(sign: u32, exponent: i32, bits: vec2<u32>) -> u32 {
                if (exponent >= 255i) { return sign | 0x7f800000u; }
                var m = bits;
                var base = 0u;
                if (exponent <= 0i) { m = sticky_shr64(bits, bitcast<u32>(1i - exponent)); }
                else { base = bitcast<u32>(exponent - 1i) << 23u; }
                let rest = (m.y & 255u) * 2u + select(0u, 1u, m.x != 0u);
                let kept = m.y >> 8u;
                let up = rest > 256u || (rest == 256u && (kept & 1u) != 0u);
                return sign | (base + kept + select(0u, 1u, up));
            }
            """, LibraryPart.StickyShr64),

        new(LibraryPart.F32FromF64, """
            fn f32_from_f64(a: vec2<u32>) -> u32 {
                let sign = a.y & 0x80000000u;
                if (is_nan64(a)) { return sign | 0x7fc00000u | ((a.y & 0x7ffffu) << 3u) | (a.x >> 29u); }
                if (is_inf64(a)) { return sign | 0x7f800000u; }
                if (is_zero64(a)) { return sign; }
                let p = unpack64(a);
                return pack32(sign, p.exponent - 896i, p.bits);
            }
            """, LibraryPart.IsNan64, LibraryPart.IsInf64, LibraryPart.IsZero64, LibraryPart.Unpack64, LibraryPart.Pack32),

        new(LibraryPart.F32FromU64, """
            fn f32_from_u64(a: vec2<u32>) -> u32 {
                if (a.x == 0u && a.y == 0u) { return 0u; }
                let zeros = clz64(a);
                return pack32(0u, 190i - bitcast<i32>(zeros), shl64(a, zeros));
            }
            """, LibraryPart.Shl64, LibraryPart.Clz64, LibraryPart.Pack32),

        new(LibraryPart.F32FromI64, """
            fn f32_from_i64(a: vec2<u32>) -> u32 {
                return f32_from_u64(negate_if(a, (a.y >> 31u) != 0u)) | (a.y & 0x80000000u);
            }
            """, LibraryPart.NegateIf, LibraryPart.F32FromU64),

        // Which owner a row belongs to, among rows of which the column says where each owner's begin, with their number after the last: the last
        // owner that does not begin after the row. An invocation's rows rise, so it goes on from where it was, in steps that double, and then
        // halves them (Bentley and Yao, "An almost optimal algorithm for unbounded searching", 1976).
        Reading(LibraryPart.OwnerOf, read => $$"""
            var<private> owner_at: u32;
            fn owner_of(column: u32, entries: u32, row: u32) -> u32 {
                let owners = entries - 1u;
                var low = owner_at;
                if (low >= owners || {{read("column + low")}} > row) { low = 0u; }
                var step = 1u;
                while (low + step < owners && {{read("column + low + step")}} <= row) {
                    low += step;
                    step = step * 2u;
                }
                while (step > 1u) {
                    step = step / 2u;
                    if (low + step < owners && {{read("column + low + step")}} <= row) { low += step; }
                }
                owner_at = low;
                return low;
            }
            """),
    ];
}

using System.Text;
using System.Text.RegularExpressions;

namespace Canopy.Compiler.WebGpu;

/// <summary>
/// The functions that WGSL lacks: 64-bit integers as pairs of 32-bit values, low first, and .NET's floating point as
/// integer arithmetic on its bits. A kernel gets only those it uses.
/// </summary>
static class WgslLibrary
{
    static readonly Regex Name = new(@"\bfn (\w+)|\bstruct (\w+)");
    static readonly Regex Word = new(@"\b[a-z]\w+\b", RegexOptions.IgnoreCase);

    static readonly IReadOnlyList<(string Name, string Text)> Parts =
        [.. Source.Replace("\r", "").Split(["\n\n"], StringSplitOptions.RemoveEmptyEntries).Select(part =>
        {
            var match = Name.Match(part);
            return (match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value, part.Trim('\n'));
        })];

    /// <summary>The library's functions that a text uses, and those that they use.</summary>
    public static string For(string text)
    {
        var used = new HashSet<string>();
        var waiting = new Stack<string>([text]);
        while (waiting.Count > 0)
        {
            var words = new HashSet<string>(Word.Matches(waiting.Pop()).Cast<Match>().Select(m => m.Value));
            foreach (var part in Parts)
                if (words.Contains(part.Name) && used.Add(part.Name))
                    waiting.Push(part.Text);
        }

        var result = new StringBuilder();
        foreach (var part in Parts)
            if (used.Contains(part.Name))
                result.Append(part.Text).Append('\n');
        return result.ToString();
    }

    // Functions are separated by empty lines.
    const string Source = """
        fn narrow_at(column: u32, size: u32, row: i32) -> u32 {
            let i = bitcast<u32>(row);
            if (i < size) { return heap[column + i]; }
            return 0u;
        }

        fn hash_word(hash: u32, word: u32) -> u32 {
            let mixed = (hash ^ word) * 0x9E3779B1u;
            return mixed ^ (mixed >> 15u);
        }

        fn is_sampled(row: i32) -> bool {
            var mixed = bitcast<u32>(row);
            mixed = (mixed ^ (mixed >> 16u)) * 0x85EBCA6Bu;
            mixed = (mixed ^ (mixed >> 13u)) * 0xC2B2AE35u;
            return ((mixed ^ (mixed >> 16u)) & 31u) == 0u;
        }

        fn next_of_set(next: u32, row: i32, is_unknown: bool, everything: i32) -> i32 {
            if (is_unknown) { return select(-1i, row + 1i, row + 1i < everything); }
            return bitcast<i32>(heap[next + bitcast<u32>(row)]);
        }

        fn bit_at(column: u32, size: u32, row: i32) -> bool {
            let i = bitcast<u32>(row);
            if (i / 32u < size) { return ((heap[column + i / 32u] >> (i & 31u)) & 1u) != 0u; }
            return false;
        }

        fn wide_at(column: u32, size: u32, row: i32) -> vec2<u32> {
            let i = bitcast<u32>(row);
            if (i < size / 2u) { return vec2<u32>(heap[column + 2u * i], heap[column + 2u * i + 1u]); }
            return vec2<u32>(0u, 0u);
        }

        fn byte_at(column: u32, size: u32, row: i32) -> u32 {
            let i = bitcast<u32>(row);
            if (i / 4u < size) { return (heap[column + i / 4u] >> (8u * (i & 3u))) & 255u; }
            return 0u;
        }

        fn widen(a: i32) -> vec2<u32> {
            return vec2<u32>(bitcast<u32>(a), bitcast<u32>(a >> 31u));
        }

        fn add64(a: vec2<u32>, b: vec2<u32>) -> vec2<u32> {
            let low = a.x + b.x;
            return vec2<u32>(low, a.y + b.y + select(0u, 1u, low < a.x));
        }

        fn sub64(a: vec2<u32>, b: vec2<u32>) -> vec2<u32> {
            return vec2<u32>(a.x - b.x, a.y - b.y - select(0u, 1u, a.x < b.x));
        }

        fn mul32(a: u32, b: u32) -> vec2<u32> {
            let ll = (a & 0xffffu) * (b & 0xffffu);
            let lh = (a & 0xffffu) * (b >> 16u);
            let hl = (a >> 16u) * (b & 0xffffu);
            let middle = (ll >> 16u) + (lh & 0xffffu) + (hl & 0xffffu);
            return vec2<u32>((ll & 0xffffu) | (middle << 16u), (a >> 16u) * (b >> 16u) + (lh >> 16u) + (hl >> 16u) + (middle >> 16u));
        }

        fn mul64(a: vec2<u32>, b: vec2<u32>) -> vec2<u32> {
            let low = mul32(a.x, b.x);
            return vec2<u32>(low.x, low.y + a.x * b.y + a.y * b.x);
        }

        fn shl64(a: vec2<u32>, by: u32) -> vec2<u32> {
            let s = by & 63u;
            if (s == 0u) { return a; }
            if (s >= 32u) { return vec2<u32>(0u, a.x << (s - 32u)); }
            return vec2<u32>(a.x << s, (a.y << s) | (a.x >> (32u - s)));
        }

        fn shr64(a: vec2<u32>, by: u32) -> vec2<u32> {
            let s = by & 63u;
            if (s == 0u) { return a; }
            if (s >= 32u) { return vec2<u32>(a.y >> (s - 32u), 0u); }
            return vec2<u32>((a.x >> s) | (a.y << (32u - s)), a.y >> s);
        }

        fn sar64(a: vec2<u32>, by: u32) -> vec2<u32> {
            let s = by & 63u;
            let high = bitcast<i32>(a.y);
            if (s == 0u) { return a; }
            if (s >= 32u) { return vec2<u32>(bitcast<u32>(high >> (s - 32u)), bitcast<u32>(high >> 31u)); }
            return vec2<u32>((a.x >> s) | (a.y << (32u - s)), bitcast<u32>(high >> s));
        }

        fn rotl32(a: u32, by: u32) -> u32 {
            let s = by & 31u;
            return (a << s) | (a >> ((32u - s) & 31u));
        }

        fn rotl64(a: vec2<u32>, by: u32) -> vec2<u32> {
            let s = by & 63u;
            return shl64(a, s) | select(shr64(a, 64u - s), vec2<u32>(0u, 0u), s == 0u);
        }

        fn ltu64(a: vec2<u32>, b: vec2<u32>) -> bool {
            // Written with || and &&, NVIDIA's compiler (driver 596.49) can get the second of two such comparisons wrong.
            return select(a.x < b.x, a.y < b.y, a.y != b.y);
        }

        fn lts64(a: vec2<u32>, b: vec2<u32>) -> bool {
            return select(a.x < b.x, bitcast<i32>(a.y) < bitcast<i32>(b.y), a.y != b.y);
        }

        fn clz64(a: vec2<u32>) -> u32 {
            return select(countLeadingZeros(a.y), 32u + countLeadingZeros(a.x), a.y == 0u);
        }

        fn ctz64(a: vec2<u32>) -> u32 {
            return select(countTrailingZeros(a.x), 32u + countTrailingZeros(a.y), a.x == 0u);
        }

        struct Quotient { quotient: vec2<u32>, remainder: vec2<u32> }

        fn divu64(a: vec2<u32>, b: vec2<u32>) -> Quotient {
            if (a.y == 0u && b.y == 0u) { return Quotient(vec2<u32>(a.x / b.x, 0u), vec2<u32>(a.x % b.x, 0u)); }
            var q = vec2<u32>(0u, 0u);
            var r = vec2<u32>(0u, 0u);
            var rest = a;
            for (var i = 0u; i < 64u; i++) {
                let carries = (r.y >> 31u) != 0u;
                r = vec2<u32>((r.x << 1u) | (rest.y >> 31u), (r.y << 1u) | (r.x >> 31u));
                rest = shl64(rest, 1u);
                q = shl64(q, 1u);
                if (carries || !ltu64(r, b)) {
                    r = sub64(r, b);
                    q.x = q.x | 1u;
                }
            }
            return Quotient(q, r);
        }

        fn negate_if(a: vec2<u32>, negative: bool) -> vec2<u32> {
            return select(a, sub64(vec2<u32>(0u, 0u), a), negative);
        }

        fn divs64(a: vec2<u32>, b: vec2<u32>) -> Quotient {
            let na = (a.y >> 31u) != 0u;
            let nb = (b.y >> 31u) != 0u;
            let result = divu64(negate_if(a, na), negate_if(b, nb));
            return Quotient(negate_if(result.quotient, na != nb), negate_if(result.remainder, na));
        }

        fn add_sat_i32(a: i32, b: i32) -> i32 {
            let sum = a + b;
            return select(sum, select(bitcast<i32>(0x7fffffffu), bitcast<i32>(0x80000000u), a < 0i), ((a ^ sum) & (b ^ sum)) < 0i);
        }

        fn sub_sat_i32(a: i32, b: i32) -> i32 {
            let difference = a - b;
            return select(difference, select(bitcast<i32>(0x7fffffffu), bitcast<i32>(0x80000000u), a < 0i), ((a ^ b) & (a ^ difference)) < 0i);
        }

        fn add_sat_u32(a: u32, b: u32) -> u32 {
            return select(a + b, 0xffffffffu, a + b < a);
        }

        fn sub_sat_u32(a: u32, b: u32) -> u32 {
            return select(a - b, 0u, a < b);
        }

        fn limit_i64(negative: bool) -> vec2<u32> {
            return select(vec2<u32>(0xffffffffu, 0x7fffffffu), vec2<u32>(0u, 0x80000000u), negative);
        }

        fn add_sat_i64(a: vec2<u32>, b: vec2<u32>) -> vec2<u32> {
            let sum = add64(a, b);
            return select(sum, limit_i64((a.y >> 31u) != 0u), (((a.y ^ sum.y) & (b.y ^ sum.y)) >> 31u) != 0u);
        }

        fn sub_sat_i64(a: vec2<u32>, b: vec2<u32>) -> vec2<u32> {
            let difference = sub64(a, b);
            return select(difference, limit_i64((a.y >> 31u) != 0u), (((a.y ^ b.y) & (a.y ^ difference.y)) >> 31u) != 0u);
        }

        fn add_sat_u64(a: vec2<u32>, b: vec2<u32>) -> vec2<u32> {
            let sum = add64(a, b);
            return select(sum, vec2<u32>(0xffffffffu, 0xffffffffu), ltu64(sum, a));
        }

        fn sub_sat_u64(a: vec2<u32>, b: vec2<u32>) -> vec2<u32> {
            return select(sub64(a, b), vec2<u32>(0u, 0u), ltu64(a, b));
        }

        struct Leb { size: i32, first: u32, second: u32, third: u32 }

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

        fn sticky_shr64(a: vec2<u32>, by: u32) -> vec2<u32> {
            if (by == 0u) { return a; }
            if (by >= 64u) { return vec2<u32>(select(0u, 1u, any(a != vec2<u32>(0u, 0u))), 0u); }
            let shifted = shr64(a, by);
            return vec2<u32>(shifted.x | select(0u, 1u, any(shl64(shifted, by) != a)), shifted.y);
        }

        fn is_nan64(a: vec2<u32>) -> bool {
            return (a.y & 0x7fffffffu) > 0x7ff00000u || ((a.y & 0x7fffffffu) == 0x7ff00000u && a.x != 0u);
        }

        fn is_inf64(a: vec2<u32>) -> bool {
            return (a.y & 0x7fffffffu) == 0x7ff00000u && a.x == 0u;
        }

        fn is_zero64(a: vec2<u32>) -> bool {
            return (a.y & 0x7fffffffu) == 0u && a.x == 0u;
        }

        fn quiet64(a: vec2<u32>) -> vec2<u32> {
            return vec2<u32>(a.x, a.y | 0x80000u);
        }

        struct Unpacked { exponent: i32, bits: vec2<u32> }

        fn unpack64(a: vec2<u32>) -> Unpacked {
            let field = (a.y >> 20u) & 2047u;
            let high = (a.y & 0xfffffu) | select(0u, 0x100000u, field != 0u);
            let zeros = clz64(vec2<u32>(a.x, high));
            return Unpacked(max(bitcast<i32>(field), 1i) + 11i - bitcast<i32>(zeros), shl64(vec2<u32>(a.x, high), zeros));
        }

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

        fn sub_f64(a: vec2<u32>, b: vec2<u32>) -> vec2<u32> {
            return add_f64(a, select(vec2<u32>(b.x, b.y ^ 0x80000000u), b, is_nan64(b)));
        }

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
            var r = p.bits;
            var m = vec2<u32>(0u, 0u);
            var carries = false;
            for (var i = 0u; i < 57u; i++) {
                m = shl64(m, 1u);
                if (carries || !ltu64(r, q.bits)) {
                    r = sub64(r, q.bits);
                    m.x |= 1u;
                }
                carries = (r.y >> 31u) != 0u;
                r = shl64(r, 1u);
            }
            let zeros = clz64(m);
            m = shl64(m, zeros);
            if (carries || any(r != vec2<u32>(0u, 0u))) { m.x |= 1u; }
            return pack64(sign, p.exponent - q.exponent + 1030i - bitcast<i32>(zeros), m);
        }

        fn eq_f64(a: vec2<u32>, b: vec2<u32>) -> bool {
            return !is_nan64(a) && !is_nan64(b) && (all(a == b) || (is_zero64(a) && is_zero64(b)));
        }

        fn order_f64(a: vec2<u32>) -> vec2<u32> {
            return select(vec2<u32>(a.x, a.y ^ 0x80000000u), sub64(vec2<u32>(0u, 0x80000000u), vec2<u32>(a.x, a.y & 0x7fffffffu)), (a.y >> 31u) != 0u);
        }

        fn lt_f64(a: vec2<u32>, b: vec2<u32>) -> bool {
            return !is_nan64(a) && !is_nan64(b) && ltu64(order_f64(a), order_f64(b));
        }

        fn le_f64(a: vec2<u32>, b: vec2<u32>) -> bool {
            return !is_nan64(a) && !is_nan64(b) && !ltu64(order_f64(b), order_f64(a));
        }

        fn f64_from_u64(a: vec2<u32>) -> vec2<u32> {
            if (a.x == 0u && a.y == 0u) { return a; }
            let zeros = clz64(a);
            return pack64(0u, 1086i - bitcast<i32>(zeros), shl64(a, zeros));
        }

        fn f64_from_i64(a: vec2<u32>) -> vec2<u32> {
            let result = f64_from_u64(negate_if(a, (a.y >> 31u) != 0u));
            return vec2<u32>(result.x, result.y | (a.y & 0x80000000u));
        }

        fn whole_f64(a: vec2<u32>) -> vec2<u32> {
            let exponent = bitcast<i32>((a.y >> 20u) & 2047u) - 1023i;
            if (exponent < 0i) { return vec2<u32>(0u, 0u); }
            let bits = vec2<u32>(a.x, (a.y & 0xfffffu) | 0x100000u);
            if (exponent <= 52i) { return shr64(bits, bitcast<u32>(52i - exponent)); }
            return shl64(bits, bitcast<u32>(exponent - 52i));
        }

        fn u64_from_f64(a: vec2<u32>) -> vec2<u32> {
            if (is_nan64(a) || (a.y >> 31u) != 0u) { return vec2<u32>(0u, 0u); }
            if (((a.y >> 20u) & 2047u) >= 1087u) { return vec2<u32>(0xffffffffu, 0xffffffffu); }
            return whole_f64(a);
        }

        fn i64_from_f64(a: vec2<u32>) -> vec2<u32> {
            if (is_nan64(a)) { return vec2<u32>(0u, 0u); }
            let negative = (a.y >> 31u) != 0u;
            if (((a.y >> 20u) & 2047u) >= 1086u) { return limit_i64(negative); }
            return negate_if(whole_f64(a), negative);
        }

        fn i32_from_f64(a: vec2<u32>) -> i32 {
            let whole = i64_from_f64(a);
            if (lts64(whole, vec2<u32>(0x80000000u, 0xffffffffu))) { return bitcast<i32>(0x80000000u); }
            if (lts64(vec2<u32>(0x7fffffffu, 0u), whole)) { return bitcast<i32>(0x7fffffffu); }
            return bitcast<i32>(whole.x);
        }

        fn u32_from_f64(a: vec2<u32>) -> u32 {
            let whole = u64_from_f64(a);
            return select(whole.x, 0xffffffffu, whole.y != 0u);
        }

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

        fn f32_from_f64(a: vec2<u32>) -> u32 {
            let sign = a.y & 0x80000000u;
            if (is_nan64(a)) { return sign | 0x7fc00000u | ((a.y & 0x7ffffu) << 3u) | (a.x >> 29u); }
            if (is_inf64(a)) { return sign | 0x7f800000u; }
            if (is_zero64(a)) { return sign; }
            let p = unpack64(a);
            return pack32(sign, p.exponent - 896i, p.bits);
        }

        fn f32_from_u64(a: vec2<u32>) -> u32 {
            if (a.x == 0u && a.y == 0u) { return 0u; }
            let zeros = clz64(a);
            return pack32(0u, 190i - bitcast<i32>(zeros), shl64(a, zeros));
        }

        fn f32_from_i64(a: vec2<u32>) -> u32 {
            return f32_from_u64(negate_if(a, (a.y >> 31u) != 0u)) | (a.y & 0x80000000u);
        }
        """;
}

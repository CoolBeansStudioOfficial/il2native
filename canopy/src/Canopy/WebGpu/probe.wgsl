@group(0) @binding(0) var<storage, read_write> heap: array<u32>;
@group(0) @binding(1) var<storage, read_write> state: array<u32>;
const slots = 21u;
fn widen(a: i32) -> vec2<u32> {
    return vec2<u32>(bitcast<u32>(a), bitcast<u32>(a >> 31u));
}
fn add64(a: vec2<u32>, b: vec2<u32>) -> vec2<u32> {
    let low = a.x + b.x;
    return vec2<u32>(low, a.y + b.y + select(0u, 1u, low < a.x));
}

@group(0) @binding(2) var<storage, read> script: array<u32>;
// What is carried to a row, or what one row does to it.
struct Carried { s: u32, a0: vec2<u32>, }
struct Map { s_0: u32, s_1: u32, a0_0: vec2<u32>, a0_1: vec2<u32>, }
fn pick_s(map_: Map, state_: u32) -> u32 {
    var map = map_;
    return select(map.s_0, map.s_1, state_ == 1u);
}
fn pick_a0(map_: Map, state_: u32) -> vec2<u32> {
    var map = map_;
    return select(map.a0_0, map.a0_1, state_ == 1u);
}
fn after(before: Carried, map: Map) -> Carried {
    var result: Carried;
    result.s = pick_s(map, before.s);
    result.a0 = add64(before.a0, pick_a0(map, before.s)); 
    return result;
}
fn both(first_: Map, second: Map) -> Map {
    var first = first_;
    var result: Map;
    { let s = first.s_0; result.s_0 = pick_s(second, s); result.a0_0 = add64(first.a0_0, pick_a0(second, s)); } { let s = first.s_1; result.s_1 = pick_s(second, s); result.a0_1 = add64(first.a0_1, pick_a0(second, s)); } 
    return result;
}
fn load_map(place: u32) -> Map {
    var result: Map;
    { let at = place + 0u * 3u; result.s_0 = heap[at]; result.a0_0 = vec2<u32>(heap[at + 1u], heap[at + 1u + 1u]); } { let at = place + 1u * 3u; result.s_1 = heap[at]; result.a0_1 = vec2<u32>(heap[at + 1u], heap[at + 1u + 1u]); } 
    return result;
}
fn nothing() -> Map {
    var result: Map;
    { result.s_0 = 0u; } { result.s_1 = 1u; } 
    return result;
}
var<private> c4: u32;
var<private> c10: u32;
var<private> c11: u32;
var<private> c12: u32;
fn find_columns() {
    c4 = state[slots + 8u];
    c10 = state[slots + 20u];
    c11 = state[slots + 22u];
    c12 = state[slots + 24u];
}
fn advance(i: i32, state_: u32) -> Carried {
    let s = bitcast<i32>(state_);
    let t0 = bitcast<i32>(heap[c10 + bitcast<u32>(i)]);
    let t1 = t0 >= 0i;
    let t2_ = 1i;
    let t2 = 0i == t2_;
    let t3 = select(0i, 1i, t2);
    let t4 = select(s, t3, t1);
    let t5 = t4 == 1i;
    let t6 = select(0i, 1i, t5);
    let t7 = bitcast<i32>(((heap[c4 + bitcast<u32>(i) / 4u] >> (8u * (bitcast<u32>(i) & 3u))) & 255u));
    let t8 = t7 == 1i;
    var t10: i32;
    if (t8) {
        t10 = 1i;
    } else {
        let t14 = t7 == 2i;
        let t16 = select(t6, 0i, t14);
        t10 = t16;
    }
    let t19 = t10 == 1i;
    let t20 = select(0i, 1i, t19);
    let t21 = (t20 * 1i);
    let t22 = (0i + t21);
    let t24 = t6 == 1i;
    let t25 = select(1i, 3i, t24);
    let t26 = widen(t25);
    return Carried(bitcast<u32>(t22), t26, );
}
fn rows_of(first: u32, rows: u32) -> Map {
    var map = nothing();
    for (var row = first; row < min(first + 4u, rows); row++) {
        { let step = advance(bitcast<i32>(row), map.s_0); map.s_0 = step.s; map.a0_0 = add64(map.a0_0, step.a0); } { let step = advance(bitcast<i32>(row), map.s_1); map.s_1 = step.s; map.a0_1 = add64(map.a0_1, step.a0); } 
    }
    return map;
}
var<workgroup> maps: array<Map, 256>;
fn finish(i: i32, state_: u32, total0: vec2<u32>, ) -> Carried {
    let s = bitcast<i32>(state_);
    let sum0 = total0;
    heap[c11 + bitcast<u32>(i)] = bitcast<u32>(i);
    heap[c12 + 2u * bitcast<u32>(i)] = sum0.x;
    heap[c12 + 2u * bitcast<u32>(i) + 1u] = sum0.y;
    let t2 = bitcast<i32>(heap[c10 + bitcast<u32>(i)]);
    let t3 = t2 >= 0i;
    let t4_ = 1i;
    let t4 = 0i == t4_;
    let t5 = select(0i, 1i, t4);
    let t6 = select(s, t5, t3);
    let t7 = t6 == 1i;
    let t8 = select(0i, 1i, t7);
    let t9 = bitcast<i32>(((heap[c4 + bitcast<u32>(i) / 4u] >> (8u * (bitcast<u32>(i) & 3u))) & 255u));
    let t10 = t9 == 1i;
    var t12: i32;
    if (t10) {
        t12 = 1i;
    } else {
        let t16 = t9 == 2i;
        let t18 = select(t8, 0i, t16);
        t12 = t18;
    }
    let t21 = t12 == 1i;
    let t22 = select(0i, 1i, t21);
    let t23 = (t22 * 1i);
    let t24 = (0i + t23);
    let t26 = t8 == 1i;
    let t27 = select(1i, 3i, t26);
    let t28 = widen(t27);
    return Carried(bitcast<u32>(t24), t28, );
}
var<workgroup> starts: array<Carried, 256>;
@compute @workgroup_size(256)
fn main(@builtin(workgroup_id) id: vec3<u32>, @builtin(local_invocation_index) member: u32) {
    find_columns();

    let group = id.y * 32768u + id.x;
    let rows = state[19];
    let first = (group * 256u + member) * 4u;
    maps[member] = rows_of(first, rows);
    workgroupBarrier();
    if (member == 0u) {
        let place = state[script[1]] + group * 3u;
        var carried: Carried;
        carried.s = heap[place];
        carried.a0 = vec2<u32>(heap[place + 1u], heap[place + 1u + 1u]); 
        for (var i = 0u; i < min((rows - min(rows, first) + 3u) / 4u, 256u); i++) {
            starts[i] = carried;
            carried = after(carried, maps[i]);
        }
    }
    workgroupBarrier();
    var carried = starts[member];
    for (var row = first; row < min(first + 4u, rows); row++) {
        let step = finish(bitcast<i32>(row), carried.s, carried.a0, );
        carried.s = step.s;
        carried.a0 = add64(carried.a0, step.a0); 
    }
}

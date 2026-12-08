using Il2Native.Runtime;

namespace System
{
    // il2native: a type at run time is its type id (the compiler numbers the types a program uses). typeof(X) and
    // GetType() give the one RuntimeType of an id; its handle's value is the id.
    public abstract partial class Type
    {
        internal static Type FromId(int id) => RuntimeType.FromId(id);
    }

    // (every instance is the one type object of an id, made by Make or ByRefOf through Immortal: Memory/ImmortalInstances.cs)
    [Il2Native.Runtime.ImmortalInstances]
    internal partial class RuntimeType
    {
        static RuntimeType?[] s_byId = new RuntimeType?[64];
        static int s_lock;

        // ([DeclaredEffects]: FromId and ByRefOf only fill this type's tables of immortal type objects, s_byId, s_byRef and
        // s_retired, which no code outside this file names; a table replaced by a bigger one is kept, and an entry once
        // set is never replaced)
        [Il2Native.Runtime.DeclaredEffects]
        internal static RuntimeType ByRefOf(int element)
        {
            while (Atomic.CompareExchange32(ref s_lock, 0, 1) != 0) { }
            try
            {
                var table = s_byRef;
                if ((uint)element >= (uint)table.Length)
                {
                    var bigger = new RuntimeType?[Math.Max(table.Length * 2, element + 1)];
                    for (int i = 0; i < table.Length; i++) bigger[i] = table[i];
                    s_byRef = table = bigger;
                }
                return table[element] ??= Immortal(new RuntimeType(element | Il2Native.Runtime.Meta.ByRef));
            }
            finally { Atomic.Store32(ref s_lock, 0); }
        }

        // (il2native's own: .NET's RuntimeType has only the parameterless constructor, so reflection does not list this one)
        [Il2Native.Runtime.NotReflected]
        private RuntimeType(int id) => _impl = new RuntimeTypeHandle((IntPtr)id);

        // a type's object lives as long as the program (the table keeps it): its count is made immortal, so no retain or
        // release changes it. (The compiler still counts RuntimeType values like any others: Memory/Immortals.cs's immortal
        // types are the entry method's one-off objects, not these. The tables are counted too, by every thread that makes a
        // type object: Type.FromId is a worker's root, Memory/LoweringCalls.cs)
        [Il2Native.Runtime.MakesImmortal]
        static RuntimeType Immortal(RuntimeType t) { Mem.StoreI32(Rt.AddressOf(t), -1); return t; }

        internal int TypeId => (int)_impl.Value;

        // by-ref types (Meta.ByRef), by element id
        static RuntimeType?[] s_byRef = [];

        [Il2Native.Runtime.DeclaredEffects]
        internal static RuntimeType FromId(int id)
        {
            if ((id & Il2Native.Runtime.Meta.ByRef) != 0) return ByRefOf(id & ~Il2Native.Runtime.Meta.ByRef);
            // (the table read where it is, without a count: a table replaced by a bigger one is kept, s_retired, so a
            // thread that read the old one reads valid memory, and its entries are in the new one)
            if ((uint)id < (uint)s_byId.Length && s_byId[id] is { } t) return t;
            return Make(id);
        }

        static RetiredTable? s_retired;
        sealed class RetiredTable(RuntimeType?[] table, RetiredTable? next) { readonly RuntimeType?[] _table = table; readonly RetiredTable? _next = next; }

        static RuntimeType Make(int id)
        {
            while (Atomic.CompareExchange32(ref s_lock, 0, 1) != 0) { }
            try
            {
                var table = s_byId;
                if ((uint)id >= (uint)table.Length)
                {
                    var bigger = new RuntimeType?[Math.Max(table.Length * 2, id + 1)];
                    for (int i = 0; i < table.Length; i++) bigger[i] = table[i];
                    s_retired = new RetiredTable(table, s_retired);
                    s_byId = table = bigger;
                }
                return table[id] ??= Preallocated(id) is var p && p != 0 ? Rt.Borrow<RuntimeType>(p) : Immortal(new RuntimeType(id));
            }
            finally { Atomic.Store32(ref s_lock, 0); }
        }

        // (E4b: the type objects the compiler laid out as data for the types typeof names, IlCompiler.RtPrealloc.cs: typeof(T)
        // is the object's address, and the first FromId of the id puts that same object in the table, so an id has one
        // object either way. Rt.PreallocatedTypes is the data's table, [count, then (id, address) pairs sorted by id], or 0
        // (IL2NATIVE_NO_RT_PREALLOC, or no such type); each object's count is -1, as Immortal's)
        static int Preallocated(int id)
        {
            int table = Rt.PreallocatedTypes();
            if (table == 0) return 0;
            int lo = 0, hi = Mem.LoadI32(table) - 1;
            while (lo <= hi)
            {
                int mid = (lo + hi) >>> 1, at = table + 4 + 8 * mid, k = Mem.LoadI32(at);
                if (k == id) return Mem.LoadI32(at + 4);
                if (k < id) lo = mid + 1; else hi = mid - 1;
            }
            return 0;
        }
    }
}

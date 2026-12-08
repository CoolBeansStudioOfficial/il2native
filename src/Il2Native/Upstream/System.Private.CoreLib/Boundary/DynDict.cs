// The generic dictionaries of shared canonical code (docs/design/SHIFT-4.md 2.1), after NativeAOT's generic dictionaries (dotnet/runtime
// src/coreclr/tools/aot/ILCompiler.Compiler/Compiler/DependencyAnalysis/GenericDictionaryNode.cs, DictionaryLayoutNode.cs; the lazy slot
// fill of System.Private.TypeLoader's GenericDictionaryCell; MIT, (c) .NET Foundation and Contributors): each canonical owner has a layout
// fixed at compile time (Lower/Dictionaries.cs: its slots, each a type expression of the spec language), and each instance the shared code
// runs for has a dictionary, an array of one exact type id per slot, made once and kept for the program's life. A shared method reads its
// dictionary at entry and each slot with one load; a slot not yet filled (-1) is evaluated here once, by the same DynTypes lookups the code
// called at every entry before (so the answers, the order made instances are interned in, and the exceptions are the same).
// il2native's code, written to that design.
using System;
using System.Runtime.CompilerServices;

namespace Il2Native.Runtime
{
    public static unsafe class DynDict
    {
        // A layout (the compiler's blob): [kind (0: a type's instance, 1: a generic method's or shared struct's record), owner (DynTypes' ownerDef
        // argument), slot count, cache (the node last found), the expression of each slot...].
        const int LKind = 0, LOwner = 4, LCount = 8, LCache = 12, LExprs = 16;
        // A node of the table: [key a, key b, layout, next, dictionary]. A dictionary: [node, slots...]; a slot is -1 until filled.
        const int NA = 0, NB = 4, NLayout = 8, NNext = 12, NDict = 16, NodeSize = 20;
        const int DSlots = 4;

        // The table: [mask, bucket heads...]. Readers take no lock: a node is complete before it is published (an atomic store), nodes never
        // change, and a larger table is made of new nodes over the same dictionaries.
        static int s_table, s_count, s_lock;

        static void Lock() { while (Atomic.CompareExchange32(ref s_lock, 0, 1) != 0) { } }
        static void Unlock() { Atomic.Store32(ref s_lock, 0); }

        static int Hash(int a, int b, int layout)
        {
            uint h = (uint)a * 0x9E3779B1u ^ (uint)b * 0x85EBCA77u ^ (uint)layout * 0xC2B2AE3Du;
            return (int)(h ^ (h >> 15));
        }

        /// <summary>The dictionary of the instance keyed (a, b) under a layout: a is the exact type id (an instance or static method of a
        /// template) or the context record (a generic method, a shared struct's method), b the exact id of `this` where a generic method's
        /// owner arguments come from it (-1 otherwise).</summary>
        public static int Of(int a, int b, int layout)
        {
            // (the node this layout found last: the one instance a loop calls the shared code for)
            int c = Atomic.Load32(ref *(int*)(layout + LCache));
            if (c != 0 && Mem.LoadI32(c + NA) == a && Mem.LoadI32(c + NB) == b) return Mem.LoadI32(c + NDict);
            int n = Find(Atomic.Load32(ref s_table), a, b, layout);
            if (n == 0) n = Add(a, b, layout);
            Atomic.Store32(ref *(int*)(layout + LCache), n);
            return Mem.LoadI32(n + NDict);
        }

        static int Find(int table, int a, int b, int layout)
        {
            if (table == 0) return 0;
            int mask = Mem.LoadI32(table);
            for (int n = Atomic.Load32(ref *(int*)(table + 4 + 4 * (Hash(a, b, layout) & mask))); n != 0; n = Mem.LoadI32(n + NNext))
                if (Mem.LoadI32(n + NA) == a && Mem.LoadI32(n + NB) == b && Mem.LoadI32(n + NLayout) == layout) return n;
            return 0;
        }

        static int Add(int a, int b, int layout)
        {
            Lock();
            try
            {
                int table = s_table;
                int n = Find(table, a, b, layout);
                if (n != 0) return n;
                int count = Mem.LoadI32(layout + LCount);
                int dict = Rt.Alloc(DSlots + 4 * count);
                for (int i = 0; i < count; i++) Mem.StoreI32(dict + DSlots + 4 * i, -1);
                if (table == 0 || s_count >= Mem.LoadI32(table) + 1) table = Grow(table);
                n = Rt.Alloc(NodeSize);
                Mem.StoreI32(n + NA, a); Mem.StoreI32(n + NB, b); Mem.StoreI32(n + NLayout, layout); Mem.StoreI32(n + NDict, dict);
                Mem.StoreI32(dict, n);
                int head = table + 4 + 4 * (Hash(a, b, layout) & Mem.LoadI32(table));
                Mem.StoreI32(n + NNext, Mem.LoadI32(head));
                Atomic.Store32(ref *(int*)head, n);
                s_count++;
                return n;
            }
            finally { Unlock(); }
        }

        /// <summary>A table twice the size (16 buckets at first), of new nodes over the same dictionaries, published whole.</summary>
        static int Grow(int old)
        {
            int buckets = old == 0 ? 16 : 2 * (Mem.LoadI32(old) + 1);
            int t = Rt.Alloc(4 + 4 * buckets);
            Mem.StoreI32(t, buckets - 1);
            for (int i = 0; i < buckets; i++) Mem.StoreI32(t + 4 + 4 * i, 0);
            if (old != 0)
                for (int i = 0, ob = Mem.LoadI32(old) + 1; i < ob; i++)
                    for (int o = Mem.LoadI32(old + 4 + 4 * i); o != 0; o = Mem.LoadI32(o + NNext))
                    {
                        int a = Mem.LoadI32(o + NA), b = Mem.LoadI32(o + NB), layout = Mem.LoadI32(o + NLayout), dict = Mem.LoadI32(o + NDict);
                        int n = Rt.Alloc(NodeSize);
                        Mem.StoreI32(n + NA, a); Mem.StoreI32(n + NB, b); Mem.StoreI32(n + NLayout, layout); Mem.StoreI32(n + NDict, dict);
                        int head = t + 4 + 4 * (Hash(a, b, layout) & (buckets - 1));
                        Mem.StoreI32(n + NNext, Mem.LoadI32(head));
                        Mem.StoreI32(head, n);
                    }
            Atomic.Store32(ref s_table, t);
            return t;
        }

        /// <summary>Fills a slot (the first time an instance's shared code reads it): the exact id of the slot's expression over the
        /// instance's arguments. `o` is what the lookups took before: `this` of an instance method whose type arguments come from it, else null.</summary>
        public static int Fill(int dict, int slot, object? o)
        {
            int n = Mem.LoadI32(dict), layout = Mem.LoadI32(n + NLayout);
            int owner = Mem.LoadI32(layout + LOwner), expr = Mem.LoadI32(layout + LExprs + 4 * slot);
            int id = Mem.LoadI32(layout + LKind) == 0
                ? DynTypes.LookupOn(Mem.LoadI32(n + NA), owner, expr)
                : DynTypes.LookupGM(o, Mem.LoadI32(n + NA), owner, expr);
            Atomic.Store32(ref *(int*)(dict + DSlots + 4 * slot), id);
            return id;
        }
    }
}

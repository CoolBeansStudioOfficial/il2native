// Generic instances made at run time over reference types the compiler could not name (MakeGenericType of Repo<> over a type found by name):
// NativeAOT's shared canonical code, with the type loader's part (System.Private.TypeLoader TypeBuilder.cs, EETypeCreator.cs, MIT, dotnet/runtime)
// reduced to what this runtime keeps in a type: an id. The compiler made Repo<__Canon> (the template) as an ordinary class whose objects have a
// hidden word with the id of their exact type; here a new id above the program's own (DynTypes.Base) is made for each instance, interned so that
// equal instances share one id, and it records the instance's definition, template and arguments. What a table says of a type (size, flags,
// destroy, casts) is the template's; its name, arguments, base and interfaces come from the record and the definition's supertype expressions
// (the compiler's spec blob: Lower/CanonicalSpecs.cs), evaluated over the arguments. docs/SPEC.md 6.6.
using System;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Il2Wasm.Runtime
{
    /// <summary>The target of a delegate over a static method of a made instance, and of the reflection call of one: the instance, as the stub that sets the context reads it.</summary>
    // (every instance is the one context object of a made instance or a generic method's record, a -1 stored at its making:
    // Memory/ImmortalInstances.cs)
    [ImmortalInstances]
    public sealed class DynContext
    {
        internal readonly int Tid;
        internal DynContext(int tid) { Tid = tid; }
    }

    public static unsafe class DynTypes
    {
        /// <summary>The compiler's table: [static type count, __Canon's id, count, (definition id, template id, hidden word offset, plain statics size, reference statics size, has a static constructor)...], then the specs
        /// (count, then per definition: id, parameter count, variance blob, base expression, interface count, interface expressions).</summary>
        [Intrinsic] public static extern int Info();
        /// <summary>The id of the object's exact type: its header's, or a canonical template's hidden word.</summary>
        [Intrinsic] public static extern int ExactTypeId(object o);

        /// <summary>An operation of shared canonical code that needs the exact type arguments (not lowered yet).</summary>
        public static void Unsupported(string op) => throw new PlatformNotSupportedException("shared generic code: " + op + " not supported yet");

        public static int Base => Mem.LoadI32(Info());
        public static int CanonId => Mem.LoadI32(Info() + 4);

        // The records: s_table is raw memory of record addresses; a record is [definition, template (-1: none), argument count, name (0: not made),
        // interfaces blob (0), base id (-2: not made), variance blob (0: not looked for), arguments...].
        static int s_table, s_capacity, s_count, s_lock;
        const int RDef = 0, RTemplate = 4, RCount = 8, RName = 12, RIfaces = 16, RBase = 20, RStatic0 = 24, RStatic1 = 28, RInit = 32, RFixed = 36;

        public static bool IsDynamic(int id) => id >= Base && (id & 0x40000000) == 0 && id - Base < s_count;

        static int Rec(int id) => Mem.LoadI32(s_table + 4 * (id - Base));

        static void Lock() { while (Atomic.CompareExchange32(ref s_lock, 0, 1) != 0) { } }
        static void Unlock() { Atomic.Store32(ref s_lock, 0); }

        /// <summary>The template a canonical instance of the definition is made from (-1: the definition has none, as an interface).</summary>
        /// <summary>The template an instance of the definition over these arguments is made from: the canonical form whose concrete arguments are equal and whose __Canon
        /// positions are reference types (-1: none).</summary>
        public static int TemplateFor(int def, int[] args)
        {
            int info = Info(), n = Mem.LoadI32(info + 8), canon = CanonId;
            for (int i = 0; i < n; i++)
            {
                if (Mem.LoadI32(info + 12 + 32 * i) != def) continue;
                int t = Mem.LoadI32(info + 16 + 32 * i), ga = TypeInfo.GenericArgs(t);
                if (Mem.LoadI32(ga) != args.Length) continue;
                bool fits = true;
                for (int k = 0; k < args.Length && fits; k++)
                {
                    int ta = Mem.LoadI32(ga + 4 + 4 * k);
                    if (ta == canon) fits = (TypeInfo.Flags(args[k]) & 1) == 0 && (TypeInfo.Flags2(args[k]) & 32) == 0;
                    else fits = ta == args[k];
                }
                if (fits) return t;
            }
            return -1;
        }

        public static int TemplateOf(int def)
        {
            int info = Info(), n = Mem.LoadI32(info + 8);
            for (int i = 0; i < n; i++) if (Mem.LoadI32(info + 12 + 32 * i) == def) return Mem.LoadI32(info + 16 + 32 * i);
            return -1;
        }

        /// <summary>The id of a template's hidden word's offset.</summary>
        public static int HiddenOffset(int template)
        {
            int info = Info(), n = Mem.LoadI32(info + 8);
            for (int i = 0; i < n; i++) if (Mem.LoadI32(info + 16 + 32 * i) == template) return Mem.LoadI32(info + 20 + 32 * i);
            return -1;
        }

        static int SpecOf(int def)
        {
            int info = Info(), n = Mem.LoadI32(info + 8);
            int p = info + 12 + 32 * n;
            int count = Mem.LoadI32(p);
            p += 4;
            for (int i = 0; i < count; i++)
            {
                if (Mem.LoadI32(p) == def) return p;
                p = SkipSpec(p);
            }
            return 0;
        }

        static int SkipSpec(int p)
        {
            p += 12; // (id, parameter count, variance blob)
            p = SkipExpr(p);
            int ni = Mem.LoadI32(p);
            p += 4;
            for (int i = 0; i < ni; i++) p = SkipExpr(p);
            return p;
        }

        // An expression: 0 parameter [index], 1 constant [id], 2 instance [definition id, count, expressions...], 3 array of [expression], 4 none.
        static int SkipExpr(int p)
        {
            int tag = Mem.LoadI32(p);
            p += 4;
            switch (tag)
            {
                case 0: case 1: case 5: return p + 4;
                case 2: { p += 4; int n = Mem.LoadI32(p); p += 4; for (int i = 0; i < n; i++) p = SkipExpr(p); return p; }
                case 3: return SkipExpr(p);
                default: return p;
            }
        }

        /// <summary>The id an expression has over the arguments (-1: none, a type that cannot be made); p moves past it.</summary>
        static int Eval(ref int p, int[] args, int[]? margs = null)
        {
            int tag = Mem.LoadI32(p);
            p += 4;
            switch (tag)
            {
                case 0: { int i = Mem.LoadI32(p); p += 4; return args[i]; }
                case 5: { int i = Mem.LoadI32(p); p += 4; return margs != null && i < margs.Length ? margs[i] : -1; }
                case 1: { int id = Mem.LoadI32(p); p += 4; return id; }
                case 2:
                {
                    int def = Mem.LoadI32(p), n = Mem.LoadI32(p + 4);
                    p += 8;
                    var a = new int[n];
                    for (int i = 0; i < n; i++) a[i] = Eval(ref p, args, margs);
                    for (int i = 0; i < n; i++) if (a[i] < 0) return -1;
                    return Intern(def, a, true);
                }
                case 3:
                {
                    int e = Eval(ref p, args, margs);
                    return e < 0 ? -1 : TypeInfo.ArrayOf(e);
                }
                default: return -1;
            }
        }

        /// <summary>The id of the instance of a definition over the arguments: the program's own type when it makes one, else a record made here
        /// (once). With `create` false, -1 where no instance is there and none may be made.</summary>
        public static int Intern(int def, int[] args, bool create, bool metadataOnly = false)
        {
            // (an instance the program makes)
            int t = TypeInfo.Instances(), n = Mem.LoadI32(t), p = t + 4;
            for (int i = 0; i < n; i++)
            {
                int d = Mem.LoadI32(p), inst = Mem.LoadI32(p + 4), c = Mem.LoadI32(p + 8);
                if (d == def && c == args.Length)
                {
                    bool same = true;
                    for (int k = 0; k < c && same; k++) same = Mem.LoadI32(p + 12 + 4 * k) == args[k];
                    if (same) return inst;
                }
                p += 12 + 4 * c;
            }
            Lock();
            try
            {
                for (int i = 0; i < s_count; i++)
                {
                    int r = Mem.LoadI32(s_table + 4 * i);
                    if (Mem.LoadI32(r + RDef) != def || Mem.LoadI32(r + RCount) != args.Length) continue;
                    bool same = true;
                    for (int k = 0; k < args.Length && same; k++) same = Mem.LoadI32(r + RFixed + 4 * k) == args[k];
                    if (same) return Base + i;
                }
                int template = def == ArrayDef ? ArrayTemplateFor(args[0]) : TemplateFor(def, args);
                if (def == ArrayDef && template < 0) return -1;
                if (template < 0 && SpecOf(def) == 0 && (TypeInfo.Flags(def) & 8) == 0 && !metadataOnly) return -1;
                for (int k = 0; k < args.Length; k++) if (args[k] < 0) return -1;
                if (!create) return -1;
                int rec = Rt.Alloc(RFixed + 4 * args.Length);
                Mem.StoreI32(rec + RDef, def); Mem.StoreI32(rec + RTemplate, template); Mem.StoreI32(rec + RCount, args.Length);
                Mem.StoreI32(rec + RName, 0); Mem.StoreI32(rec + RIfaces, 0); Mem.StoreI32(rec + RBase, -2);
                Mem.StoreI32(rec + RStatic0, 0); Mem.StoreI32(rec + RStatic1, 0); Mem.StoreI32(rec + RInit, 0);
                for (int k = 0; k < args.Length; k++) Mem.StoreI32(rec + RFixed + 4 * k, args[k]);
                if (s_count == s_capacity)
                {
                    int cap = s_capacity == 0 ? 16 : s_capacity * 2;
                    int bigger = Rt.Alloc(4 * cap);
                    for (int i = 0; i < s_count; i++) Mem.StoreI32(bigger + 4 * i, Mem.LoadI32(s_table + 4 * i));
                    s_table = bigger; s_capacity = cap;
                }
                Mem.StoreI32(s_table + 4 * s_count, rec);
                s_count++;
                return Base + s_count - 1;
            }
            finally { Unlock(); }
        }

        /// <summary>MakeGenericType's answer for a definition and arguments the program has no instance of: a made instance, or null when the
        /// definition has no shared code or an argument is a value type (NativeAOT's PlatformNotSupportedException for that).</summary>
        public static int MakeGeneric(int def, int[] args)
        {
            if (TemplateOf(def) < 0) return -1;
            if (TemplateFor(def, args) < 0)
                for (int k = 0; k < args.Length; k++)
                    if ((TypeInfo.Flags(args[k]) & 1) != 0 || (TypeInfo.Flags2(args[k]) & 32) != 0)
                        throw new PlatformNotSupportedException("il2wasm: " + TypeInfo.FullName(def) + " over the value type " + TypeInfo.FullName(args[k]) + " is not a type the program makes (no code exists for it)");
            return Intern(def, args, true);
        }

        /// <summary>Whether the object (of a canonical template) is an instance of the type: its exact type is assignable to it.</summary>
        public static bool IsInstance(object o, int target) => TypeInfo.IsAssignable(target, ExactTypeId(o));

        /// <summary>The type a member found on a made instance is declared by: the member's record names the template (or a template base), the made instance
        /// (or its base) is the type it belongs to.</summary>
        public static Type AsDeclaring(Type declaring, Type? reflected)
        {
            if (!Rt.CanonOn() || reflected is not RuntimeType rr || declaring is not RuntimeType rd || !IsDynamic(rr.TypeId)) return declaring;
            for (int x = rr.TypeId; x >= 0; x = TypeInfo.BaseId(x))
                if (x == rd.TypeId || IsDynamic(x) && Forward(x) == rd.TypeId) return TypeInfo.Type(x);
            return declaring;
        }

        /// <summary>A member's type as a made instance has it: the generic parameters of the member's declaring definition are the instance's arguments, and a made generic
        /// method's own are the arguments it was made with, in the type itself and inside the types built over them (ICollection&lt;T&gt;, Func&lt;!!0, bool&gt;[]).</summary>
        public static Type InContext(Type t, MemberInfo? member)
        {
            if (!Rt.CanonOn() || t is not RuntimeType) return t;
            int[]? made = (member as RuntimeMethodInfo)?.MadeArguments, owner = null;
            if (member?.ReflectedType is RuntimeType refl && IsDynamic(refl.TypeId) && AsDeclaring(member.DeclaringType!, refl) is RuntimeType d && IsDynamic(d.TypeId))
            {
                int args = TypeInfo.GenericArgs(d.TypeId), n = Mem.LoadI32(args);
                owner = new int[n];
                for (int i = 0; i < n; i++) owner[i] = Mem.LoadI32(args + 4 + 4 * i);
            }
            if (made == null && owner == null) return t;
            return SubstParams(t, owner, made);
        }

        /// <summary>A type with the generic parameters of a made instance's definition (owner) and of a made generic method (made) replaced by their arguments, as far as the resulting
        /// type can be made (otherwise the type itself: the member then reads as over its parameters).</summary>
        static Type SubstParams(Type t, int[]? owner, int[]? made)
        {
            if (t is not RuntimeType rt) return t;
            int gp = TypeInfo.GenericParam(rt.TypeId);
            if (gp >= 0)
            {
                int pos = gp & 0xFFFF;
                if (TypeInfo.GenericParamMethod(rt.TypeId) != 0) return made != null && pos < made.Length ? TypeInfo.Type(made[pos]) : t;
                return owner != null && pos < owner.Length ? TypeInfo.Type(owner[pos]) : t;
            }
            try
            {
                if (rt.HasElementType)
                {
                    var e = rt.GetElementType()!;
                    var se = SubstParams(e, owner, made);
                    if (ReferenceEquals(e, se)) return t;
                    return rt.IsByRef ? se.MakeByRefType() : rt.IsPointer ? se.MakePointerType() : rt.IsSZArray ? se.MakeArrayType() : se.MakeArrayType(rt.GetArrayRank());
                }
                if (rt.IsGenericType && !rt.IsGenericTypeDefinition)
                {
                    var args = rt.GetGenericArguments();
                    var sub = new Type[args.Length];
                    bool changed = false;
                    for (int i = 0; i < args.Length; i++) { sub[i] = SubstParams(args[i], owner, made); changed |= !ReferenceEquals(sub[i], args[i]); }
                    return changed ? rt.GetGenericTypeDefinition().MakeGenericType(sub) : t;
                }
            }
            catch (PlatformNotSupportedException)
            {
                // (the program makes no instance and the definition has no shared code: the type as metadata alone, which has a name and arguments and no objects)
                if (rt.IsGenericType && !rt.IsGenericTypeDefinition && !rt.HasElementType && MetadataOnlyInstance(rt, owner, made) is { } md) return md;
            }
            return t;
        }

        static Type? MetadataOnlyInstance(RuntimeType rt, int[]? owner, int[]? made)
        {
            var args = rt.GetGenericArguments();
            var ids = new int[args.Length];
            for (int i = 0; i < args.Length; i++)
            {
                if (SubstParams(args[i], owner, made) is not RuntimeType a) return null;
                ids[i] = a.TypeId;
            }
            int def = DefOf(rt.TypeId);
            if (def < 0) return null;
            int id = Intern(def, ids, true, true);
            return id < 0 ? null : TypeInfo.Type(id);
        }

        // ---- the lookups of template code (Lower/CanonicalLookups.cs): a type that depends on the instance's type arguments, at run time

        /// <summary>The definition an id is an instance of (-1: not one).</summary>
        static int DefOf(int id)
        {
            if (IsDynamic(id)) return Mem.LoadI32(Rec(id) + RDef);
            int t = TypeInfo.Instances(), n = Mem.LoadI32(t), p = t + 4;
            for (int i = 0; i < n; i++)
            {
                if (Mem.LoadI32(p + 4) == id) return Mem.LoadI32(p);
                p += 12 + 4 * Mem.LoadI32(p + 8);
            }
            return -1;
        }

        /// <summary>The id of a type expression (the spec language) over the arguments of the instance `o` is of, seen as an instance of `ownerDef` (the
        /// definition of the method's own type: the object's exact type or the base of it that is one).</summary>
        public static int Lookup(object o, int ownerDef, int expr)
        {
            for (int x = ExactTypeId(o); x >= 0; x = TypeInfo.BaseId(x))
            {
                if (DefOf(x) != ownerDef) continue;
                int ga = TypeInfo.GenericArgs(x), n = Mem.LoadI32(ga);
                var args = new int[n];
                for (int i = 0; i < n; i++) args[i] = Mem.LoadI32(ga + 4 + 4 * i);
                int p = expr, id = Eval(ref p, args);
                if (id < 0) throw new PlatformNotSupportedException("shared generic code: a type over a value-type argument is not supported");
                return id;
            }
            throw new PlatformNotSupportedException("shared generic code: the type arguments of " + TypeInfo.FullName(ExactTypeId(o)) + " are not known");
        }

        // ---- statics: a made instance has statics of its own (NativeAOT's per-instantiation static bases), made when first needed

        /// <summary>Runs the static constructor of a template for an instance (the compiler's: sets the instance as the context the constructor's lookups read).</summary>
        [Intrinsic] static extern void RunCctor(int template, int tid);
        /// <summary>The statics block of an instance the program makes itself (the compiler's: its static initializer has run).</summary>
        [Intrinsic] static extern int ProgramStatics(int tid, int kind);
        /// <summary>The calling thread block of thread statics of an instance the program makes itself (the compiler's; 0: none).</summary>
        [Intrinsic] static extern int ProgramThreadStatics(int tid);
        /// <summary>The initialization protocol of ordinary static constructors (Lower/Statics.cs, Threads.cs: rt.cctor_enter and rt.cctor_exit) over a state word:
        /// InitEnter 1: this thread runs it; 0: done, this thread's own, or waiting would close a cycle; 2: it failed before.</summary>
        [Intrinsic] static extern int InitEnter(int flag);
        [Intrinsic] static extern void InitExit(int flag);
        /// <summary>Sets the context global a static method of a template reads at entry (the compiler's).</summary>
        [Intrinsic] static extern void SetCtx(int tid);

        /// <summary>The instance a context object names, as the context of the static method a reflection thunk calls.</summary>
        public static void SetContext(object? context) { if (context is DynContext c) SetCtx(c.Tid); }

        /// <summary>The id a delegate's target (the context object of the instance it was made for) names.</summary>
        public static int ContextOf(object? context) => context is DynContext c ? c.Tid : -1;

        /// <summary>The one context object of a made instance (immortal, as a Type's object is): what the delegate of a static method of the instance holds as its target
        /// (Delegate.Target hides it: the instantiating stub's own state), and what the thunk of a reflection call is given.</summary>
        public static object ContextFor(int tid)
        {
            Lock();
            try
            {
                int i = tid - Base;
                if (s_contexts == null || i >= s_contexts.Length)
                {
                    var bigger = new object?[Math.Max(16, Math.Max(i + 1, s_contexts == null ? 0 : s_contexts.Length * 2))];
                    if (s_contexts != null) for (int k = 0; k < s_contexts.Length; k++) bigger[k] = s_contexts[k];
                    s_contexts = bigger;
                }
                var o = s_contexts[i];
                if (o == null)
                {
                    var c = new DynContext(tid);
                    Mem.StoreI32(Rt.AddressOf(c), -1);
                    s_contexts[i] = o = c;
                }
                return o;
            }
            finally { Unlock(); }
        }

        static object?[]? s_contexts;

        static int[]? s_ctxValues;
        static object?[]? s_ctxObjects;
        static int s_ctxCount;

        /// <summary>The one context object of a context value: an instance id (a type's context) or the address of a generic method's record. What a delegate over a static
        /// method of shared code holds as its target, and a fat function pointer's record holds as its value.</summary>
        public static object ContextObject(int value)
        {
            Lock();
            try
            {
                for (int i = 0; i < s_ctxCount; i++) if (s_ctxValues![i] == value) return s_ctxObjects![i]!;
                if (s_ctxValues == null || s_ctxCount == s_ctxValues.Length)
                {
                    int cap = s_ctxValues == null ? 16 : s_ctxValues.Length * 2;
                    var nv = new int[cap]; var no = new object?[cap];
                    for (int k = 0; k < s_ctxCount; k++) { nv[k] = s_ctxValues![k]; no[k] = s_ctxObjects![k]; }
                    s_ctxValues = nv; s_ctxObjects = no;
                }
                var c = new DynContext(value);
                Mem.StoreI32(Rt.AddressOf(c), -1);
                s_ctxValues[s_ctxCount] = value; s_ctxObjects![s_ctxCount] = c;
                s_ctxCount++;
                return c;
            }
            finally { Unlock(); }
        }

        // ---- fat function pointers (NativeAOT's: a pointer to {function, context} with a tag the calli sites test): `&Next` of a made instance's static method

        static int[]? s_fat;
        static int s_fatCount;

        /// <summary>The function pointer of a static method of a made instance: the address of a record {function, instance} with the high bit set (calli sites that see it set
        /// the context and call the function). The same instance and function give the same pointer.</summary>
        public static int FatPointer(int fn, int tid)
        {
            Lock();
            try
            {
                for (int i = 0; i < s_fatCount; i++) if (s_fat![3 * i] == fn && s_fat[3 * i + 1] == tid) return s_fat[3 * i + 2] | int.MinValue;
                if (s_fat == null || 3 * s_fatCount >= s_fat.Length)
                {
                    var bigger = new int[s_fat == null ? 24 : s_fat.Length * 2];
                    if (s_fat != null) for (int k = 0; k < s_fat.Length; k++) bigger[k] = s_fat[k];
                    s_fat = bigger;
                }
                int rec = Rt.Alloc(8);
                Mem.StoreI32(rec, fn); Mem.StoreI32(rec + 4, tid);
                s_fat[3 * s_fatCount] = fn; s_fat[3 * s_fatCount + 1] = tid; s_fat[3 * s_fatCount + 2] = rec;
                s_fatCount++;
                return rec | int.MinValue;
            }
            finally { Unlock(); }
        }

        /// <summary>What the IR holds in place of the target of a delegate over a static method of shared code (lowering stores the instance's context): a value no analysis knows.</summary>
        public static object? TargetPlaceholder() => s_contexts == null ? null : s_contexts[0];

        /// <summary>The address of a static field of a made instance, for the reflection thunk of the field: in the instance's own block of statics (made, and its static
        /// constructor run, as the first access of the field would).</summary>
        public static int StaticFieldAddress(object? context, int offset, int kind)
        {
            if (context is not DynContext c) throw new PlatformNotSupportedException("shared generic code: a static field of a generic type read without the instance it belongs to");
            return StaticBase(c.Tid, kind) + offset;
        }

        /// <summary>Whether a member recorded as declared by `declaringId` is declared by the type reflected (a made instance declares what its template does).</summary>
        public static bool Declares(int declaringId, int reflectedId) => declaringId == reflectedId || Rt.CanonOn() && IsDynamic(reflectedId) && Forward(reflectedId) == declaringId;

        /// <summary>The target a reflection call of a static method gets: the Type of the made instance that declares it.</summary>
        public static object? StaticTarget(Type? declaring, Type? reflected)
        {
            if (!Rt.CanonOn() || reflected is not RuntimeType rr || declaring is not RuntimeType rd) return null;
            var d = AsDeclaring(rd, rr);
            return d is RuntimeType dr && IsDynamic(dr.TypeId) ? ContextFor(dr.TypeId) : null;
        }
        [Intrinsic] static extern void InitFail(int flag);

        static int TemplateRow(int template)
        {
            int info = Info(), n = Mem.LoadI32(info + 8);
            for (int i = 0; i < n; i++) if (Mem.LoadI32(info + 16 + 32 * i) == template) return info + 12 + 32 * i;
            return 0;
        }

        /// <summary>The statics of a made instance exist and its static constructor has run (a static access, a static call and a new object of it ask).</summary>
        public static void EnsureStatics(int tid)
        {
            if (!IsDynamic(tid)) return;
            int r = Rec(tid), flag = r + RInit;
            if (Mem.LoadI32(flag) == -1) return;
            int state = InitEnter(flag);
            if (state == 2) throw new TypeInitializationException(TypeInfo.FullName(tid), null);
            if (state != 1) return;
            try
            {
                int template = Mem.LoadI32(r + RTemplate), row = TemplateRow(template);
                if (row != 0)
                {
                    int plain = Mem.LoadI32(row + 12), refs = Mem.LoadI32(row + 16);
                    if (plain > 0) { int b = Rt.Alloc(plain); Mem.Fill(b, 0, plain); Mem.StoreI32(r + RStatic0, b); }
                    if (refs > 0) { int b = Rt.Alloc(refs); Mem.Fill(b, 0, refs); Mem.StoreI32(r + RStatic1, b); }
                    if (Mem.LoadI32(row + 20) != 0) RunCctor(template, tid);
                }
            }
            catch { InitFail(flag); throw; }
            InitExit(flag);
        }

        /// <summary>The block of statics (0 plain, 1 references) of an instance: a made one's own, or the program's for an instance it makes.</summary>
        public static int StaticBase(int tid, int kind)
        {
            if (kind >= 2) return ThreadStaticBase(tid, kind);
            if (!IsDynamic(tid))
            {
                int pb = ProgramStatics(tid, kind);
                if (pb == 0) throw new PlatformNotSupportedException("shared generic code: the statics of " + TypeInfo.FullName(tid) + " have no shared code");
                return pb;
            }
            EnsureStatics(tid);
            int b = Mem.LoadI32(Rec(tid) + (kind == 0 ? RStatic0 : RStatic1));
            if (b == 0) throw new PlatformNotSupportedException("shared generic code: the statics of " + TypeInfo.FullName(tid) + " have no shared code");
            return b;
        }

        /// <summary>The calling thread own block of thread statics (kind 2 plain, 3 references) of a made instance: made on the thread first use, zeroed (the
        /// static constructor ran once, for the first thread, as .NET). The references in it are not released when the thread ends.</summary>
        public static int ThreadStaticBase(int tid, int kind)
        {
            if (!IsDynamic(tid))
            {
                int pa = ProgramThreadStatics(tid);
                if (pa == 0) throw new PlatformNotSupportedException("shared generic code: thread statics of " + TypeInfo.FullName(tid) + " have no shared code");
                return pa;
            }
            EnsureStatics(tid);
            int key = tid * 2 + (kind - 2);
            for (int p = s_threadBlocks; p != 0; p = Mem.LoadI32(p)) if (Mem.LoadI32(p + 4) == key) return Mem.LoadI32(p + 8);
            int row = TemplateRow(Mem.LoadI32(Rec(tid) + RTemplate));
            int size = row == 0 ? 0 : Mem.LoadI32(row + (kind == 2 ? 24 : 28));
            if (size <= 0) throw new PlatformNotSupportedException("shared generic code: the thread statics of " + TypeInfo.FullName(tid) + " have no shared code (row " + row + " kind " + kind + " size " + size + ")");
            int b = Rt.Alloc(size);
            Mem.Fill(b, 0, size);
            int node = Rt.Alloc(12);
            Mem.StoreI32(node, s_threadBlocks); Mem.StoreI32(node + 4, key); Mem.StoreI32(node + 8, b);
            s_threadBlocks = node;
            return b;
        }
        [ThreadStatic] static int s_threadBlocks;
        /// <summary>The release of the references of a template's thread-static block (the compiler's: each reference field loaded, zeroed and released).</summary>
        [Intrinsic] static extern void ReleaseDynBlock(int template, int block);

        /// <summary>A thread ends: the blocks of thread statics it made for made instances are released (their references) and freed.</summary>
        public static void ReleaseThreadBlocks()
        {
            int p = s_threadBlocks;
            s_threadBlocks = 0;
            while (p != 0)
            {
                int next = Mem.LoadI32(p), tid = Mem.LoadI32(p + 4) >> 1, b = Mem.LoadI32(p + 8);
                int template = Mem.LoadI32(Rec(tid) + RTemplate), row = TemplateRow(template);
                ReleaseDynBlock(template, b);
                Rt.Free(b, Mem.LoadI32(row + 28));
                Rt.Free(p, 12);
                p = next;
            }
        }



        /// <summary>Lookup for a static method of a template: the context is an instance id, not an object.</summary>
        public static int LookupOn(int exact, int ownerDef, int expr)
        {
            for (int x = exact; x >= 0; x = TypeInfo.BaseId(x))
            {
                if (DefOf(x) != ownerDef) continue;
                int ga = TypeInfo.GenericArgs(x), n = Mem.LoadI32(ga);
                var args = new int[n];
                for (int i = 0; i < n; i++) args[i] = Mem.LoadI32(ga + 4 + 4 * i);
                int p = expr, id = Eval(ref p, args);
                if (id < 0) throw new PlatformNotSupportedException("shared generic code: a type over a value-type argument is not supported");
                return id;
            }
            throw new PlatformNotSupportedException("shared generic code: the type arguments of " + TypeInfo.FullName(exact) + " are not known");
        }

        // ---- generic methods over type arguments (the hidden context: NativeAOT's generic method dictionary): a record {owner instance, count, up to three argument ids}

        static int[]? s_mrec;
        static int s_mrecCount;

        /// <summary>The interned record of a generic method's instantiation (and, for a static method of a made instance, the instance: -1 otherwise); its address is what
        /// the caller leaves in the context global.</summary>
        public static int MethodContext(int owner, int n, int a, int b, int c, int more)
        {
            Lock();
            try
            {
                for (int i = 0; i < s_mrecCount; i++)
                {
                    int r = s_mrec![i];
                    if (Mem.LoadI32(r) == owner && Mem.LoadI32(r + 4) == n && Mem.LoadI32(r + 8) == a && Mem.LoadI32(r + 12) == b && Mem.LoadI32(r + 16) == c && Mem.LoadI32(r + 20) == more) return r;
                }
                if (s_mrec == null || s_mrecCount == s_mrec.Length)
                {
                    var bigger = new int[s_mrec == null ? 16 : s_mrec.Length * 2];
                    if (s_mrec != null) for (int k = 0; k < s_mrec.Length; k++) bigger[k] = s_mrec[k];
                    s_mrec = bigger;
                }
                int rec = Rt.Alloc(24);
                Mem.StoreI32(rec, owner); Mem.StoreI32(rec + 4, n); Mem.StoreI32(rec + 8, a); Mem.StoreI32(rec + 12, b); Mem.StoreI32(rec + 16, c); Mem.StoreI32(rec + 20, more);
                s_mrec[s_mrecCount++] = rec;
                return rec;
            }
            finally { Unlock(); }
        }

        /// <summary>The id of a type expression inside a generic method over type arguments: the method's own parameters from its context record, the type parameters of its
        /// definition (ownerDef, -1 when it has none) from `o` (an instance method) or the record's instance (a static one).</summary>
        public static int LookupGM(object? o, int rec, int ownerDef, int expr)
        {
            int n = Mem.LoadI32(rec + 4);
            var margs = new int[n];
            for (int i = 0; i < n; i++)
            {
                int chunk = rec;
                for (int k = i / 3; k > 0; k--) chunk = Mem.LoadI32(chunk + 20);
                margs[i] = Mem.LoadI32(chunk + 8 + 4 * (i % 3));
            }
            var args = new int[0];
            if (ownerDef == -3) args = margs; // (a shared generic struct's method: the record holds the struct's own arguments)
            else if (ownerDef <= -100)
            {
                // (a generic method of a shared generic struct: the struct's arguments, -100 - ownerDef of them, then the method's)
                int k = -100 - ownerDef;
                args = new int[k]; for (int i = 0; i < k; i++) args[i] = margs[i];
                var mm = new int[margs.Length - k]; for (int i = 0; i < mm.Length; i++) mm[i] = margs[k + i];
                margs = mm;
            }
            else if (ownerDef >= 0)
            {
                int exact = o != null ? ExactTypeId(o) : Mem.LoadI32(rec);
                bool found = false;
                for (int x = exact; x >= 0 && !found; x = TypeInfo.BaseId(x))
                {
                    if (DefOf(x) != ownerDef) continue;
                    int ga = TypeInfo.GenericArgs(x), m = Mem.LoadI32(ga);
                    args = new int[m];
                    for (int i = 0; i < m; i++) args[i] = Mem.LoadI32(ga + 4 + 4 * i);
                    found = true;
                }
                if (!found) throw new PlatformNotSupportedException("shared generic code: the type arguments of the instance a generic method runs for are not known");
            }
            int p = expr, id = Eval(ref p, args, margs);
            if (id < 0) throw new PlatformNotSupportedException("shared generic code: a type over a value-type argument is not supported");
            return id;
        }

        /// <summary>Puts the context a made generic method's body reads in the global (a reflection call of it: the instantiation, and for a static method of a made
        /// instance the instance).</summary>
        public static void SetMethodContext(int owner, int[] args)
        {
            int total = args.Length, more = 0;
            int chunks = total == 0 ? 1 : (total + 2) / 3;
            for (int k = chunks - 1; k >= 0; k--)
            {
                int a = 3 * k < total ? args[3 * k] : -1, b = 3 * k + 1 < total ? args[3 * k + 1] : -1, c = 3 * k + 2 < total ? args[3 * k + 2] : -1;
                more = MethodContext(k == 0 ? owner : -1, k == 0 ? total : total - 3 * k, a, b, c, more);
            }
            SetCtx(more);
        }

        /// <summary>The id of the canonical-argument id (__Canon): what the compiler's generic instance entry of a method made for any reference arguments names.</summary>
        public static int CanonTypeId => CanonId;

        // ---- arrays of made instances (and of reference types the program makes no arrays of): the template is the program's array of __Canon; an object's exact array type is
        // a word after its elements (16 + 4 * length), so the header id, dispatch, destroy and the element copies are the template's

        /// <summary>The reserved definition of an array record.</summary>
        const int ArrayDef = -2;

        /// <summary>The program's array of __Canon: the template every made array type shares.</summary>
        public static int CanonArrayId => TypeInfo.ArrayOf(CanonId);

        /// <summary>The id of the one-dimensional array of a type: the program's own, or (a reference type: the shared canonical array) a made one. -1: none.</summary>
        public static int ArrayFor(int elem)
        {
            int a = IsDynamic(elem) ? -1 : TypeInfo.ArrayOf(elem);
            if (a >= 0 || !Rt.CanonOn() || elem < 0) return a;
            if ((TypeInfo.Flags2(elem) & 32) != 0 || (TypeInfo.Flags(elem) & 4) != 0 && TypeInfo.Rank(elem) != 1) return -1;
            // (a value type: only a made instance of a shared generic struct, whose template has a program array: Entry<__Canon,int>[])
            if (ArrayTemplateFor(elem) < 0) return -1;
            return Intern(ArrayDef, new[] { elem }, true);
        }

        /// <summary>The program's array type every array of this element shares: __Canon[] for a reference type, the array of the struct template for a made struct (-1: none).</summary>
        static int ArrayTemplateFor(int elem)
        {
            if (IsDynamic(elem))
            {
                int t = Forward(elem);
                if ((TypeInfo.Flags(t) & 1) != 0) return TypeInfo.ArrayOf(t);
                return CanonArrayId;
            }
            return (TypeInfo.Flags(elem) & 1) != 0 ? -1 : CanonArrayId;
        }

        /// <summary>A new array of a made array type (its exact id after its elements).</summary>
        public static int NewDynArray(int length, int arrayId)
        {
            if (length < 0) ThrowHelpers.Overflow();
            int es = ElementSizeOf(arrayId);
            long total = 16L + (long)es * length + 4;
            if (total > 0x7FFF0000L) ThrowHelpers.OutOfMemory();
            int a = Rt.AllocObject((int)total, Forward(arrayId));
            Mem.StoreI32(a + 12, length);
            Mem.StoreI32(a + 16 + es * length, arrayId);
            return a;
        }

        /// <summary>The size of an element of a made array type: a reference's, or its struct template's.</summary>
        static int ElementSizeOf(int arrayId)
        {
            int el = TypeInfo.ElementId(Forward(arrayId));
            return (TypeInfo.Flags(el) & 1) != 0 ? TypeInfo.Size(el) : 4;
        }

        /// <summary>The header id a made type's objects have: the template's.</summary>
        public static int HeaderId(int id) => IsDynamic(id) ? Forward(id) : id;

        /// <summary>A store of the object `val` into the made array `arr`: its element type is the exact one.</summary>
        public static void ArrayStore(int arr, int val)
        {
            int exact = Mem.LoadI32(arr + 16 + 4 * Mem.LoadI32(arr + 12));
            int elem = TypeInfo.ElementId(exact);
            if (!TypeInfo.IsAssignable(elem, ExactTypeId(Rt.Borrow<object>(val)))) throw new ArrayTypeMismatchException();
        }

        /// <summary>A copy of a made array (its elements counted).</summary>
        public static int CloneArray(object source)
        {
            int exact = ExactTypeId(source);
            int len = ((Array)source).Length;
            int copy = NewDynArray(len, exact);
            Il2WasmArrays.CopyElements((Array)source, 0, Rt.Borrow<Array>(copy), 0, len, ElementSizeOf(exact));
            return copy;
        }

        /// <summary>The target of a delegate over an instance generic method of shared code: the real target and the instantiation's context record (NativeAOT's instantiating stub holds
        /// the dictionary beside the target).</summary>
        public sealed class DynClosure
        {
            internal readonly object? Target;
            internal readonly int Ctx;
            internal DynClosure(object? target, int ctx) { Target = target; Ctx = ctx; }
        }

        public static object MakeClosure(object? target, int ctx) => new DynClosure(target, ctx);
        public static int ClosureTarget(object closure) => Rt.AddressOf(((DynClosure)closure).Target);
        public static int ClosureContext(object closure) => ((DynClosure)closure).Ctx;

        /// <summary>A delegate's target as the program sees it: a closure's own target, nothing for a made instance's context.</summary>
        public static object? VisibleTarget(object? t) => t is DynClosure c ? c.Target : t is DynContext ? null : t;

        /// <summary>Whether two delegates' targets are the same: a closure is its target and its context.</summary>
        public static bool SameTarget(object? x, object? y)
        {
            if (x is DynClosure cx) return y is DynClosure cy && Rt.AddressOf(cx.Target) == Rt.AddressOf(cy.Target) && cx.Ctx == cy.Ctx;
            if (y is DynClosure) return false;
            return Rt.AddressOf(x) == Rt.AddressOf(y);
        }

        public static int TargetHash(object? t) => t == null ? 0 : t is DynClosure c ? (c.Target == null ? 0 : System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(c.Target)) ^ c.Ctx : System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(t);

        /// <summary>The instance a static generic method of a made type runs for (-1: no instance: an instance method takes it from its object, a method of a plain type has none).</summary>
        public static int StaticOwnerId(Type declaring, Type? reflected, bool isStatic)
            => isStatic && StaticTarget(declaring, reflected) is DynContext c ? c.Tid : -1;

        /// <summary>The cast that failed, as a cast throws it.</summary>
        public static void CastFailed(object o, int target)
            => throw new System.InvalidCastException("Unable to cast object of type '" + TypeInfo.FullName(ExactTypeId(o)) + "' to type '" + TypeInfo.FullName(target) + "'.");

        /// <summary>A new object of the exact type: the program's own type, or a made instance (its template's header id and its own hidden word).</summary>
        public static int Allocate(int tid)
        {
            int header = IsDynamic(tid) ? Forward(tid) : tid;

            EnsureStatics(tid);
            int o = Rt.AllocObject(TypeInfo.Size(tid), header);
            if (header != tid) Mem.StoreI32(o + HiddenOffset(header), tid);
            return o;
        }

        /// <summary>A new array of a reference element type: the array type the program has for it.</summary>
        public static int NewRefArray(int length, int elementId)
        {
            int at = ArrayFor(elementId);
            if (at < 0) throw new PlatformNotSupportedException("shared generic code: an array of " + TypeInfo.FullName(elementId) + " is not a type the program makes (no code exists for it)");
            return IsDynamic(at) ? NewDynArray(length, at) : Rt.AllocArray(length, (TypeInfo.Flags(elementId) & 1) != 0 ? TypeInfo.Size(elementId) : 4, at);
        }

        /// <summary>The definition of a made instance (-1: not one).</summary>
        public static int DefinitionOf(int id) => IsDynamic(id) ? Mem.LoadI32(Rec(id) + RDef) : -1;

        // ---- what the tables answer for an id above the program's own (the compiler's table functions call these)

        static int NameOf(int r, string s, int slot = 0)
        {
            int at = r + (slot == 0 ? RName : RIfaces + 0);
            if (slot == 0 && Mem.LoadI32(at) != 0) return Mem.LoadI32(at);
            int addr = Rt.AddressOf(s);
            Mem.StoreI32(addr, -1); // (a name lives as long as the program, as a literal does)
            if (slot == 0) Mem.StoreI32(at, addr);
            return addr;
        }

        /// <summary>The interfaces of a made array: the template array's, those over __Canon made over the element.</summary>
        static int ArrayInterfaces(int r)
        {
            int b = Mem.LoadI32(r + RIfaces);
            if (b != 0) return b;
            int elem = Mem.LoadI32(r + RFixed), tmpl = Mem.LoadI32(r + RTemplate);
            int tb = TypeInfo.Interfaces(tmpl), n = Mem.LoadI32(tb);
            var ids = new int[n];
            int k = 0;
            for (int i = 0; i < n; i++)
            {
                int it = Mem.LoadI32(tb + 4 + 4 * i), ga = TypeInfo.GenericArgs(it);
                if (Mem.LoadI32(ga) == 1 && Mem.LoadI32(ga + 4) == CanonId)
                {
                    int made = Intern(DefOf(it), new[] { elem }, true);
                    if (made >= 0) ids[k++] = made;
                }
                else ids[k++] = it;
            }
            var list = new int[k];
            for (int i = 0; i < k; i++) list[i] = ids[i];
            b = Blob(list);
            Mem.StoreI32(r + RIfaces, b);
            return b;
        }

        /// <summary>The program's id whose table entry is this instance's, for the kinds the template (or the definition) answers.</summary>
        public static int Forward(int id)
        {
            if (!IsDynamic(id)) return 0;
            int r = Rec(id), tm = Mem.LoadI32(r + RTemplate);
            return tm >= 0 ? tm : Mem.LoadI32(r + RDef);
        }

        static int[] ArgsOf(int r)
        {
            int n = Mem.LoadI32(r + RCount);
            var a = new int[n];
            for (int i = 0; i < n; i++) a[i] = Mem.LoadI32(r + RFixed + 4 * i);
            return a;
        }

        static int Blob(int[] ids)
        {
            int b = Rt.Alloc(4 + 4 * ids.Length);
            Mem.StoreI32(b, ids.Length);
            for (int i = 0; i < ids.Length; i++) Mem.StoreI32(b + 4 + 4 * i, ids[i]);
            return b;
        }

        /// <summary>A kind's answer (the compiler's numbers: 0 name, 1 base, 2 interfaces, 3 generic arguments, 4 variance, 5 flags2).</summary>
        public static int Entry(int kind, int id)
        {
            if (!IsDynamic(id)) return 0;
            int r = Rec(id), def = Mem.LoadI32(r + RDef);
            switch (kind)
            {
                case 0 when def == ArrayDef: return NameOf(r, TypeInfo.FullName(Mem.LoadI32(r + RFixed)) + "[]");
                case 6: return def == ArrayDef ? NameOf(r + 0, TypeInfo.Name(Mem.LoadI32(r + RFixed)) + "[]", 1) : Rt.AddressOf(TypeInfo.Name(Forward(id)));
                case 7: return def == ArrayDef ? Mem.LoadI32(r + RFixed) : TypeInfo.ElementId(Forward(id));
                case 8: return def == ArrayDef ? Rt.AddressOf(TypeInfo.Namespace(Mem.LoadI32(r + RFixed))) : Rt.AddressOf(TypeInfo.Namespace(Forward(id)));
                case 9: return IsDynamic(id) ? Intern(ArrayDef, new[] { id }, true) : -1;
                case 2 when def == ArrayDef: return ArrayInterfaces(r);
                case 0:
                {
                    int name = Mem.LoadI32(r + RName);
                    if (name != 0) return name;
                    string s = TypeInfo.FullName(def); if (s.IndexOf('[') >= 0) s = s.Substring(0, s.IndexOf('[')); s += "[";
                    int n = Mem.LoadI32(r + RCount);
                    for (int i = 0; i < n; i++) s += (i == 0 ? "" : ",") + TypeInfo.FullName(Mem.LoadI32(r + RFixed + 4 * i));
                    s += "]";
                    int addr = Rt.AddressOf(s);
                    Mem.StoreI32(addr, -1); // (a name lives as long as the program, as a literal does)
                    Mem.StoreI32(r + RName, addr);
                    return addr;
                }
                case 1 when def == ArrayDef: return TypeInfo.BaseId(Forward(id));
                case 1:
                {
                    int b = Mem.LoadI32(r + RBase);
                    if (b != -2) return b;
                    int spec = SpecOf(def);
                    b = -1;
                    if (spec != 0)
                    {
                        int p = spec + 12;
                        b = Eval(ref p, ArgsOf(r));
                    }
                    Mem.StoreI32(r + RBase, b);
                    return b;
                }
                case 2:
                {
                    int b = Mem.LoadI32(r + RIfaces);
                    if (b != 0) return b;
                    int spec = SpecOf(def);
                    var ids = new int[0];
                    if (spec != 0)
                    {
                        int p = SkipExpr(spec + 12);
                        int ni = Mem.LoadI32(p);
                        p += 4;
                        var args = ArgsOf(r);
                        var list = new int[ni];
                        int k = 0;
                        for (int i = 0; i < ni; i++) { int x = Eval(ref p, args); if (x >= 0) list[k++] = x; }
                        ids = new int[k];
                        for (int i = 0; i < k; i++) ids[i] = list[i];
                    }
                    b = Blob(ids);
                    Mem.StoreI32(r + RIfaces, b);
                    return b;
                }
                case 3: return def == ArrayDef ? Blob(new int[0]) : Blob(ArgsOf(r));
                case 4:
                {
                    int spec = SpecOf(def);
                    return spec == 0 ? 0 : Mem.LoadI32(spec + 8);
                }
                default: // flags2: an instance (not the definition), whatever the definition says
                    return def == ArrayDef ? TypeInfo.Flags2(Forward(id)) : (TypeInfo.Flags2(Forward(id)) & ~64) | 4;
            }
        }
    }
}

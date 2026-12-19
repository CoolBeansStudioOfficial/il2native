using System;
using System.Runtime.CompilerServices;

namespace Il2Native.Runtime
{
    /// <summary>What the compiler knows of a type at run time, by type id (the compiler's TypeInfo.cs emits the
    /// tables a program reaches), for reflection's runtime half.</summary>
    internal static unsafe class TypeInfo
    {
        [Intrinsic] public static extern string FullName(int id);
        /// <summary>o.GetType().ToString() without the Type object (the compiler's IL/Lower/TypeNameIdiom.cs): the name of the object's
        /// exact type; a null o throws NullReferenceException, as GetType does.</summary>
        public static string ObjectTypeName(object o) => FullName(Rt.TypeId(o));
        [Intrinsic] public static extern string Name(int id);
        [Intrinsic] public static extern string Namespace(int id);
        /// <summary>1 value type, 2 enum, 4 array, 8 interface, 16 generic, 32 primitive.</summary>
        [Intrinsic] public static extern int Flags(int id);
        /// <summary>1 holds counted references (in its fields or elements), 2 ref struct, 4 generic instance, 8 nested, 16 delegate, 32 pointer,
        /// 64 generic definition, 128 Nullable, 256 unmanaged function pointer, 512 immortal-instance class (Memory/ImmortalInstances.cs).</summary>
        [Intrinsic] public static extern int Flags2(int id);
        [Intrinsic] public static extern int BaseId(int id);
        [Intrinsic] public static extern int ElementId(int id);
        /// <summary>The index of the type's assembly (0: the program's).</summary>
        [Intrinsic] public static extern int AssemblyOf(int id);
        /// <summary>A generic parameter's position, its GenericParameterAttributes above bit 16; -1 for other types.</summary>
        [Intrinsic] public static extern int GenericParam(int id);
        /// <summary>A generic parameter's constraint types (an id list).</summary>
        [Intrinsic] public static extern int GenericConstraints(int id);
        /// <summary>A method's generic parameter: its method's reflection record entry (0 when not reflected).</summary>
        [Intrinsic] public static extern int GenericParamMethod(int id);
        /// <summary>The assembly table: [count, full name...] (string addresses).</summary>
        [Intrinsic] public static extern int AssemblyNames();
        /// <summary>The same table, with the attribute rows used by reflection.</summary>
        [Intrinsic] public static extern int AssemblyAttributeRows();
        [Intrinsic] public static extern int AssemblyAttributeFactoryRows();
        [Intrinsic] public static extern int AssemblyAttributeDataRows();
        /// <summary>The manifest resources: [count, (assembly name, resource name, offset, length, packed length)...]
        /// (string addresses; where the bytes are in their segment: ResourceInit).</summary>
        [Intrinsic] public static extern int ManifestResources();
        /// <summary>A resource's bytes as they are kept (packed, or not when the entry's two lengths are equal): `length`
        /// bytes of their segment from `offset`, to dst.</summary>
        [Intrinsic] public static extern void ResourceInit(int dst, int offset, int length);
        /// <summary>Packed bytes at src expanded into dst..end.</summary>
        [Intrinsic] public static extern void ResourceUnpack(int src, int dst, int end);
        [Intrinsic] public static extern int DeclaringId(int id);
        [Intrinsic] public static extern int Rank(int id);
        /// <summary>System.Reflection.TypeAttributes.</summary>
        [Intrinsic] public static extern int Attributes(int id);
        /// <summary>Mono's element kind (CorElementType).</summary>
        [Intrinsic] public static extern int CorElementType(int id);
        /// <summary>A value type's size; an object's instance size.</summary>
        [Intrinsic] public static extern int Size(int id);
        /// <summary>Where a box of the value type keeps its data.</summary>
        [Intrinsic] public static extern int BoxOffset(int id);
        /// <summary>The value types whose Equals and GetHashCode compare their fields one by one: [count, (type id, plan)...]
        /// ascending by id, where plan is [count, (kind, offset, size, type id, value offset)...] from the start of the value.</summary>
        [Intrinsic] public static extern int FieldPlans();
        /// <summary>An enum's table: [count, flags, size, unsigned], then (value: i64, name) per member, by unsigned value.</summary>
        [Intrinsic] public static extern int EnumInfo(int id);
        /// <summary>[count, ids...]</summary>
        [Intrinsic] public static extern int GenericArgs(int id);
        /// <summary>A delegate type's parameter count (its Invoke's), -1 for other types.</summary>
        [Intrinsic] public static extern int DelegateArity(int id);
        /// <summary>The id of the type's one-dimensional array type, -1 when the program has none.</summary>
        [Intrinsic] public static extern int ArrayOf(int id);
        /// <summary>The program's pointer type of an element (-1: the program names none; -2: made pointer types are off, IL2NATIVE_NO_MADE_POINTERS=1).</summary>
        [Intrinsic] public static extern int PointerOf(int id);
        /// <summary>The id of an array type of the element the program names (typeof, a type's record) whether or not it makes arrays of it, -1: none (a type that is only metadata: no object of it is made).</summary>
        [Intrinsic] public static extern int ArrayDeclared(int id);
        /// <summary>The type's reflection record (Meta), 0 when reflection does not reach it.</summary>
        [Intrinsic] public static extern int Meta(int id);
        /// <summary>The type's marshalling record (IlCompiler.MarshalRecord: its fields for the native layout), 0 when no
        /// marshalling call the program makes can name the type.</summary>
        [Intrinsic] public static extern int Marshaling(int id);
        /// <summary>A Nullable&lt;T&gt;'s layout: the offset of hasValue in the low 16 bits, of value above (0 for other types).</summary>
        [Intrinsic] public static extern int NullableInfo(int id);
        /// <summary>An instance of a generic type with variant parameters: a blob [key of the definition, count, variances]; 0 for any other.</summary>
        [Intrinsic] public static extern int Variance(int id);
        /// <summary>Calls a reflection thunk or attribute factory by its table index + 1.</summary>
        [Intrinsic] public static extern object? Invoke(int thunk, object? target, object?[]? args);
        /// <summary>A method handle (a record entry; a constructor's with 1 added) to its function's table slot + 1 (MethodHandle.GetFunctionPointer);
        /// 0 when it has none (Lower/MethodPointers.cs).</summary>
        [Intrinsic] public static extern int MethodPointer(int handle);
        /// <summary>[count, ids...]: all the interfaces the type implements.</summary>
        [Intrinsic] public static extern int Interfaces(int id);
        /// <summary>[count, (full name, type id)...]: the program's and CoreLib's named types (Type.GetType); a name made
        /// when first asked for (FullName) is minus its length.</summary>
        [Intrinsic] public static extern int NameTable();
        /// <summary>[count, ids...]: the program's own types, in the order the C# compiler writes them (Assembly.GetTypes).</summary>
        [Intrinsic] public static extern int ProgramTypes();
        /// <summary>[count, (token, handle)...] by token: the program's methods, constructors and fields, the handle their record
        /// entry (a constructor's with 1 added) or 0 (Module.ResolveMethod, ResolveField, ResolveMember).</summary>
        [Intrinsic] public static extern int MemberTokens();
        /// <summary>[count, ids...]: the type's nested types (not generic ones), in declaration order.</summary>
        [Intrinsic] public static extern int Nested(int id);
        /// <summary>[count, (definition id, instance id, n, argument ids...)...]: the generic instances the program makes.</summary>
        [Intrinsic] public static extern int Instances();
        /// <summary>The constructed arrays that are not vectors: [count, (element id, rank, array id)...] (Boundary/DynArrays.cs).</summary>
        [Intrinsic] public static extern int MdArrays();
        /// <summary>[count, (factory table slot + 1, record address)...]: the data of each kept attribute (Compiler: Lower/AttributeData.cs).</summary>
        [Intrinsic] public static extern int AttributeData();

        public static bool IsGenericTypeDefinition(int id) => (Flags2(id) & 64) != 0;

        /// <summary>An object of an immortal-instance class made without its constructor (a clone, an uninitialized object) is immortal too, as
        /// every instance of one is (Memory/ImmortalInstances.cs): its count is -1.</summary>
        public static void ImmortalIfMarked(int address, int id) { if ((Flags2(id) & 512) != 0) Mem.StoreI32(address, -1); }

        /// <summary>MakeGenericType: the instance the program makes of the definition with these arguments (there is no
        /// code for an instance it does not make).</summary>
        public static void MakeGeneric(Type gt, Type[] types, ObjectHandleOnStack res)
        {
            int defId = ((RuntimeType)gt).TypeId;
            int t = Instances(), n = Mem.LoadI32(t), p = t + 4;
            for (int i = 0; i < n; i++)
            {
                int def = Mem.LoadI32(p), inst = Mem.LoadI32(p + 4), c = Mem.LoadI32(p + 8);
                if (def == defId && c == types.Length)
                {
                    bool same = true;
                    for (int k = 0; k < c && same; k++) same = types[k] is RuntimeType rk && Mem.LoadI32(p + 12 + 4 * k) == rk.TypeId;
                    if (same) { Set(res, Type(inst)); return; }
                }
                p += 12 + 4 * c;
            }
            if (Rt.CanonOn())
            {
                // (reference-type arguments the program never names: the shared canonical code, DynTypes.cs)
                var ids = new int[types.Length];
                bool known = true;
                for (int k = 0; k < ids.Length; k++) { if (types[k] is RuntimeType rk) ids[k] = rk.TypeId; else known = false; }
                if (known && DynTypes.MakeGeneric(defId, ids) is int made && made >= 0) { Set(res, Type(made)); return; }
            }
            throw new PlatformNotSupportedException("il2native: " + gt + " with these type arguments is not a type the program makes (no code exists for it)");
        }

        /// <summary>GetGenericTypeDefinition: the definition of an instance.</summary>
        public static void GenericDefinition(int id, ObjectHandleOnStack res)
        {
            if (IsGenericTypeDefinition(id)) { Set(res, Type(id)); return; }
            int t = Instances(), n = Mem.LoadI32(t), p = t + 4;
            for (int i = 0; i < n; i++)
            {
                int c = Mem.LoadI32(p + 8);
                if (Mem.LoadI32(p + 4) == id) { Set(res, Type(Mem.LoadI32(p))); return; }
                p += 12 + 4 * c;
            }
            if (Rt.CanonOn() && DynTypes.DefinitionOf(id) is int dd && dd >= 0) { Set(res, Type(dd)); return; }
            throw new InvalidOperationException(SR.InvalidOperation_NotGenericType);
        }

        /// <summary>RuntimeTypeHandle.GetTypeByName (manifest substitution), Type.GetType(string): the name parsed as .NET's
        /// TypeNameParser parses it (System.Reflection.Metadata, MIT: the same grammar, results and error positions) and resolved
        /// as CoreCLR's TypeNameResolver resolves it: generic arguments in brackets, assembly-qualified or not, arrays of any rank,
        /// pointers, by-refs, nested types; the leaves, types by full name, in the module's name table (FindName). A small parser
        /// of its own rather than the framework's (TypeNameParser, TypeName, AssemblyNameInfo and the resolver cost about 140 KB
        /// per program that calls Type.GetType; this, a few KB). Mono's runtime parses the name natively, so its managed code
        /// hands the whole name over.</summary>
        public static RuntimeType? GetTypeByName(string typeName, bool throwOnError, bool ignoreCase, ref System.Threading.StackCrawlMark stackMark)
        {
            ArgumentNullException.ThrowIfNull(typeName);
            // (compat: an empty name throws TypeLoadException, not the parser's ArgumentException)
            if (typeName.Length == 0)
            {
                if (throwOnError) throw new TypeLoadException(SR.Arg_TypeLoadNullStr);
                return null;
            }
            var r = new TypeNameReader { S = typeName };
            int i = Spaces(typeName, 0);
            // (the error's position is the parser's: where the input it did not consume starts; 0 for spaces alone)
            int node = -1;
            if (i == typeName.Length) i = 0;
            else node = r.Parse(ref i, true);
            if (node < 0 || i != typeName.Length)
            {
                if (throwOnError) throw new ArgumentException(SR.Argument_InvalidTypeName, "typeName@" + i);
                return null;
            }
            return r.Resolve(node, throwOnError, ignoreCase);
        }

        /// <summary>Type.GetType's name, parsed into a flat table (no object refers to another: a name holds no cycle): per node
        /// [name start, name length, assembly start, assembly length (-1: none), first argument, argument count, first decorator,
        /// decorator count], the positions in S; arguments (node numbers) and decorators (-1 [], -2 *, -3 &amp;, n: an array of
        /// rank n) in Pool.</summary>
        sealed class TypeNameReader
        {
            public string S = "";
            int[] _nodes = new int[32];
            int _count;
            int[] _pool = new int[16];
            int _used;

            static bool EndsName(char c) => c is '[' or ']' or '&' or '*' or ',' or '+' or '\\';

            int Spaces(int i) => TypeInfo.Spaces(S, i);

            // (TryStripFirstCharAndTrailingSpaces)
            bool Strip(ref int i, char c)
            {
                if (i < S.Length && S[i] == c) { i = Spaces(i + 1); return true; }
                return false;
            }

            int Push(int v)
            {
                if (_used == _pool.Length) Array.Resize(ref _pool, _used * 2);
                _pool[_used] = v;
                return _used++;
            }

            // (GetFullTypeNameLength: the length of one name from start, -1 for an escape of a character that needs none)
            int NameLength(int start, out bool nested)
            {
                string s = S;
                int o = start;
                while (o < s.Length && !EndsName(s[o])) o++;
                if (o < s.Length && s[o] == '\\')
                {
                    for (; o < s.Length; o++)
                    {
                        char c = s[o];
                        if (c == '\\')
                        {
                            if (++o == s.Length || !EndsName(s[o])) { nested = false; return -1; }
                        }
                        else if (EndsName(c)) break;
                    }
                }
                nested = o > start && o < s.Length && s[o] == '+';
                return o - start;
            }

            /// <summary>TypeNameParser.ParseNextTypeName: the node of the name at i (i moves past it), or -1 if it does not parse.</summary>
            public int Parse(ref int i, bool allowAssembly)
            {
                string s = S;
                int total = 0;
                bool nested;
                do
                {
                    int len = NameLength(i + total, out nested);
                    if (len <= 0) return -1;
                    // (CoreLib's compat: a name of one leading dot and no other loses the dot)
                    if (len > 1 && s[i] == '.' && s.LastIndexOf('.', i + len - 1, len) == i) { i++; len--; }
                    if (nested) total++;
                    total += len;
                } while (nested);
                if (_count * 8 == _nodes.Length) Array.Resize(ref _nodes, _nodes.Length * 2);
                int node = _count++, at = node * 8;
                _nodes[at] = i; _nodes[at + 1] = total; _nodes[at + 3] = -1;
                i += total;
                // (generic arguments: "[" not followed by "]", "*" or ",", each argument "[name, assembly]" or a bare name; their
                // node numbers go to the pool together once all are read, since each argument's own parts go there first)
                if (i < s.Length && s[i] == '[')
                {
                    int j = Spaces(i + 1);
                    if (j < s.Length && s[j] is not (',' or '*' or ']'))
                    {
                        bool brackets = s[j] == '[';
                        i = brackets ? Spaces(j + 1) : j;
                        int n = 0;
                        int[] args = new int[4];
                        while (true)
                        {
                            int a = Parse(ref i, brackets);
                            if (a < 0 || brackets && !Strip(ref i, ']')) return -1;
                            if (n == args.Length) Array.Resize(ref args, n * 2);
                            args[n++] = a;
                            if (Strip(ref i, ',')) { brackets = Strip(ref i, '['); continue; }
                            if (!Strip(ref i, ']')) return -1;
                            break;
                        }
                        _nodes[node * 8 + 4] = _used;
                        _nodes[node * 8 + 5] = n;
                        for (int k = 0; k < n; k++) Push(args[k]);
                    }
                }
                // (decorators: *, &, [], [*], [,...])
                _nodes[node * 8 + 6] = _used;
                while (true)
                {
                    int d, k = i;
                    if (Strip(ref k, '*')) d = -2;
                    else if (Strip(ref k, '&')) d = -3;
                    else if (Strip(ref k, '['))
                    {
                        int rank = 1;
                        bool star = false;
                        while (true)
                        {
                            if (Strip(ref k, ']')) { d = rank == 1 && !star ? -1 : rank; break; }
                            if (!star && rank == 1 && Strip(ref k, '*')) { star = true; continue; }
                            if (!star && Strip(ref k, ',')) { rank++; continue; }
                            d = 0;
                            break;
                        }
                        if (d == 0) break;
                    }
                    else break;
                    Push(d);
                    _nodes[node * 8 + 7]++;
                    i = k;
                }
                if (allowAssembly)
                {
                    // (TryParseAssemblyName: ", name" up to an unescaped ']')
                    int k = i;
                    if (Strip(ref k, ','))
                    {
                        if (k == s.Length) return -1;
                        i = k;
                        int e = k;
                        while (e < s.Length && !(s[e] == ']' && s[e - 1] != '\\')) e++;
                        if (!AssemblyNameFits(k, e))
                        {
                            if (s[i] == ',') return -1;
                            throw new System.IO.FileLoadException(SR.InvalidAssemblyName, s.Substring(i));
                        }
                        _nodes[node * 8 + 2] = k;
                        _nodes[node * 8 + 3] = e - k;
                        i = e;
                    }
                }
                return node;
            }

            // (AssemblyNameInfo.TryParse, as far as finding the assembly needs: a simple name, then "key=value" parts, a Version of
            // two to four numbers and a PublicKeyToken of 16 hex digits or "null" as its parser checks them)
            bool AssemblyNameFits(int start, int end)
            {
                int c = S.IndexOf(',', start, end - start), nameEnd = c < 0 ? end : c;
                if (Spaces(start) >= nameEnd) return false;
                while (c >= 0)
                {
                    int next = S.IndexOf(',', c + 1, end - c - 1), partEnd = next < 0 ? end : next;
                    int eq = S.IndexOf('=', c + 1, partEnd - c - 1);
                    if (eq < 0 || Spaces(c + 1) == eq) return false;
                    string k = S.Substring(c + 1, eq - c - 1).Trim(), v = S.Substring(eq + 1, partEnd - eq - 1).Trim();
                    if (k.Equals("Version", StringComparison.OrdinalIgnoreCase) && !Version.TryParse(v, out _)) return false;
                    if (k.Equals("PublicKeyToken", StringComparison.OrdinalIgnoreCase) && !v.Equals("null", StringComparison.OrdinalIgnoreCase))
                    {
                        if (v.Length != 16) return false;
                        foreach (char h in v) if (!char.IsAsciiHexDigit(h)) return false;
                    }
                    c = next;
                }
                return true;
            }

            /// <summary>TypeNameResolver.Resolve (CoreCLR): the node's type, or null (throwing as .NET does when throwOnError).</summary>
            public RuntimeType? Resolve(int node, bool throwOnError, bool ignoreCase)
            {
                int at = node * 8;
                RuntimeType? t = ResolveName(at, throwOnError, ignoreCase);
                if (t == null) return null;
                if (_nodes[at + 5] > 0)
                {
                    var args = new RuntimeType[_nodes[at + 5]];
                    for (int i = 0; i < args.Length; i++)
                    {
                        if (Resolve(_pool[_nodes[at + 4] + i], throwOnError, ignoreCase) is not { } a) return null;
                        args[i] = a;
                    }
                    t = t.MakeGenericTypeOf(args);
                }
                for (int i = 0; i < _nodes[at + 7]; i++)
                {
                    int d = _pool[_nodes[at + 6] + i];
                    t = (RuntimeType)(d == -1 ? t.MakeArrayType() : d == -2 ? t.MakePointerType() : d == -3 ? t.MakeByRefType() : t.MakeArrayType(d));
                }
                return t;
            }

            // (TypeNameResolver.GetType: a type by its full name, in the named assembly, else as GetTypeFromDefaultAssemblies looks:
            // the requesting assembly's and CoreLib's types, here the module's table, which holds the types the program can ask for)
            RuntimeType? ResolveName(int at, bool throwOnError, bool ignoreCase)
            {
                string escaped = S.Substring(_nodes[at], _nodes[at + 1]);
                int asm = 0;
                if (_nodes[at + 3] >= 0)
                {
                    int start = _nodes[at + 2], end = start + _nodes[at + 3], c = S.IndexOf(',', start, end - start);
                    string simple = S.Substring(start, (c < 0 ? end : c) - start).Trim();
                    asm = -1;
                    int count = Il2Native.Runtime.Meta.I(AssemblyNames(), 0);
                    for (int i = 0; i < count && asm < 0; i++)
                    {
                        string full = AssemblyName(i);
                        int fc = full.IndexOf(',');
                        if (string.Equals(fc < 0 ? full : full.Substring(0, fc), simple, StringComparison.OrdinalIgnoreCase)) asm = i;
                    }
                    if (asm < 0)
                    {
                        // (the message as CoreCLR's loader gives it, its system message's line end included)
                        if (throwOnError) throw new System.IO.FileNotFoundException(SR.Format(SR.FileNotFound_LoadFile, AssemblyDisplayName(simple, c < 0 ? end : c, end)) + Environment.NewLine, simple);
                        return null;
                    }
                }
                // (an escaped '+' is part of a name, not a nesting: the table's '+' are all nestings, so such a name is none of them)
                int id = -1;
                bool literalPlus = false;
                for (int i = 0; i < escaped.Length; i++) if (escaped[i] == '\\' && i + 1 < escaped.Length && escaped[++i] == '+') literalPlus = true;
                if (!literalPlus) id = FindName(Unescape(escaped), ignoreCase, _nodes[at + 3] >= 0 ? asm : -1);
                if (id >= 0) return RuntimeType.FromId(id);
                if (throwOnError) throw new TypeLoadException(SR.Format(SR.TypeLoad_ResolveTypeFromAssembly, escaped, AssemblyName(asm)));
                return null;
            }

            // (AssemblyName.FullName of a name the loader did not find: the simple name, a version if given, then culture and token)
            string AssemblyDisplayName(string simple, int c, int end)
            {
                string version = "", culture = "neutral", token = "null";
                while (c < end)
                {
                    int next = S.IndexOf(',', c + 1, end - c - 1), partEnd = next < 0 ? end : next, eq = S.IndexOf('=', c + 1, partEnd - c - 1);
                    string k = S.Substring(c + 1, eq - c - 1).Trim(), v = S.Substring(eq + 1, partEnd - eq - 1).Trim();
                    if (k.Equals("Version", StringComparison.OrdinalIgnoreCase)) version = ", Version=" + v;
                    else if (k.Equals("Culture", StringComparison.OrdinalIgnoreCase)) culture = v;
                    else if (k.Equals("PublicKeyToken", StringComparison.OrdinalIgnoreCase)) token = v;
                    c = partEnd;
                }
                return simple + version + ", Culture=" + culture + ", PublicKeyToken=" + token;
            }
        }

        static int Spaces(string s, int i)
        {
            while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
            return i;
        }

        static string AssemblyName(int index) => Il2Native.Runtime.Meta.S(Il2Native.Runtime.Meta.I(AssemblyNames(), 1 + index));

        // (TypeName.Unescape: a backslash keeps the character after it)
        static string Unescape(string s)
        {
            if (s.IndexOf('\\') < 0) return s;
            var sb = new System.Text.StringBuilder(s.Length);
            for (int i = 0; i < s.Length;)
            {
                char c = s[i++];
                if (c != '\\' || i == s.Length) sb.Append(c);
                else if (s[i] == '\\') { sb.Append(c); i++; }
            }
            return sb.ToString();
        }

        /// <summary>The type of a full name that names no constructed type (no generic arguments, no array; nested types with '+'),
        /// among the types the program can ask for by name (the leaf of the resolver overloads, TypeNameResolver.Mono.cs).</summary>
        public static RuntimeType? TypeByPlainName(string name, bool throwOnError, bool ignoreCase)
        {
            int id = FindName(name, ignoreCase, -1);
            if (id >= 0) return RuntimeType.FromId(id);
            if (throwOnError) throw new TypeLoadException(SR.Format(SR.TypeLoad_ResolveTypeFromAssembly, name, AssemblyName(0)));
            return null;
        }

        /// <summary>The id of the type of that full name in the module's name table (of assembly <paramref name="asm"/>, or any
        /// for -1), or -1.</summary>
        static int FindName(string name, bool ignoreCase, int asm)
        {
            int t = NameTable(), n = Mem.LoadI32(t);
            for (int i = 0; i < n; i++)
            {
                // (a name the module makes when first asked for is minus its length here: made only for a name as
                // long as the one looked for)
                int np = Mem.LoadI32(t + 4 + 8 * i);
                if (np < 0 && -np != name.Length) continue;
                int id = Mem.LoadI32(t + 8 + 8 * i);
                if (asm >= 0 && AssemblyOf(id) != asm) continue;
                string s = np < 0 ? DefinitionFullName(id) : Rt.Borrow<string>(np);
                if (string.Equals(s, name, ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) return id;
            }
            return -1;
        }

        /// <summary>A type's name as the table's length has it: a generic definition's FullName, without its parameters ("List`1",
        /// where the module's name is "List`1[T]"; the compiler's name table, Lower/Runtime2.cs, counts it so), any other type's name.</summary>
        static string DefinitionFullName(int id)
        {
            string s = FullName(id);
            return IsGenericTypeDefinition(id) && s.IndexOf('[') is int b and > 0 ? s.Substring(0, b) : s;
        }

        /// <summary>The type id a QCall handle carries (its handle: the RuntimeType's handle value).</summary>
        public static int Id(QCallTypeHandle h) => (int)Unsafe.Add(ref Unsafe.As<QCallTypeHandle, IntPtr>(ref h), 1);

        public static RuntimeType Type(int id) => RuntimeType.FromId(id);
        public static RuntimeType? TypeOrNull(int id) => id < 0 ? null : RuntimeType.FromId(id);

        /// <summary>Stores a result into the slot a QCall handle points at.</summary>
        [RawStores("frame")]
        public static void Set(ObjectHandleOnStack res, object? value)
        {
            int slot = Unsafe.As<ObjectHandleOnStack, int>(ref res);
            Unsafe.AsRef<object?>((void*)slot) = value;
        }

        public static RuntimeType[] Types(int blob)
        {
            int n = Mem.LoadI32(blob);
            var r = new RuntimeType[n];
            for (int i = 0; i < n; i++) r[i] = RuntimeType.FromId(Mem.LoadI32(blob + 4 + 4 * i));
            return r;
        }

        /// <summary>Whether a value of type `from` is a `to`: the same type, a base, an implemented interface, or (a variant generic
        /// type) one that its arguments' variance allows.</summary>
        public static bool IsAssignable(int to, int from)
        {
            if (IsAssignablePlain(to, from)) return true;
            if ((Flags(to) & 4) != 0 && (Flags(from) & 4) != 0 && to >= 0 && from >= 0) return IsArrayAssignable(to, from);
            int tv = Variance(to);
            if (tv == 0) return false;
            if (VarianceFits(to, tv, from)) return true;
            for (int b = BaseId(from); b >= 0; b = BaseId(b)) if (VarianceFits(to, tv, b)) return true;
            int blob = Interfaces(from), n = Mem.LoadI32(blob);
            for (int i = 0; i < n; i++) if (VarianceFits(to, tv, Mem.LoadI32(blob + 4 + 4 * i))) return true;
            return false;
        }

        // (c an instance of the same generic definition as `to`, each argument as the parameter's variance allows)
        static bool VarianceFits(int to, int tv, int c)
        {
            if (c == to) return true;
            int cv = Variance(c);
            if (cv == 0 || Mem.LoadI32(cv) != Mem.LoadI32(tv)) return false;
            int n = Mem.LoadI32(tv + 4), ta = GenericArgs(to), ca = GenericArgs(c);
            for (int i = 0; i < n; i++)
            {
                int v = Mem.LoadI32(tv + 8 + 4 * i), x = Mem.LoadI32(ta + 4 + 4 * i), y = Mem.LoadI32(ca + 4 + 4 * i);
                if (x == y) continue;
                if (v == 0 || (Flags(x) & 1) != 0 || (Flags(y) & 1) != 0) return false;
                if (v == 1 ? !IsAssignable(x, y) : !IsAssignable(y, x)) return false;
            }
            return true;
        }

        /// <summary>An array to an array (NativeAOT's TypeCast.AreTypesAssignableInternal for arrays, MIT): of one rank and both vectors or
        /// neither, with elements of one type, of reference types assignable one to the other (array covariance), or of integral types of one size
        /// (int[] as uint[], an enum's as its underlying type's: CoreCLR's normalized integral element type).</summary>
        static bool IsArrayAssignable(int to, int from)
        {
            if (Rank(to) != Rank(from) || (CorElementType(to) == 0x1D) != (CorElementType(from) == 0x1D)) return false;
            int te = ElementId(to), fe = ElementId(from);
            if (te == fe) return true;
            if (te < 0 || fe < 0) return false;
            bool tv = (Flags(te) & 1) != 0 || (Flags2(te) & 32) != 0, fv = (Flags(fe) & 1) != 0 || (Flags2(fe) & 32) != 0;
            if (!tv && !fv) return IsAssignable(te, fe);
            if (!tv || !fv) return false;
            int tk = NormalizedIntegral(te), fk = NormalizedIntegral(fe);
            return tk != 0 && tk == fk;
        }

        /// <summary>An element type's integral kind with signedness dropped (I1 for I1 and U1, ..., I for I and U), an enum's its underlying type's;
        /// 0 for any other type. bool, char, float and double keep their own kinds: CoreCLR's typeof(byte[]).IsAssignableFrom(typeof(bool[])) and
        /// typeof(ushort[]).IsAssignableFrom(typeof(char[])) are false (f678).</summary>
        static int NormalizedIntegral(int id)
        {
            int k = Il2NativeArrays.PrimitiveKind(id);
            switch (k)
            {
                case 0x04: case 0x05: return 0x04;
                case 0x06: case 0x07: return 0x06;
                case 0x08: case 0x09: return 0x08;
                case 0x0A: case 0x0B: return 0x0A;
                case 0x18: case 0x19: return 0x18;
                default: return k is 0x02 or 0x03 or 0x0C or 0x0D ? k : 0;
            }
        }

        static bool IsAssignablePlain(int to, int from)
        {
            if (to == from) return true;
            if ((Flags(to) & 8) != 0)
            {
                int blob = Interfaces(from), n = Mem.LoadI32(blob);
                for (int i = 0; i < n; i++) if (Mem.LoadI32(blob + 4 + 4 * i) == to) return true;
                return false;
            }
            for (int b = BaseId(from); b >= 0; b = BaseId(b)) if (b == to) return true;
            return false;
        }

        /// <summary>Type.IsAssignableFrom and IsInstanceOfType: IsAssignable, and a Nullable&lt;T&gt; assigned from a T (a boxed T is
        /// one; Flags2 bit 128 marks a Nullable&lt;T&gt;, its argument is the T).</summary>
        public static bool IsAssignableOrNullable(int to, int from)
        {
            if (IsAssignable(to, from)) return true;
            if ((Flags2(to) & 128) != 0) { int ga = GenericArgs(to); if (Mem.LoadI32(ga) == 1 && Mem.LoadI32(ga + 4) == from) return true; }
            return false;
        }

        public static NotSupportedException NotYet(string what) => new NotSupportedException("il2native: " + what + " is not supported yet");
    }
}

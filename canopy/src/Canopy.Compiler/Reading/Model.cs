using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;
using Canopy.Parallel;
using Microsoft.CodeAnalysis;

namespace Canopy.Compiler.Reading;

/// <summary>The types, tables and row functions of a program, read as they are met.</summary>
sealed class Model(Compilation compilation, CancellationToken cancel)
{
    readonly Dictionary<string, INamedTypeSymbol> symbols = [];
    readonly Dictionary<string, TableDeclaration> tables = [];
    readonly Dictionary<string, TypeDeclaration> types = [];

    /// <summary>The names of the tables that something is wrong with, which was said where it is.</summary>
    readonly HashSet<string> refused = [];
    readonly Dictionary<string, Function> functions = [];
    readonly Dictionary<string, Description> descriptions = [];
    readonly SortedSet<string> ownDescriptions = new(StringComparer.Ordinal);

    /// <summary>The descriptions that this project declares.</summary>
    public IEnumerable<Description> OwnDescriptions => ownDescriptions.Select(name => descriptions[name]);
    readonly Dictionary<SyntaxTree, SemanticModel> semantics = [];
    readonly Dictionary<IAssemblySymbol, IReadOnlyList<INamedTypeSymbol>> declared = new(SymbolEqualityComparer.Default);
    readonly Dictionary<IAssemblySymbol, Library?> libraries = new(SymbolEqualityComparer.Default);

    public static readonly InputTable Bytes =
        new("byte", Seq.Of(new Column("Value", new PrimitiveType(Primitive.U8))));

    public Compilation Compilation => compilation;

    public CancellationToken Cancel => cancel;

    public List<Diagnostic> Problems { get; } = [];

    /// <summary>The C# compiler's understanding of a file. It is kept, because it remembers what it worked out.</summary>
    public SemanticModel Semantics(SyntaxTree tree) =>
        semantics.TryGetValue(tree, out var known) ? known : semantics[tree] = compilation.GetSemanticModel(tree);

    /// <summary>The tables and facts an assembly declares.</summary>
    public IReadOnlyList<INamedTypeSymbol> TablesOf(IAssemblySymbol assembly) =>
        declared.TryGetValue(assembly, out var known)
            ? known
            : declared[assembly] = [.. TypesIn(assembly.GlobalNamespace).Where(t => t.SpecialType == SpecialType.None && IsTable(t))];

    /// <summary>The fact whose property a generated class declares.</summary>
    public FactTable? FactGivenBy(INamedTypeSymbol generated) =>
        TablesOf(generated.ContainingAssembly).FirstOrDefault(t =>
            GeneratedNames.Fact(t) == generated.Name
            && SymbolEqualityComparer.Default.Equals(t.ContainingNamespace, generated.ContainingNamespace)) is { } fact
            ? Table(fact) as FactTable
            : null;

    /// <summary>Reads one declaration, and records why if that fails.</summary>
    public T? Try<T>(Func<T> read) where T : class
    {
        cancel.ThrowIfCancellationRequested();
        try
        {
            return read();
        }
        catch (Rejected rejected)
        {
            Report(rejected.Diagnostic);
        }
        catch (NotCSharp)
        {
        }

        return null;
    }

    public static bool IsTable(ITypeSymbol type) =>
        type.SpecialType == SpecialType.System_Byte
        || type.Attribute("TableAttribute") is not null || type.Attribute("FactAttribute") is not null;

    /// <summary>A table by its name. One that only the plan of a library has named has no symbol here.</summary>
    public TableDeclaration Table(string name) =>
        name == Bytes.Name ? Bytes : tables.TryGetValue(name, out var table) ? table : Table(symbols[name]);

    public TableDeclaration Table(ITypeSymbol symbol)
    {
        if (symbol.SpecialType == SpecialType.System_Byte) return Bytes;
        var name = Names.Of(symbol);
        if (tables.TryGetValue(name, out var known)) return known;
        if (!judged.ContainsKey(symbol)) Learn([symbol]);
        return tables.TryGetValue(name, out var read) ? read : throw new NotCSharp();
    }

    /// <summary>The type of a column, a field or a value.</summary>
    public PlanType Type(ITypeSymbol type, Location? place)
    {
        if (!judged.TryGetValue(type, out var known) || (known is { Type: null, Fault: null } && !known.IsAsked))
        {
            Learn([type]);
            known = judged[type];
        }

        return known.Type ?? throw (known.Fault is { } fault ? new Rejected(fault.Problem, place, fault.Message) : new NotCSharp());
    }

    /// <summary>What Canopy's own rules said of a type.</summary>
    /// <param name="Fault">What to say where it is used, if it cannot be. That is found only for those that were asked for.</param>
    sealed record Judged(PlanType? Type, (DiagnosticDescriptor Problem, string Message)? Fault, bool IsAsked);

    readonly Dictionary<ITypeSymbol, Judged> judged = new(SymbolEqualityComparer.IncludeNullability);

    /// <summary>
    /// Has Canopy's own rules look at types, and at all that these need. It is quicker for many types at once than for one after the other.
    /// </summary>
    public void Learn(IEnumerable<ITypeSymbol> asked)
    {
        cancel.ThrowIfCancellationRequested();
        var symbolTables = new SymbolTables(this, asked);
        var result = OwnRules.Finish(options => DeclarationCheck.Run(symbolTables.Input, Device.SingleCore, options));
        var output = result.Output ?? throw new InvalidOperationException($"Canopy's own rules did not finish: {result.Status} {result.Problem}");
        var found = symbolTables.Found;

        var said = new Dictionary<int, (DiagnosticDescriptor Problem, string Message)>();
        var elsewhere = new HashSet<int>();
        foreach (var (fault, problem, message) in Messages(output.FirstFault, output.FaultNumber, output.FaultSize, output.Messages))
        {
            if (fault.Site == FaultSite.Type)
            {
                said.Add(fault.At, (problem, message));
                continue;
            }

            var place = fault.Site switch
            {
                FaultSite.Column => symbolTables.PlaceOfColumn(fault.At),
                FaultSite.Mark => found[fault.At].Attribute("FactAttribute")!.Location(),
                _ => found[fault.At].Place(),
            };

            // What a compiled library declares has no place that a reader could look at. It is said where the type is used.
            if (place is not { IsInSource: true })
            {
                var of = fault.Site == FaultSite.Column ? symbolTables.OwnerOf(fault.At) : fault.At;
                said.TryAdd(of, (problem, message));
                elsewhere.Add(of);
                continue;
            }

            Report(Diagnostic.Create(problem, place, message));
        }

        var standings = output.SymbolUse.ToDictionary(m => m.Symbol.Index, m => m.Use);
        var unfit = output.IsUnusable.Select(u => u.Symbol.Index).ToHashSet();
        var used = output.IsUsedSymbol.Select(u => u.Symbol.Index).Order().ToList();
        for (var more = elsewhere.Count > 0; more;)
        {
            more = false;
            foreach (var at in used.Where(u => !elsewhere.Contains(u)))
            {
                if (symbolTables.InsideOrNone(at) is { } inside && elsewhere.Contains(inside))
                {
                    if (said.TryGetValue(inside, out var its)) said.TryAdd(at, its);
                    more |= elsewhere.Add(at);
                }

                foreach (var column in symbolTables.ColumnsOf(at).Where(c => elsewhere.Contains(symbolTables.TypeOf(c))).ToList())
                {
                    if (said.TryGetValue(symbolTables.TypeOf(column), out var its) && column.Place() is { IsInSource: true } where) Report(Diagnostic.Create(its.Problem, where, its.Message));
                    more |= elsewhere.Add(at);
                }
            }
        }

        unfit.UnionWith(elsewhere);
        foreach (var at in used)
            if (!judged.TryGetValue(found[at], out var known) || (!known.IsAsked && symbolTables.IsAsked(at)))
                judged[found[at]] = new(unfit.Contains(at) ? null : PlanOf(at), said.TryGetValue(at, out var fault) ? fault : null, symbolTables.IsAsked(at));

        // What is declared, now that all types are known.
        var bad = output.IsBadTable.Select(t => t.Symbol.Index).ToHashSet();
        var keys = output.KeyCount.ToDictionary(k => k.Symbol.Index, k => k.Keys);
        foreach (var at in used)
        {
            if (standings[at] == TypeUse.Row && (unfit.Contains(at) || bad.Contains(at))) refused.Add(Names.Of(found[at]));
            if (unfit.Contains(at) || standings[at] is not (TypeUse.Enum or TypeUse.Struct or TypeUse.Row)) continue;
            var type = (INamedTypeSymbol)found[at];
            var name = Names.Of(type);
            Seq<Column> Columns() => symbolTables.ColumnsOf(at).Select(c => new Column(c.Name, judged[c.Type].Type!)).ToSeq();
            if (standings[at] == TypeUse.Row)
            {
                // A table that was looked at before is here already, or something is wrong with it, which was said then.
                if (bad.Contains(at) || symbolTables.WasSeen(at) || tables.ContainsKey(name)) continue;
                var facts = symbolTables.FactOf(at);
                tables[name] = facts is { } fact ? new FactTable(name, Columns(), keys[at], fact.Combine, fact.Limit, fact.Nesting) : new InputTable(name, Columns());
            }
            else if (!types.ContainsKey(name)) types[name] = standings[at] == TypeUse.Enum ? ReadEnum(type, name) : new StructDeclaration(name, Columns());
        }

        // A table that refers to one that is not a table cannot be one either.
        for (var more = refused.Count > 0; more;)
        {
            more = false;
            foreach (var table in tables.Values.Where(t => t.Columns.Any(c => Refers(c.Type))).ToList())
            {
                tables.Remove(table.Name);
                refused.Add(table.Name);
                more = true;
            }
        }

        bool Refers(PlanType type) => type switch
        {
            RefType { Table: var to } => refused.Contains(to),
            RangeType { Table: var to } => refused.Contains(to),
            OptionalType { Of: var of } => Refers(of),
            SetType { Of: var of } => Refers(of),
            NamedType { Name: var name } => types.TryGetValue(name, out var declared) && declared is StructDeclaration structure && structure.Fields.Any(f => Refers(f.Type)),
            _ => false,
        };

        PlanType PlanOf(int at)
        {
            PlanType Inside() => PlanOf(symbolTables.InsideOf(at));
            string Rows() => TableName(found[symbolTables.InsideOf(at)]);
            return standings[at] switch
            {
                TypeUse.Primitive => new PrimitiveType(PrimitiveOf(found[at])!.Value),
                TypeUse.Optional => new OptionalType(Inside()),
                TypeUse.Ref => found[at].NullableAnnotation == NullableAnnotation.Annotated ? new OptionalType(new RefType(Rows())) : new RefType(Rows()),
                TypeUse.Range => new RangeType(Rows()),
                TypeUse.Set => new SetType(Inside()),
                TypeUse.Row => new RefType(TableName(found[at])),
                _ => new NamedType(Names.Of(found[at])),
            };
        }
    }

    /// <summary>Says what is wrong with something, once. A function or table that is used in several places is reported at the first.</summary>
    public void Report(Diagnostic problem)
    {
        if (!Problems.Any(p => p.Location == problem.Location && p.Id == problem.Id)) Problems.Add(problem);
    }

    /// <summary>What rules said of each thing that is wrong.</summary>
    internal static IEnumerable<(FirstFault Fault, DiagnosticDescriptor Problem, string Message)> Messages(
        IEnumerable<FirstFault> faults, IEnumerable<FaultNumber> numbers, IEnumerable<FaultSize> sizes, ReadOnlyMemory<byte> text)
    {
        var at = 0;
        foreach (var ((fault, number), size) in faults.Zip(numbers).Zip(sizes))
        {
            yield return (fault, Canopy.Compiler.Problems.All[number.Number - 1], System.Text.Encoding.UTF8.GetString(text.Slice(at, size.Bytes).ToArray()));
            at += size.Bytes;
        }
    }

    internal static Primitive? PrimitiveOf(ITypeSymbol type) => type.SpecialType switch
    {
        SpecialType.System_Boolean => Primitive.Bool,
        SpecialType.System_SByte => Primitive.I8,
        SpecialType.System_Byte => Primitive.U8,
        SpecialType.System_Int16 => Primitive.I16,
        SpecialType.System_UInt16 => Primitive.U16,
        SpecialType.System_Int32 => Primitive.I32,
        SpecialType.System_UInt32 => Primitive.U32,
        SpecialType.System_Int64 => Primitive.I64,
        SpecialType.System_UInt64 => Primitive.U64,
        SpecialType.System_Single => Primitive.F32,
        SpecialType.System_Double => Primitive.F64,
        _ => null,
    };

    /// <summary>Whether a type was looked at, and whether it can be used.</summary>
    internal bool? IsFit(ITypeSymbol type) => judged.TryGetValue(type, out var known) ? known.Type is not null : null;

    /// <summary>Whether a library carries a row function in its plan. Then it is known from now on.</summary>
    /// <param name="isDescription">Whether it describes bytes.</param>
    public bool HasGiven(IMethodSymbol method, bool isDescription)
    {
        var name = Names.Of(method);
        if (isDescription ? descriptions.ContainsKey(name) : functions.ContainsKey(name)) return true;
        var library = Library(method.ContainingAssembly);
        if (isDescription)
        {
            if (library?.Descriptions.FirstOrDefault(d => d.Name == name) is not { } description) return false;
            Import(description, method.ContainingAssembly);
            Add(description);
            return true;
        }

        if (library?.Functions.FirstOrDefault(f => f.Name == name) is not { } function) return false;
        functions[name] = function;
        Import(function, method.ContainingAssembly);
        return true;
    }

    /// <summary>A function that was already read.</summary>
    public Function Function(string name) => functions[name];

    public RowFunction RowFunction(string name) => functions.TryGetValue(name, out var function) ? function : descriptions[name];

    /// <summary>A description that was already read.</summary>
    public Description Description(string name) => descriptions[name];

    /// <summary>Makes a row function known.</summary>
    public void Add(Function function) => functions[function.Name] = function;

    /// <summary>Makes a description known, with the function that says how many bytes it is.</summary>
    /// <param name="isOwn">Whether this project declares it, so that others may use it.</param>
    public Description Add(Description description, bool isOwn = false)
    {
        descriptions[description.Name] = description;
        if (isOwn) ownDescriptions.Add(description.Name);
        Add(new Function(description.SizeName, description.Parameters, new PrimitiveType(Primitive.I32), Seq.Of<Statement>(new Return(Plan.Description.SizeOf(description.Pieces)))));
        return description;
    }

    /// <summary>The plan a referenced assembly carries, or null if it has none.</summary>
    public Library? Library(IAssemblySymbol assembly)
    {
        if (libraries.TryGetValue(assembly, out var known)) return known;
        var text = assembly.GetAttributes()
            .FirstOrDefault(a => a.AttributeClass?.Name == "LibraryPlanAttribute")?.ConstructorArguments[0].Value;
        return libraries[assembly] = text is string plan ? PlanText.Read<Library>(PackedText.Unpack(System.Text.Encoding.ASCII.GetBytes(plan))) : null;
    }

    /// <summary>Makes the declarations that part of another assembly's plan uses available here.</summary>
    public void Import(object part, IAssemblySymbol assembly)
    {
        if (Library(assembly) is not { } library || SymbolEqualityComparer.Default.Equals(assembly, compilation.Assembly)) return;
        foreach (var call in Nodes.All(part).OfType<CallPiece>())
        {
            if (descriptions.ContainsKey(call.Description)) continue;
            var description = library.Descriptions.First(d => d.Name == call.Description);
            Add(description);
            Import(description, assembly);
        }

        foreach (var call in Nodes.All(part).OfType<Call>())
        {
            if (functions.ContainsKey(call.Function)) continue;
            var function = library.Functions.First(f => f.Name == call.Function);
            functions[call.Function] = function;
            Import(function, assembly);
        }

        foreach (var type in library.Types)
            if (!types.ContainsKey(type.Name)) types.Add(type.Name, type);
        foreach (var table in library.Tables)
            if (!tables.ContainsKey(table.Name)) tables.Add(table.Name, table);
    }

    public TypeDeclaration Declaration(NamedType type) => types[type.Name];

    /// <summary>All that was read, in the order of the names, with every table that something was said to refer to.</summary>
    public Library Everything()
    {
        foreach (var name in symbols.Keys.Where(n => !tables.ContainsKey(n)).ToList()) Try(() => Table(name));
        IEnumerable<T> InOrder<T>(Dictionary<string, T> all) => all.OrderBy(a => a.Key, StringComparer.Ordinal).Select(a => a.Value);
        return new(InOrder(types).ToSeq(), InOrder(tables).ToSeq(), InOrder(functions).ToSeq(), InOrder(descriptions).ToSeq(), Seq<Stage>.Empty, Seq<Plan.Known>.Empty);
    }

    /// <summary>What a library or a pipeline has, by the names of its parts.</summary>
    public Library Contents(IReadOnlyList<Stage> stages, IEnumerable<string> usedTypes, IEnumerable<string> usedTables, IEnumerable<string> usedFunctions)
    {
        IEnumerable<string> InOrder(IEnumerable<string> names) => names.Distinct().OrderBy(name => name, StringComparer.Ordinal);
        List<string> called = [.. InOrder(usedFunctions)];
        return new(
            InOrder(usedTypes).Select(t => types[t]).ToSeq(), InOrder(usedTables).Select(Table).ToSeq(),
            called.Where(f => !descriptions.ContainsKey(f)).Select(Function).ToSeq(), called.Where(descriptions.ContainsKey).Select(d => descriptions[d]).ToSeq(), stages.ToSeq(), Seq<Plan.Known>.Empty);
    }

    public static IEnumerable<Rule> RulesOf(Stage stage) =>
        stage.Steps.SelectMany(RulesOf);

    public static IEnumerable<Rule> RulesOf(PlanStep step) =>
        step switch
        {
            Repeat repeat => repeat.Rules,
            RunRule run => [run.Rule],

            // Its rules no longer have rows of their own.
            Solved solved => solved.Results.Select(r => new Rule(r.Rule, solved.Rows, r.Output, Seq<string>.Empty)),
            _ => throw new NotSupportedException(step.GetType().Name),
        };

    public static IEnumerable<INamedTypeSymbol> TypesIn(INamespaceOrTypeSymbol container)
    {
        foreach (var member in container.GetMembers())
        {
            if (member is not INamespaceOrTypeSymbol inner) continue;
            if (inner is INamedTypeSymbol type) yield return type;
            foreach (var nested in TypesIn(inner)) yield return nested;
        }
    }

    /// <summary>Names a table without reading it, because tables refer to each other.</summary>
    string TableName(ITypeSymbol type)
    {
        if (type.SpecialType == SpecialType.System_Byte) return Bytes.Name;
        var name = Names.Of(type);
        symbols[name] = (INamedTypeSymbol)type;
        return name;
    }

    TypeDeclaration ReadEnum(INamedTypeSymbol type, string name) => new EnumDeclaration(
        name, PrimitiveOf(type.EnumUnderlyingType!)!.Value,
        type.GetMembers().OfType<IFieldSymbol>().Where(f => f.HasConstantValue)
            .Select(f => new EnumValue(f.Name, System.Convert.ToString(f.ConstantValue, System.Globalization.CultureInfo.InvariantCulture)!))
            .ToSeq());

    /// <summary>The properties that a positional record struct declares, in order.</summary>
    internal static IReadOnlyList<IPropertySymbol> Positional(INamedTypeSymbol type)
    {
        var properties = type.GetMembers().OfType<IPropertySymbol>()
            .Where(p => !p.IsStatic && p.ExplicitInterfaceImplementations.IsEmpty).ToDictionary(p => p.Name);
        var constructor = type.InstanceConstructors.FirstOrDefault(c =>
            c.Parameters.Length > 0 && c.Parameters.Length == properties.Count
            && c.Parameters.All(p => properties.TryGetValue(p.Name, out var property)
                && SymbolEqualityComparer.Default.Equals(p.Type, property.Type)));
        return constructor is null ? [] : [.. constructor.Parameters.Select(p => properties[p.Name])];
    }
}

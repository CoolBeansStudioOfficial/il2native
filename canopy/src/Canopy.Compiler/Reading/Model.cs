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
    readonly Dictionary<string, Function?> functions = [];
    readonly Dictionary<string, Description?> descriptions = [];
    readonly SortedSet<string> ownDescriptions = new(StringComparer.Ordinal);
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
        var result = DeclarationCheck.Run(symbolTables.Input, Device.SingleCore);
        var output = result.Output ?? throw new InvalidOperationException($"Canopy's own rules did not finish: {result.Status} {result.Problem}");
        var found = symbolTables.Found;

        var said = new Dictionary<int, (DiagnosticDescriptor, string)>();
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
            Report(Diagnostic.Create(problem, place ?? Location.None, message));
        }

        var standings = output.SymbolUse.ToDictionary(m => m.Symbol.Index, m => m.Use);
        var unfit = output.IsUnusable.Select(u => u.Symbol.Index).ToHashSet();
        var used = output.IsUsedSymbol.Select(u => u.Symbol.Index).Order().ToList();
        foreach (var at in used)
            if (!judged.TryGetValue(found[at], out var known) || (!known.IsAsked && symbolTables.IsAsked(at)))
                judged[found[at]] = new(unfit.Contains(at) ? null : PlanOf(at), said.TryGetValue(at, out var fault) ? fault : null, symbolTables.IsAsked(at));

        // What is declared, now that all types are known.
        var bad = output.IsBadTable.Select(t => t.Symbol.Index).ToHashSet();
        var keys = output.KeyCount.ToDictionary(k => k.Symbol.Index, k => k.Keys);
        foreach (var at in used)
        {
            if (unfit.Contains(at) || standings[at] is not (TypeUse.Enum or TypeUse.Struct or TypeUse.Row)) continue;
            var type = (INamedTypeSymbol)found[at];
            var name = Names.Of(type);
            Seq<Column> Columns() => symbolTables.ColumnsOf(at).Select(c => new Column(c.Name, judged[c.Type].Type!)).ToSeq();
            if (standings[at] == TypeUse.Row)
            {
                if (bad.Contains(at) || tables.ContainsKey(name)) continue;
                var facts = symbolTables.FactOf(at);
                tables[name] = facts is { } fact ? new FactTable(name, Columns(), keys[at], fact.Combine, fact.Limit, fact.Nesting) : new InputTable(name, Columns());
            }
            else if (!types.ContainsKey(name)) types[name] = standings[at] == TypeUse.Enum ? ReadEnum(type, name) : new StructDeclaration(name, Columns());
        }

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

    /// <summary>The table and column that divide a table into sequences, or null if it is one sequence.</summary>
    public (INamedTypeSymbol Table, Column Column)? Sequences(ITypeSymbol rows, Location? place)
    {
        var found = new List<(INamedTypeSymbol, Column)>();
        var assemblies = new[] { compilation.Assembly, rows.ContainingAssembly }.Distinct(SymbolEqualityComparer.Default);
        foreach (var type in assemblies.SelectMany(a => TablesOf((IAssemblySymbol)a!)))
        {
            var range = new RangeType(TableName(rows));
            found.AddRange(Table(type).Columns.Where(c => c.Type.Equals(range)).Select(c => (type, c)));
        }

        return found.Count switch
        {
            0 => null,
            1 => found[0],
            _ => throw new Rejected(
                Canopy.Compiler.Problems.Operation, place,
                $"Several columns are ranges of {rows.Name}: "
                + string.Join(", ", found.Select(f => $"{f.Item1.Name}.{f.Item2.Name}"))
                + ". Expand the one you mean with a second from, and solve over that range."),
        };
    }

    /// <summary>The name of a row function, which is read if it has not been.</summary>
    public string Function(IMethodSymbol method, Location? place)
    {
        var name = Names.Of(method);
        if (functions.TryGetValue(name, out var known))
        {
            if (known is null)
                throw new Rejected(
                    Canopy.Compiler.Problems.Unbounded, place, $"{method.Name} calls itself. Row functions cannot recurse.");
            return name;
        }

        functions[name] = null;
        try
        {
            functions[name] = method.DeclaringSyntaxReferences.Length > 0
                ? new RuleReader(this, method).ReadFunction(name)
                : Library(method.ContainingAssembly)?.Functions.FirstOrDefault(f => f.Name == name)
                  ?? throw new Rejected(
                      Canopy.Compiler.Problems.SideEffect, place,
                      $"Rules have no side effects, and Canopy cannot see what {method.ToDisplayString()} does. "
                      + "Call only row functions, Arithmetic, Math.Min, Math.Max and BitOperations.");
        }
        catch
        {
            functions.Remove(name);
            throw;
        }

        Import(functions[name]!, method.ContainingAssembly);
        return name;
    }

    /// <summary>A row function that describes bytes, which is read if it has not been.</summary>
    public Description Description(IMethodSymbol method, Location? place)
    {
        var name = Names.Of(method);
        if (descriptions.TryGetValue(name, out var known))
            return known ?? throw new Rejected(Canopy.Compiler.Problems.Unbounded, place, $"{method.Name} calls itself. Row functions cannot recurse.");
        descriptions[name] = null;
        try
        {
            if (method.DeclaringSyntaxReferences.Length > 0)
            {
                var read = new RuleReader(this, method).ReadDescription(name);
                ownDescriptions.Add(name);
                return Add(read);
            }

            var given = Library(method.ContainingAssembly)?.Descriptions.FirstOrDefault(d => d.Name == name)
                ?? throw new Rejected(
                    Canopy.Compiler.Problems.SideEffect, place, $"Canopy cannot see what {method.ToDisplayString()} describes. A library carries the descriptions that its own rules use.");
            Import(given, method.ContainingAssembly);
            return Add(given);
        }
        catch
        {
            descriptions.Remove(name);
            throw;
        }
    }

    /// <summary>A function that was already read.</summary>
    public Function Function(string name) => functions[name]!;

    public RowFunction RowFunction(string name) => functions.TryGetValue(name, out var function) ? function! : descriptions[name]!;

    /// <summary>Makes a description known, with the function that says how many bytes it is.</summary>
    Description Add(Description description)
    {
        descriptions[description.Name] = description;
        functions[description.SizeName] = new(description.SizeName, description.Parameters, new PrimitiveType(Primitive.I32), Seq.Of<Statement>(new Return(RuleReader.SizeOf(description.Pieces))));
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

    /// <summary>Everything a set of stages needs, and no more.</summary>
    /// <param name="isLibrary">Whether other projects may use it, and so the descriptions too.</param>
    public Library Contents(IReadOnlyList<Stage> stages, IEnumerable<string> alsoTables, bool isLibrary = false)
    {
        var neededTables = new SortedSet<string>(StringComparer.Ordinal);
        var neededTypes = new SortedSet<string>(StringComparer.Ordinal);
        var neededFunctions = new SortedSet<string>(StringComparer.Ordinal);
        var neededDescriptions = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var table in alsoTables.Concat(stages.SelectMany(s => s.Reads.Concat(s.Produces)))) NeedTable(table);
        foreach (var rule in stages.SelectMany(RulesOf)) Need(rule);
        if (isLibrary)
            foreach (var description in ownDescriptions)
                NeedDescription(description);
        return new(
            neededTypes.Select(t => types[t]).ToSeq(), neededTables.Select(Table).ToSeq(),
            neededFunctions.Select(Function).ToSeq(), neededDescriptions.Select(d => descriptions[d]!).ToSeq(), stages.ToSeq());

        void Need(object part)
        {
            foreach (var node in Nodes.All(part))
            {
                if (node is Expr expr) NeedType(expr.Type);
                if (node is Scan scan) NeedTable(scan.Table);
                if (node is Call call && neededFunctions.Add(call.Function)) Need(Function(call.Function));
                if (node is CallPiece piece) NeedDescription(piece.Description);
            }
        }

        void NeedDescription(string name)
        {
            if (neededDescriptions.Add(name)) Need(descriptions[name]!);
        }

        void NeedTable(string name)
        {
            if (!neededTables.Add(name)) return;
            foreach (var column in Table(name).Columns) NeedType(column.Type);
        }

        void NeedType(PlanType type)
        {
            switch (type)
            {
                case RefType row: NeedTable(row.Table); break;
                case RangeType range: NeedTable(range.Table); break;
                case OptionalType optional: NeedType(optional.Of); break;
                case SetType set: NeedType(set.Of); break;
                case NamedType named when neededTypes.Add(named.Name):
                    if (types[named.Name] is StructDeclaration structure)
                        foreach (var field in structure.Fields) NeedType(field.Type);
                    break;
            }
        }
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

    public bool HasFloat(PlanType type) => type switch
    {
        PrimitiveType { Kind: Primitive.F32 or Primitive.F64 } => true,
        NamedType named when Declaration(named) is StructDeclaration s => s.Fields.Any(f => HasFloat(f.Type)),
        _ => false,
    };

    public static bool IsInteger(PlanType type) =>
        type is PrimitiveType { Kind: not (Primitive.Bool or Primitive.F32 or Primitive.F64) };

    /// <summary>Whether values of a type have one order everywhere.</summary>
    public bool IsOrdered(PlanType type) =>
        IsInteger(type) || type is RefType or OptionalType { Of: RefType } or PrimitiveType { Kind: Primitive.Bool }
        || (type is NamedType named && Declaration(named) is EnumDeclaration);
}

using Canopy.Compiler.Plan;
using Canopy.Parallel;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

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
            // A function or table used in several places is reported once.
            if (!Problems.Any(p => p.Location == rejected.Diagnostic.Location && p.Id == rejected.Diagnostic.Id))
                Problems.Add(rejected.Diagnostic);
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
        symbols[name] = (INamedTypeSymbol)symbol;
        return tables[name] = ReadTable((INamedTypeSymbol)symbol, name);
    }

    /// <summary>The type of a column, a field or a value.</summary>
    public PlanType Type(ITypeSymbol type, Location? place)
    {
        var primitive = type.SpecialType switch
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
            _ => (Primitive?)null,
        };
        if (primitive is { } kind) return new PrimitiveType(kind);
        if (type.TypeKind == TypeKind.Error) throw new NotCSharp();

        if (type is INamedTypeSymbol named)
        {
            if (type.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T)
                return new OptionalType(Type(named.TypeArguments[0], place));
            if (type.Is("Ref"))
            {
                var row = new RefType(RowsOf(named, place));
                return type.NullableAnnotation == NullableAnnotation.Annotated ? new OptionalType(row) : row;
            }

            if (type.Is("Range") && type.NullableAnnotation != NullableAnnotation.Annotated) return new RangeType(RowsOf(named, place));
            if (type.Is("Set")) return new SetType(Type(named.TypeArguments[0], place));
            if (IsTable(type)) return new RefType(TableName(type));
            if (type.TypeKind == TypeKind.Enum) return Declared(named, ReadEnum);
            if (type.TypeKind == TypeKind.Struct && !type.IsTupleType && !named.IsGenericType && IsPlainStruct(named))
                return Declared(named, ReadStruct);
        }

        throw new Rejected(
            Canopy.Compiler.Problems.Type, place,
            $"Rules have no {type.ToDisplayString()}. Use bool, integers of 8 to 64 bits, float, double, enums, "
            + "positional record structs of these, Ref and Range.");
    }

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

    string RowsOf(INamedTypeSymbol type, Location? place) =>
        type.TypeArguments[0] is var rows && rows.TypeKind == TypeKind.Error ? throw new NotCSharp()
        : IsTable(rows) ? TableName(rows)
        : throw new Rejected(Canopy.Compiler.Problems.Type, place, $"{rows.Name} is not a table. Mark it with [Table] or [Fact].");

    /// <summary>Names a table without reading it, because tables refer to each other.</summary>
    string TableName(ITypeSymbol type)
    {
        if (type.SpecialType == SpecialType.System_Byte) return Bytes.Name;
        var name = Names.Of(type);
        symbols[name] = (INamedTypeSymbol)type;
        return name;
    }

    NamedType Declared(INamedTypeSymbol type, Func<INamedTypeSymbol, string, TypeDeclaration> read)
    {
        var name = Names.Of(type);
        if (!types.ContainsKey(name)) types[name] = read(type, name);
        return new(name);
    }

    TypeDeclaration ReadEnum(INamedTypeSymbol type, string name) => new EnumDeclaration(
        name, ((PrimitiveType)Type(type.EnumUnderlyingType!, type.Place())).Kind,
        type.GetMembers().OfType<IFieldSymbol>().Where(f => f.HasConstantValue)
            .Select(f => new EnumValue(f.Name, System.Convert.ToString(f.ConstantValue, System.Globalization.CultureInfo.InvariantCulture)!))
            .ToSeq());

    static bool IsPlainStruct(INamedTypeSymbol type) =>
        type.DeclaringSyntaxReferences.Length == 0 || type.IsRecord;

    TypeDeclaration ReadStruct(INamedTypeSymbol type, string name)
    {
        var fields = Positional(type).Select(p => new Column(p.Name, Type(p.Type, p.Place() ?? type.Place()))).ToSeq();
        if (fields.Count == 0 || fields.Any(f => f.Type is not (PrimitiveType or NamedType)))
            throw new Rejected(
                Canopy.Compiler.Problems.Type, type.Place(),
                $"{type.Name} must be a positional record struct of numbers, bools, enums and such structs.");
        return new StructDeclaration(name, fields);
    }

    /// <summary>The properties that a positional record struct declares, in order.</summary>
    static IReadOnlyList<IPropertySymbol> Positional(INamedTypeSymbol type)
    {
        var properties = type.GetMembers().OfType<IPropertySymbol>()
            .Where(p => !p.IsStatic && p.ExplicitInterfaceImplementations.IsEmpty).ToDictionary(p => p.Name);
        var constructor = type.InstanceConstructors.FirstOrDefault(c =>
            c.Parameters.Length > 0 && c.Parameters.Length == properties.Count
            && c.Parameters.All(p => properties.TryGetValue(p.Name, out var property)
                && SymbolEqualityComparer.Default.Equals(p.Type, property.Type)));
        return constructor is null ? [] : [.. constructor.Parameters.Select(p => properties[p.Name])];
    }

    TableDeclaration ReadTable(INamedTypeSymbol type, string name)
    {
        Rejected Bad(string message, Location? place = null) =>
            new(Canopy.Compiler.Problems.Declaration, place ?? type.Place(), message);

        if (type.DeclaringSyntaxReferences.Length > 0)
        {
            var parts = type.DeclaringSyntaxReferences.Select(r => r.GetSyntax(cancel)).OfType<TypeDeclarationSyntax>();
            var partial = parts.Any(p => p.Modifiers.Any(m => m.Text == "partial"));
            if (!type.IsRecord || !type.IsReadOnly || !partial || type.IsGenericType)
                throw Bad($"{type.Name} must be a readonly partial record struct without type parameters.");
            for (var outer = type.ContainingType; outer is not null; outer = outer.ContainingType)
                if (outer.IsGenericType || !outer.DeclaringSyntaxReferences.Select(r => r.GetSyntax(cancel))
                    .OfType<TypeDeclarationSyntax>().Any(p => p.Modifiers.Any(m => m.Text == "partial")))
                    throw Bad($"{outer.Name} must be partial and have no type parameters, because it contains the table {type.Name}.");
            for (INamedTypeSymbol? outer = type; outer is not null; outer = outer.ContainingType)
                if (outer.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Internal))
                    throw Bad($"{type.Name} must be public or internal, so that Canopy can use it.");
        }

        var columns = Positional(type).Select(p => new Column(p.Name, Type(p.Type, p.Place()))).ToSeq();
        if (columns.Count == 0)
            throw Bad($"{type.Name} must list its columns after its name, as in {type.Name}(int Size), and have no other properties.");
        foreach (var column in columns)
            if (column.Type is SetType or OptionalType { Of: not RefType })
                throw new Rejected(
                    Canopy.Compiler.Problems.Type, type.Place(),
                    $"The column {column.Name} cannot have this type. Only a Ref may be optional, and a set is a fact combined by Union.");

        if (type.Attribute("FactAttribute") is not { } fact) return new InputTable(name, columns);
        if (type.Attribute("TableAttribute") is not null) throw Bad($"{type.Name} is either a table or a fact, not both.");
        if (fact.ConstructorArguments.Length != 1 || fact.ConstructorArguments[0].Value is not int number) throw new NotCSharp();

        var combine = (Combining)number;
        var last = columns[columns.Count - 1];
        var isBool = last.Type.Equals(new PrimitiveType(Primitive.Bool));
        var hasValue = combine != Combining.Any || isBool;
        var limit = fact.Named("Limit")?.Value is int stated ? stated : 0;
        var nesting = fact.Named("Nesting")?.Value is int depth ? depth : 0;
        var place = fact.Location();
        if (limit < 0 || (limit > 0 && combine != Combining.Union)) throw Bad("Only a fact combined by Union has a limit, and it is positive.", place);
        if (nesting < 0 || (nesting > 0 && combine is Combining.Union or Combining.Sum))
            throw Bad("A nesting is positive, and a fact combined by Union or Sum has none.", place);
        if (nesting > 0 && columns.Any(c => c.Name == "Nesting")) throw Bad($"{type.Name} states a nesting, so none of its columns can have that name.", place);
        if (combine == Combining.All && !isBool) throw Bad("A fact combined by All needs a bool as its last column.", place);
        if (hasValue && last.Type is OptionalType) throw Bad($"The value {last.Name} cannot be optional. Leave the fact out instead.", place);
        if (combine == Combining.Sum && !IsInteger(last.Type))
            throw Bad("A fact combined by Sum needs an integer as its last column. The total of floating-point values depends on their order.", place);
        if (combine is Combining.Min or Combining.Max && !IsOrdered(last.Type))
            throw Bad($"A fact combined by {combine} needs an integer, enum or Ref as its last column.", place);
        foreach (var column in columns)
            if (HasFloat(column.Type) && (column != last || !hasValue || combine == Combining.Union))
                throw Bad($"{column.Name} cannot identify a fact, because floating-point equality is not identity.", place);

        var keys = columns.Count - (hasValue ? 1 : 0);
        if (keys == 1 && columns[0].Type is RefType row && row.Table != Bytes.Name && symbols[row.Table] is var target
            && Positional(target).Any(p => p.Name == type.Name))
            throw Bad($"{target.Name} has a column with the name of the fact {type.Name}, so {target.Name}.{type.Name} would mean both.");
        return new FactTable(name, columns, keys, combine, limit, nesting);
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

using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Canopy.Compiler.Generation;

/// <summary>
/// Scalar runs the rules as written. In a browser Mono runs them, which converts some numbers otherwise than .NET does: see
/// <c>Canopy.Cpu.Casts</c>. So a rule with such a conversion, in itself or in a row function that it calls, is written once more with
/// those conversions made by <c>Casts</c>, together with the row functions that it calls, and scalar calls the copy in a browser. A
/// library's row functions have their copies in the library, where the copies of other projects find them.
/// </summary>
sealed class ExactRules
{

    readonly Compilation compilation;
    readonly CancellationToken cancel;

    ExactRules(Compilation compilation, CancellationToken cancel) => (this.compilation, this.cancel) = (compilation, cancel);

    /// <summary>
    /// The namespace of the copies of a class's methods. It is inside that of the class, so that a name in a copy means what it meant where
    /// it was written.
    /// </summary>
    static string Home(INamedTypeSymbol holder) =>
        holder.ContainingNamespace.IsGlobalNamespace ? "CanopyExactly" : holder.ContainingNamespace.ToDisplayString() + ".CanopyExactly";

    /// <summary>The name of the class that has the copies of a class's methods.</summary>
    static string Copies(INamedTypeSymbol holder) =>
        new(holder.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat).Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray());

    /// <summary>The files with the copies, and the rules that have one.</summary>
    public static (IReadOnlyList<(string Name, string Code)> Files, IReadOnlyList<IMethodSymbol> Rules) Write(
        Compilation compilation, IReadOnlyList<IMethodSymbol> rules, CancellationToken cancel) => new ExactRules(compilation, cancel).Write(rules);

    (IReadOnlyList<(string, string)>, IReadOnlyList<IMethodSymbol>) Write(IReadOnlyList<IMethodSymbol> rules)
    {
        // What rules and all that they call convert, call and name is read; which of them is copied, rules say.
        var input = new Rules.CopyFinding.Input();
        var members = new List<object>();
        var numbers = new Dictionary<ISymbol, Ref<Rules.CopyMember>>(SymbolEqualityComparer.Default);
        var reading = new Stack<ISymbol>(rules);
        Ref<Rules.CopyMember> NumberOf(ISymbol symbol)
        {
            if (numbers.TryGetValue(symbol, out var known)) return known;
            members.Add(symbol);
            reading.Push(symbol);
            return numbers[symbol] = input.CopyMember.Add(new(members.Count - 1));
        }

        foreach (var rule in rules) NumberOf(rule);
        var read = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        while (reading.Count > 0)
        {
            var symbol = reading.Pop();
            if (!read.Add(symbol)) continue;
            var from = numbers[symbol];
            if (symbol is IMethodSymbol method && Declaration(method) is { } declaration) Read(from, declaration);
            var written = symbol is IMethodSymbol m ? (IEnumerable<SyntaxNode>)(Declaration(m) is { } own ? [own] : []) : ((INamedTypeSymbol)symbol).DeclaringSyntaxReferences.Select(r => r.GetSyntax(cancel));
            foreach (var part in written)
            {
                var model = compilation.GetSemanticModel(part.SyntaxTree);
                foreach (var name in part.DescendantNodes().OfType<SimpleNameSyntax>())
                {
                    var named = model.GetSymbolInfo(name, cancel).Symbol;
                    if ((named as INamedTypeSymbol ?? named?.ContainingType) is not { } type || Hidden(type.OriginalDefinition) is not { } root) continue;
                    input.CopyMention.Add(new(from, NumberOf(root)));
                }
            }
        }

        var result = OwnRules.Finish(options => Rules.CopyFinding.Run(input, Device.SingleCore, options));
        var output = result.Output ?? throw new InvalidOperationException($"Canopy's own rules did not finish: {result.Status} {result.Problem}");
        var differing = new HashSet<IMethodSymbol>(output.ConvertsOtherwise.Select(d => (IMethodSymbol)members[d.Method.Index]), SymbolEqualityComparer.Default);
        var copied = new HashSet<IMethodSymbol>(output.IsWrittenAgain.Select(d => (IMethodSymbol)members[d.Method.Index]), SymbolEqualityComparer.Default);
        List<INamedTypeSymbol> hidden = [.. output.IsTakenAlong.OrderBy(t => t.Type.Index).Select(t => (INamedTypeSymbol)members[t.Type.Index])];

        void Read(Ref<Rules.CopyMember> from, MethodDeclarationSyntax declaration)
        {
            var model = compilation.GetSemanticModel(declaration.SyntaxTree);
            foreach (var node in declaration.DescendantNodes().OfType<ExpressionSyntax>())
            {
                Converting(from, model, node);
                if (node is not InvocationExpressionSyntax invocation || model.GetSymbolInfo(invocation, cancel).Symbol is not IMethodSymbol target) continue;
                target = (target.ReducedFrom ?? target).OriginalDefinition;
                if (Declaration(target) is not null) input.CopyCall.Add(new(from, NumberOf(target)));
                else if (InLibrary(target) is not null) input.CallsLibraryCopy.Add(new(from));
            }
        }

        // The C# compiler makes the conversions of constants itself.
        void Converting(Ref<Rules.CopyMember> from, SemanticModel model, ExpressionSyntax node)
        {
            if (model.GetConstantValue(node, cancel).HasValue) return;
            var info = model.GetTypeInfo(node, cancel);
            var (type, converted) = (Plain(info.Type), Plain(info.ConvertedType));
            if (type != converted) input.CopyConversion.Add(new(from, false, IsLong(type), HasFraction(type), converted == SpecialType.System_Single, IsWhole(converted)));
            if (node is not CastExpressionSyntax cast) return;
            var of = Plain(model.GetTypeInfo(cast.Expression, cancel).Type);
            input.CopyConversion.Add(new(from, true, IsLong(of), HasFraction(of), type == SpecialType.System_Single, IsWhole(type)));
        }

        var placed = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
        var files = new List<(string, string)>();
        var exact = rules.Where(differing.Contains).ToList();
        foreach (var (group, at) in copied.Where(m => Hidden(m.ContainingType) is null).GroupBy(m => (Tree: Declaration(m)!.SyntaxTree, Holder: Copies(m.ContainingType)))
            .OrderBy(g => g.Key.Holder, StringComparer.Ordinal).ThenBy(g => g.Key.Tree.FilePath, StringComparer.Ordinal).Select((g, i) => (g, i)))
        {
            var model = compilation.GetSemanticModel(group.Key.Tree);
            var text = new StringBuilder("// <auto-generated/>\n#nullable enable\n#pragma warning disable CS1591\n");
            var declaration = Declaration(group.First())!;
            void Usings(IEnumerable<UsingDirectiveSyntax> directives)
            {
                foreach (var directive in directives.Where(d => d.GlobalKeyword.IsKind(SyntaxKind.None)))
                    text.Append(directive.WithoutTrivia().NormalizeWhitespace().ToFullString()).Append('\n');
            }

            Usings(((CompilationUnitSyntax)group.Key.Tree.GetRoot(cancel)).Usings);
            text.Append("namespace ").Append(Home(group.First().ContainingType)).Append("\n{\n");
            Usings(declaration.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().SelectMany(n => n.Usings));
            text.Append("    public static partial class ").Append(group.Key.Holder).Append("\n    {\n");
            foreach (var method in group.OrderBy(m => Declaration(m)!.SpanStart))
            {
                var rewritten = (MethodDeclarationSyntax)new Rewriter(this, model, copied).Visit(Declaration(method)!)!;
                var isRule = exact.Contains(method, SymbolEqualityComparer.Default);
                rewritten = rewritten.WithAttributeLists(default).WithLeadingTrivia().WithTrailingTrivia()
                    .WithModifiers(SyntaxFactory.TokenList(SyntaxFactory.Token(TakesHidden(method) ? SyntaxKind.PrivateKeyword : IsPublic(method) ? SyntaxKind.PublicKeyword : SyntaxKind.InternalKeyword), SyntaxFactory.Token(SyntaxKind.StaticKeyword)))
                    .WithIdentifier(SyntaxFactory.Identifier(isRule ? method.Name + "Exactly" : method.Name));
                text.Append(rewritten.NormalizeWhitespace().ToFullString()).Append('\n');
                if (isRule) Dispatch(text, method);
            }

            foreach (var type in hidden.Where(t => Copies(t.ContainingType) == group.Key.Holder && placed.Add(t)).OrderBy(t => t.Name, StringComparer.Ordinal))
                foreach (var part in type.DeclaringSyntaxReferences.Select(r => r.GetSyntax(cancel)))
                    text.Append(new Rewriter(this, compilation.GetSemanticModel(part.SyntaxTree), copied).Visit(part)!.NormalizeWhitespace().ToFullString()).Append('\n');

            text.Append("    }\n}\n");
            files.Add(($"{group.Key.Holder}.{at}.Exact.g.cs", text.ToString()));
        }

        return (files, exact);
    }

    /// <summary>What scalar calls in place of a rule: its copy in a browser, and elsewhere the rule itself.</summary>
    static void Dispatch(StringBuilder text, IMethodSymbol rule)
    {
        static string Of(ITypeSymbol type) => type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        var parameters = string.Concat(rule.Parameters.Select((p, i) => $", {Of(p.Type)} t{i}"));
        var given = string.Join(", ", rule.Parameters.Select((_, i) => $"t{i}"));
        var holder = rule.ContainingType;
        var metadata = holder.ContainingNamespace.IsGlobalNamespace ? "" : holder.ContainingNamespace.ToDisplayString() + ".";
        var nested = holder.MetadataName;
        for (var outer = holder.ContainingType; outer is not null; outer = outer.ContainingType) nested = outer.MetadataName + "+" + nested;
        var access = IsPublic(rule) ? "public" : "internal";
        text.Append($"{access} static {Of(rule.ReturnType)} {rule.Name}(object? holder{parameters}) => global::System.OperatingSystem.IsBrowser() ? {rule.Name}Exactly({given}) : {rule.Name}AsWritten(null{(given.Length == 0 ? "" : ", " + given)});\n");
        text.Append($"[global::System.Runtime.CompilerServices.UnsafeAccessor(global::System.Runtime.CompilerServices.UnsafeAccessorKind.StaticMethod, Name = \"{rule.Name}\")]\n");
        text.Append($"static extern {Of(rule.ReturnType)} {rule.Name}AsWritten([global::System.Runtime.CompilerServices.UnsafeAccessorType(\"{metadata}{nested}\")] object? holder{parameters});\n");
    }

    /// <summary>How the generated class of rules names what it calls in place of a rule.</summary>
    public static string Dispatcher(IMethodSymbol rule) => $"global::{Home(rule.ContainingType)}.{Copies(rule.ContainingType)}.{rule.Name}";

    static bool IsPublic(IMethodSymbol method)
    {
        static bool Visible(ITypeSymbol type) =>
            type is INamedTypeSymbol named
                ? named.DeclaredAccessibility == Accessibility.Public && (named.ContainingType is null || Visible(named.ContainingType)) && named.TypeArguments.All(Visible)
                : type.DeclaredAccessibility is Accessibility.Public or Accessibility.NotApplicable;
        return method.Parameters.All(p => Visible(p.Type)) && Visible(method.ReturnType);
    }

    /// <summary>The outermost type around one, or itself, that only the class around it sees, if there is one.</summary>
    INamedTypeSymbol? Hidden(INamedTypeSymbol type)
    {
        INamedTypeSymbol? found = null;
        for (var at = type; at.ContainingType is not null; at = at.ContainingType)
            if (at.DeclaredAccessibility is Accessibility.Private or Accessibility.Protected or Accessibility.ProtectedAndInternal && SymbolEqualityComparer.Default.Equals(at.ContainingAssembly, compilation.Assembly))
                found = at;
        return found;
    }

    /// <summary>Whether a method takes or gives what only its class sees, so that its copy can be seen by no more.</summary>
    bool TakesHidden(IMethodSymbol method)
    {
        bool Is(ITypeSymbol type) => type switch
        {
            INamedTypeSymbol named => Hidden(named.OriginalDefinition) is not null || named.TypeArguments.Any(Is),
            IArrayTypeSymbol array => Is(array.ElementType),
            _ => false,
        };
        return method.Parameters.Any(p => Is(p.Type)) || Is(method.ReturnType);
    }

    MethodDeclarationSyntax? Declaration(IMethodSymbol method) =>
        SymbolEqualityComparer.Default.Equals(method.ContainingAssembly, compilation.Assembly)
            ? method.DeclaringSyntaxReferences.Select(r => r.GetSyntax(cancel)).OfType<MethodDeclarationSyntax>().FirstOrDefault(d => d.Body is not null || d.ExpressionBody is not null)
            : null;

    /// <summary>The copy that a library has of one of its methods.</summary>
    IMethodSymbol? InLibrary(IMethodSymbol method) =>
        method.ContainingType is not { } holder || SymbolEqualityComparer.Default.Equals(method.ContainingAssembly, compilation.Assembly) ? null
        : method.ContainingAssembly.GetTypeByMetadataName($"{Home(holder)}.{Copies(holder)}")?.GetMembers(method.Name).OfType<IMethodSymbol>()
            .FirstOrDefault(m => m.Parameters.Length == method.Parameters.Length && m.Parameters.Zip(method.Parameters, (a, b) => SymbolEqualityComparer.Default.Equals(a.Type, b.Type)).All(s => s));

    static SpecialType Plain(ITypeSymbol? type) =>
        type is INamedTypeSymbol { TypeKind: TypeKind.Enum } named ? named.EnumUnderlyingType!.SpecialType : type?.SpecialType ?? SpecialType.None;

    static bool HasFraction(SpecialType type) => type is SpecialType.System_Single or SpecialType.System_Double;

    static bool IsLong(SpecialType type) => type is SpecialType.System_Int64 or SpecialType.System_UInt64;

    static bool IsWhole(SpecialType type) => type is >= SpecialType.System_Char and <= SpecialType.System_UInt64;

    /// <summary>A method with its conversions made by <c>Casts</c>, and all names such that they mean the same anywhere.</summary>
    sealed class Rewriter(ExactRules all, SemanticModel model, HashSet<IMethodSymbol> copied) : CSharpSyntaxRewriter
    {
        const string Casts = "global::Canopy.Cpu.Casts.";

        public override SyntaxNode? Visit(SyntaxNode? node)
        {
            var made = base.Visit(node);
            if (node is not ExpressionSyntax expression || made is not ExpressionSyntax written || model.GetConstantValue(expression, all.cancel).HasValue) return made;

            // What is named after a dot is part of the value before the dot, which is converted as a whole.
            if (node.Parent is MemberAccessExpressionSyntax access && access.Name == node) return made;
            var info = model.GetTypeInfo(expression, all.cancel);
            return IsLong(Plain(info.Type)) && Plain(info.ConvertedType) == SpecialType.System_Single ? Call("ToSingle", written).WithTriviaFrom(written) : made;
        }

        static ExpressionSyntax Call(string name, ExpressionSyntax argument) => SyntaxFactory.ParseExpression($"{Casts}{name}({argument.WithoutTrivia().NormalizeWhitespace()})");

        public override SyntaxNode? VisitCastExpression(CastExpressionSyntax node)
        {
            var (from, type) = (Plain(model.GetTypeInfo(node.Expression, all.cancel).Type), model.GetTypeInfo(node, all.cancel).Type);
            var to = Plain(type);
            var made = (CastExpressionSyntax)base.VisitCastExpression(node)!;
            if (model.GetConstantValue(node, all.cancel).HasValue) return made;
            if (IsLong(from) && to == SpecialType.System_Single) return Call("ToSingle", made.Expression).WithTriviaFrom(made);
            if (!HasFraction(from) || !IsWhole(to)) return made;
            var through = to switch { SpecialType.System_UInt32 => "ToUInt32", SpecialType.System_Int64 => "ToInt64", SpecialType.System_UInt64 => "ToUInt64", _ => "ToInt32" };

            // A smaller type takes the low bits.
            var argument = SyntaxFactory.ParseExpression($"(double)({made.Expression.WithoutTrivia().NormalizeWhitespace()})");
            var name = type!.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            return SyntaxFactory.ParseExpression($"unchecked(({name}){Call(through, argument)})").WithTriviaFrom(made);
        }

        public override SyntaxNode? VisitInvocationExpression(InvocationExpressionSyntax node)
        {
            var made = (InvocationExpressionSyntax)base.VisitInvocationExpression(node)!;
            if (model.GetSymbolInfo(node, all.cancel).Symbol is not IMethodSymbol target) return made;
            var method = (target.ReducedFrom ?? target).OriginalDefinition;
            if (all.Hidden(method.ContainingType) is not null) return made;
            var holder = copied.Contains(method) ? method.ContainingType : all.InLibrary(method)?.ContainingType is not null ? method.ContainingType : null;
            if (holder is null) return made;
            var arguments = made.ArgumentList;
            if (target.ReducedFrom is not null && made.Expression is MemberAccessExpressionSyntax on)
                arguments = arguments.WithArguments(arguments.Arguments.Insert(0, SyntaxFactory.Argument(on.Expression)));
            return made.WithExpression(SyntaxFactory.ParseExpression($"global::{Home(holder)}.{Copies(holder)}.{method.Name}")).WithArgumentList(arguments);
        }

        public override SyntaxNode? VisitIdentifierName(IdentifierNameSyntax node)
        {
            // What the class of the method has is named through it. What is named after a dot, or called, is dealt with where it is.
            if (node.Parent is MemberAccessExpressionSyntax access && access.Name == node) return node;
            if (node.Parent is QualifiedNameSyntax qualified && qualified.Right == node) return node;
            if (node.Parent is NameColonSyntax or NameEqualsSyntax) return node;
            if (model.GetSymbolInfo(node, all.cancel).Symbol is not { } symbol || symbol is IMethodSymbol || symbol.ContainingType is null) return node;
            if (symbol is not (INamedTypeSymbol or IFieldSymbol { IsStatic: true } or IPropertySymbol { IsStatic: true })) return node;
            if (all.Hidden(symbol as INamedTypeSymbol ?? symbol.ContainingType) is not null) return node;
            if (symbol is IFieldSymbol { IsConst: true, DeclaredAccessibility: Accessibility.Private, ConstantValue: { } value } constant)
                return SyntaxFactory.ParseExpression($"(({constant.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)}){SymbolDisplay.FormatPrimitive(value, true, false)})").WithTriviaFrom(node);
            var name = symbol is INamedTypeSymbol type
                ? type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)
                : $"{symbol.ContainingType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)}.{symbol.Name}";
            return SyntaxFactory.ParseName(name).WithTriviaFrom(node);
        }
    }
}

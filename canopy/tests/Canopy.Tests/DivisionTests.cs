using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;
using CommandKind = Canopy.Compiler.Rules.CommandKind;

namespace CanopyTests;

/// <summary>What the division makes of plans that rules seldom become.</summary>
public class DivisionTests
{
    static readonly PrimitiveType I32 = new(Primitive.I32);

    /// <summary>
    /// Two steps that look for the same rows by the same key, where one of them finds these in the order of their table and the other needs
    /// them in buckets. So the second cannot use what the first has, which has none.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Steps_that_find_the_same_rows_in_different_ways_do_not_share_them(bool isSolved)
    {
        var node = new RefType("N");
        var (n, x, link, o) = (new Local(node, 1), new ColumnOf(I32, new Local(node, 1), "N", "X"), new Local(new RefType("F"), 2), new Local(node, 3));
        Relation links = new Filter(new Scan("F", link), new Binary(new PrimitiveType(Primitive.Bool), BinaryKind.Less, new ColumnOf(I32, new ColumnOf(node, link, "F", "To"), "N", "X"), new Const(I32, "9")));
        var from = Seq.Of<Expr>(new ColumnOf(node, link, "F", "From"));
        var asks = new Rule("Asks", new Exists(new Fewer(new Scan("N", n), links, Seq.Of<Expr>(n), from, links, Seq.Of<Expr>(n), from, true), links, Seq.Of<Expr>(n), from), new Emit("G", Seq.Of<Expr>(n)), Seq.Of("N", "F"));
        var makes = new Rule("Makes", new Scan("N", o), new Emit("F", Seq.Of<Expr>(o, o)), Seq.Of("N"));
        var plan = new Pipeline("P", Seq.Of("N"), Seq.Of("F", "G"), new(
            Seq<TypeDeclaration>.Empty,
            Seq.Of<TableDeclaration>(
                new InputTable("N", Seq.Of(new Column("X", I32))),
                new FactTable("F", Seq.Of(new Column("From", node), new Column("To", node)), 2, Combining.Any, 0, 0),
                new FactTable("G", Seq.Of(new Column("Row", node)), 1, Combining.Any, 0, 0)),
            Seq<Function>.Empty, Seq<Description>.Empty,
            Seq.Of(new Stage(isSolved ? "(solved)" : "S", Seq.Of("N"), Seq.Of("F", "G"), Seq.Of<PlanStep>(new RunRule(makes), new RunRule(asks)))), Seq<Known>.Empty), Seq<Tiling>.Empty);
        var divided = new PlanDivision([(plan, isSolved)], isMerged: true, hasCards: true);
        foreach (var target in Enum.GetValues<Target>())
        {
            var bodies = new Bodies();
            var made = Divider.Divide(plan, target, bodies, divided, isMerged: true);
            bodies.Lower();

            // One for the step that asks. The others find the rows by where those about each row begin.
            Assert.Single(made().Commands, c => c.Do is CommandKind.Gather or CommandKind.Lookup);
        }
    }
}

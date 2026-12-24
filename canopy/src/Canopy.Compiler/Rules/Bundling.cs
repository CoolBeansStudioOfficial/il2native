using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

// Everything that what a project gives out needs, and no more: the library that others use, and each pipeline.

/// <summary>A rule of a library's stage.</summary>
[Table] public readonly partial record struct LibraryRule(Ref<StageClass> Stage, Ref<Owner> Rule);

/// <summary>A row function of the project that describes bytes. Others may use it, whether or not a rule still calls it.</summary>
[Table] public readonly partial record struct OwnDescription(Ref<Owner> Function);

/// <summary>A stage that is part of a pipeline, or of the project's library, which is no pipeline.</summary>
[Fact(Combine.Any)] public readonly partial record struct BundledStage(Ref<PipelineClass>? In, Ref<StageClass> Stage);

/// <summary>A rule or a row function that something needs.</summary>
[Fact(Combine.Any)] public readonly partial record struct BundledOwner(Ref<PipelineClass>? In, Ref<Owner> Owner);

[Fact(Combine.Any)] public readonly partial record struct BundledTable(Ref<PipelineClass>? In, Ref<Declared> Table);

[Fact(Combine.Any)] public readonly partial record struct BundledType(Ref<PipelineClass>? In, Ref<Typed> Type);

[Stage(
    Reads = [
        typeof(Declared), typeof(Typed), typeof(Field), typeof(Name), typeof(Node), typeof(Owner), typeof(Together), typeof(RuleHolder), typeof(HeldRule), typeof(StageClass), typeof(StageGiven), typeof(LibraryRule), typeof(OwnDescription),
        typeof(PipelineClass), typeof(PipelineInput), typeof(PipelineStage), typeof(PipelineOutput), typeof(IsBrokenStage), typeof(IsBrokenPipeline), typeof(RuleInStage), typeof(MadeIn)],
    Rules = [typeof(GatheringNeeds)])]
public static class Bundling
{
    [Rule] static Facts<BundledStage> OfProject(Table<StageClass> stages) => from stage in stages.Rows where stage.IsStage && stage.IsOwn && !stage.IsBrokenStage select new BundledStage(null, stage);

    [Rule] static Facts<BundledStage> OfPipelines(Table<PipelineStage> stages) => from one in stages where !one.Pipeline.IsBrokenPipeline && !one.Stage.IsBrokenStage select new BundledStage(one.Pipeline, one.Stage);
}

[Repeat(BoundedBy = "how many things need each other in a row")]
static class GatheringNeeds
{
    [Rule] static Facts<BundledOwner> OwnRules(Table<BundledStage> stages, Table<RuleInStage> rules) => from one in stages join rule in rules on one.Stage equals rule.Stage from owner in rule.Rule.Rule select new BundledOwner(one.In, owner);

    [Rule] static Facts<BundledOwner> LibraryRules(Table<BundledStage> stages, Table<LibraryRule> rules) => from one in stages join rule in rules on one.Stage equals rule.Stage select new BundledOwner(one.In, rule.Rule);

    [Rule] static Facts<BundledOwner> Descriptions(Table<OwnDescription> all) => from one in all select new BundledOwner(null, one.Function);

    [Rule]
    static Facts<BundledOwner> Functions(Table<BundledOwner> all, Table<Node> nodes, Table<Owner> owners) =>
        from one in all
        join node in nodes.Rows on one.Owner equals node.Owner
        where node.Kind is NodeKind.Call or NodeKind.CallPiece
        join function in owners.Rows on new { node.Name, one.Owner.In, Kind = OwnerKind.Function } equals new { function.Name, function.In, function.Kind }
        select new BundledOwner(one.In, function);

    [Rule] static Facts<BundledTable> Given(Table<BundledStage> stages, Table<StageGiven> given) => from one in stages join table in given on one.Stage equals table.Stage select new BundledTable(one.In, table.Table);

    [Rule] static Facts<BundledTable> Made(Table<BundledStage> stages, Table<MadeIn> made) => from one in stages join fact in made on one.Stage equals fact.Stage select new BundledTable(one.In, fact.Fact);

    [Rule] static Facts<BundledTable> Inputs(Table<PipelineInput> all) => from one in all where !one.Pipeline.IsBrokenPipeline select new BundledTable(one.Pipeline, one.Table);

    [Rule] static Facts<BundledTable> Outputs(Table<PipelineOutput> all) => from one in all where !one.Pipeline.IsBrokenPipeline select new BundledTable(one.Pipeline, one.Table);

    [Rule]
    static Facts<BundledTable> GoneOver(Table<BundledOwner> all, Table<Node> nodes) =>
        from one in all join node in nodes.Rows on one.Owner equals node.Owner where node.Kind == NodeKind.Scan from table in node.Declared select new BundledTable(one.In, table);

    [Rule] static Facts<BundledTable> OfTypes(Table<BundledType> all) => from one in all from table in one.Type.Declared select new BundledTable(one.In, table);

    [Rule] static Facts<BundledType> OfNodes(Table<BundledOwner> all, Table<Node> nodes) => from one in all join node in nodes.Rows on one.Owner equals node.Owner from type in node.Type select new BundledType(one.In, type);

    [Rule] static Facts<BundledType> OfColumns(Table<BundledTable> all) => from one in all from column in one.Table.Columns.Rows select new BundledType(one.In, column.Type);

    [Rule] static Facts<BundledType> OfFields(Table<BundledType> all) => from one in all from field in one.Type.Fields.Rows select new BundledType(one.In, field.Type);

    [Rule] static Facts<BundledType> InTypes(Table<BundledType> all) => from one in all from inside in one.Type.Of select new BundledType(one.In, inside);
}

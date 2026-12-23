using System.ComponentModel;

namespace Canopy.Scalar;

/// <summary>The plan of a rule library, packed, in its assembly, so that other projects can build on it without its source.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
[AttributeUsage(AttributeTargets.Assembly)]
public sealed class LibraryPlanAttribute(string plan) : Attribute
{
    public string Plan { get; } = plan;
}

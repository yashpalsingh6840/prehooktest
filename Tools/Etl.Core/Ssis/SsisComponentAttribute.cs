namespace Etl.Core.Ssis;

/// <summary>
/// Trace tag on a generated component method or unit class: which SSIS task or pipeline component
/// it implements. Emitted only by the domain-naming mode (<c>ssisx generate --naming domain</c>),
/// so a reviewer can map a C# member back to the exact component in the .dtsx. Carries no runtime
/// behaviour: nothing in Etl.Core reads it, it exists for tooling and for human navigation.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = false, Inherited = false)]
public sealed class SsisComponentAttribute(string name, string? kind = null) : Attribute
{
    /// <summary>The SSIS task or component name, exactly as the .dtsx spells it.</summary>
    public string Name { get; } = name;

    /// <summary>The component class short name (for example "FlatFileSource"), or null when unknown.</summary>
    public string? Kind { get; } = kind;
}

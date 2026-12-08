using System.Collections;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Ssis.Extract.Model.Package;
using Ssis.Extract.Model.Pipeline;

namespace Ssis.Extract.Codegen;

/// <summary>
/// The "silently ignored attribute" detector. Every real miss this tool has had (a disabled task,
/// precedence-constraint <c>Value</c>/<c>EvalOp</c>, Union All column mapping, Lookup duplicate
/// keys, event handlers) had the same shape: the .dtsx carried the attribute, the extractor
/// captured it, and nothing downstream ever read it -- a clean build, 0 gaps, wrong behaviour.
///
/// <para>This lists every pipeline property a package sets that the tool never reads. "Read" is
/// decided by whether the property's NAME appears as a string literal anywhere in the extractor's
/// reader or the code generator (<see cref="ReaderAndGeneratorLiterals"/>): a property is either
/// turned into a typed payload field by the reader or looked up by name by an emitter, and both
/// need the literal. It is deliberately coarse -- a name read for one component class counts for
/// all of them, so it under-reports rather than over-reports -- and purely advisory, so it can
/// never block generation. Properties with no runtime effect (designer layout, ids, descriptions)
/// are filtered by <see cref="NoRuntimeEffect"/>.</para>
/// </summary>
public static class ConsumedAttributeLedger
{
    public sealed record Finding(
        string Package,
        string ComponentClassId,
        string Property,
        int Occurrences,
        IReadOnlyList<string> Components,
        string SampleValue);

    /// <summary>Property names that describe the designer or identity, not behaviour.</summary>
    private static readonly HashSet<string> NoRuntimeEffect = new(StringComparer.OrdinalIgnoreCase)
    {
        "Description", "IdentificationString", "UsesDispositions", "ValidateExternalMetadata",
        "UserComponentTypeName", "Version", "ContactInfo", "PipelineVersion", "LocaleId",
        "CommandTimeout", "DefaultCodePage", "AlwaysUseDefaultCodePage",
    };

    private static HashSet<string>? _literals;

    /// <summary>Every string literal compiled into the reader (Ssis.Extract.Dtsx) and the generator.</summary>
    public static HashSet<string> ReaderAndGeneratorLiterals()
    {
        if (_literals is not null) return _literals;
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var asm in new[]
                 {
                     typeof(ConsumedAttributeLedger).Assembly,
                     typeof(Ssis.Extract.Dtsx.LineageBuilder).Assembly,
                 }.Distinct())
        {
            AddUserStrings(asm, set);
        }
        return _literals = set;
    }

    private static void AddUserStrings(Assembly asm, HashSet<string> into)
    {
        if (string.IsNullOrEmpty(asm.Location) || !File.Exists(asm.Location)) return;
        using var pe = new PEReader(File.OpenRead(asm.Location));
        var reader = pe.GetMetadataReader();
        var handle = MetadataTokens.UserStringHandle(0);
        while (true)
        {
            handle = reader.GetNextHandle(handle);
            if (handle.IsNil) break;
            into.Add(reader.GetUserString(handle));
        }
    }

    /// <summary>An empty, "false" or "0" value is almost always the schema default, which a package that
    /// never changed it cannot be silently misbehaving over; skipping those keeps the list to values
    /// someone actually set. (Under-reports a deliberate "0"/"false" -- accepted for a low-noise list.)</summary>
    private static bool IsDefaultLooking(PipelinePropertySpec p) =>
        !p.IsArray && (string.IsNullOrWhiteSpace(p.Value) ||
                       p.Value is "false" or "False" or "0");

    public static IReadOnlyList<Finding> Build(IEnumerable<PackageSpec> packages, ISet<string>? consumedNames = null)
    {
        consumedNames ??= ReaderAndGeneratorLiterals();
        var findings = new List<Finding>();
        foreach (var pkg in packages)
        {
            var seen = new Dictionary<(string Cls, string Prop), (List<string> Comps, int N, string Sample)>();
            Walk(pkg, "", "", new HashSet<object>(ReferenceEqualityComparer.Instance), (cls, comp, prop) =>
            {
                if (NoRuntimeEffect.Contains(prop.Name) || consumedNames.Contains(prop.Name) || IsDefaultLooking(prop)) return;
                var key = (cls, prop.Name);
                if (!seen.TryGetValue(key, out var e)) e = (new List<string>(), 0, prop.Value ?? string.Join(",", prop.ArrayElements));
                if (!e.Comps.Contains(comp)) e.Comps.Add(comp);
                seen[key] = (e.Comps, e.N + 1, e.Sample);
            });
            findings.AddRange(seen
                .OrderBy(kv => kv.Key.Cls, StringComparer.Ordinal).ThenBy(kv => kv.Key.Prop, StringComparer.Ordinal)
                .Select(kv => new Finding(pkg.ObjectName, kv.Key.Cls, kv.Key.Prop, kv.Value.N, kv.Value.Comps, kv.Value.Sample)));
        }
        return findings;
    }

    // Generic walk so the ledger does not need to know the shape of the model: whatever
    // PipelinePropertySpec appears anywhere under a component is reported against that component.
    private static void Walk(object? node, string cls, string comp, HashSet<object> visited, Action<string, string, PipelinePropertySpec> report)
    {
        if (node is null || node is string || node.GetType().IsPrimitive || node is Enum) return;
        if (node is PipelinePropertySpec p)
        {
            report(cls, comp, p);
            return;
        }
        if (node is IEnumerable items)
        {
            foreach (var i in items) Walk(i, cls, comp, visited, report);
            return;
        }
        if (!node.GetType().IsClass || !visited.Add(node)) return;
        if (node is PipelineComponentSpec c)
        {
            cls = c.ComponentClassId ?? cls;
            comp = c.Name ?? comp;
        }
        foreach (var prop in node.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (prop.GetIndexParameters().Length > 0) continue;
            object? v;
            try { v = prop.GetValue(node); } catch { continue; }
            Walk(v, cls, comp, visited, report);
        }
    }

    public static string RenderMarkdown(IReadOnlyList<Finding> findings)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("# Unconsumed package attributes");
        sb.AppendLine();
        sb.AppendLine("Pipeline properties these packages set that the extractor's reader and the code generator never read.");
        sb.AppendLine("A name appearing here does NOT mean the generated code is wrong -- many are inert -- but every past silent");
        sb.AppendLine("miss had exactly this shape, so each is worth a one-line decision: read it, or record why it has no effect.");
        sb.AppendLine("Advisory only; it never blocks generation. Coarse by design: a name read for any component counts for all.");
        sb.AppendLine();
        if (findings.Count == 0)
        {
            sb.AppendLine("None.");
            return sb.ToString();
        }
        foreach (var byPkg in findings.GroupBy(f => f.Package))
        {
            sb.AppendLine($"## {byPkg.Key}");
            sb.AppendLine();
            sb.AppendLine("| Component type | Property | Components | Example value |");
            sb.AppendLine("|---|---|---|---|");
            foreach (var f in byPkg)
            {
                var v = f.SampleValue.Replace("|", "\\|").Replace("\r", " ").Replace("\n", " ");
                if (v.Length > 60) v = v[..60] + "...";
                sb.AppendLine($"| {f.ComponentClassId} | {f.Property} | {string.Join(", ", f.Components)} | `{v}` |");
            }
            sb.AppendLine();
        }
        return sb.ToString();
    }
}

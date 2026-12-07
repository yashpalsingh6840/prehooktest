using System.Text;
using System.Text.Json;
using Ssis.Extract.Dtsx;
using Ssis.Extract.Model.Package;
using Ssis.Extract.Model.Pipeline;

namespace Ssis.Extract.Codegen;

/// <summary>
/// P3.7 (Docs/Emitter-Improvement-Plan.md): AI-proposed, human-confirmed component names read from
/// <c>&lt;fills&gt;/&lt;Package&gt;.naming.json</c> and applied by the emitter under <c>--naming domain</c> only.
///
/// <para>Shape:
/// <c>{ "names": { "&lt;SSIS component name&gt;": { "identifier": "CustomerEnrichment", "summary": "...",
/// "proposedBy": "copilot", "confirmedBy": "&lt;human&gt;", "evidenceSha256": "&lt;from the naming packet&gt;" } } }</c>.</para>
///
/// <para>An entry applies only when ALL of these hold, checked in this order (the first failure decides its status):
/// <c>confirmedBy</c> is non-empty (else <b>Unconfirmed</b>); the name matches exactly one component and is not
/// a duplicate entry, and <c>identifier</c> is a valid identifier that is not a C# keyword (else <b>Invalid</b>);
/// <c>evidenceSha256</c> equals the component's current evidence hash (else <b>Stale</b>); the identifier is not
/// already applied to another component (else <b>Collision</b>). Only then is it <b>Applied</b>.</para>
///
/// <para>Uniqueness kind: there is ONE kind, the component's method name. An applied identifier becomes the
/// method name of its task/source/destination and the config key of a source. Row type, router, lookup and
/// accumulator class names are still derived from the stripped name by the existing <see cref="NamingService"/>
/// rules, so they are not a separate namespace for overrides and are not checked separately here.</para>
///
/// <para>Evidence: a component's hash is <see cref="GapIdentity.Sha256"/> of its serialized spec slice (the
/// pipeline component, or the executable with its own children), the same text-hash construction
/// <see cref="GapSpec.EvidenceSha256"/> uses. A changed component makes its entry Stale, so a name chosen for an
/// old shape is never silently applied to a new one.</para>
/// </summary>
public static class NamingOverrides
{
    /// <summary>The outcome of one <c>naming.json</c> entry, reported in <c>generate-report.md</c>.</summary>
    public enum NamingOverrideStatus { Applied, Unconfirmed, Invalid, Collision, Stale }

    /// <summary>One entry as written in the file. Missing optional fields read as null.</summary>
    public sealed record NamingOverrideEntry(
        string ComponentName, string Identifier, string? Summary, string? ProposedBy, string? ConfirmedBy, string? EvidenceSha256);

    /// <summary>One entry's outcome, with the reason a human reads in the report.</summary>
    public sealed record NamingOverrideResult(NamingOverrideEntry Entry, NamingOverrideStatus Status, string Reason);

    /// <summary>
    /// Applied component name -> identifier, plus every entry's own outcome. <see cref="Applied"/> is the only
    /// thing the emitter consumes; <see cref="Results"/> is only for the report.
    /// </summary>
    public sealed record NamingOverrideSet(IReadOnlyDictionary<string, string> Applied, IReadOnlyList<NamingOverrideResult> Results);

    /// <summary>One component that a name can refer to: a task (executable) or a pipeline component.</summary>
    internal sealed record Candidate(string ComponentName, string Kind, object Spec, PipelineComponentSpec? Pipeline, ExecutableSpec? Executable);

    /// <summary>
    /// Reads <paramref name="path"/> (a missing file is simply no entries). A file that is not valid JSON, or
    /// has no <c>names</c> object, is reported as one Invalid result so it cannot fail silently.
    /// </summary>
    public static IReadOnlyList<NamingOverrideEntry> ReadEntries(string path, List<NamingOverrideResult> fileErrors)
    {
        if (!File.Exists(path)) return [];
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (!doc.RootElement.TryGetProperty("names", out var names) || names.ValueKind != JsonValueKind.Object)
            {
                fileErrors.Add(FileError(path, "the file has no top-level \"names\" object"));
                return [];
            }
            var entries = new List<NamingOverrideEntry>();
            foreach (var prop in names.EnumerateObject())
            {
                var v = prop.Value;
                entries.Add(new NamingOverrideEntry(
                    prop.Name, StringOf(v, "identifier") ?? "", StringOf(v, "summary"),
                    StringOf(v, "proposedBy"), StringOf(v, "confirmedBy"), StringOf(v, "evidenceSha256")));
            }
            return entries;
        }
        catch (JsonException ex)
        {
            fileErrors.Add(FileError(path, $"not valid JSON: {ex.Message}"));
            return [];
        }
    }

    /// <summary>Evaluates every entry against <paramref name="package"/>. See the type's doc comment for the rules.</summary>
    public static NamingOverrideSet Evaluate(PackageSpec package, IReadOnlyList<NamingOverrideEntry> entries, IEnumerable<NamingOverrideResult>? fileErrors = null)
    {
        var candidates = EnumerateCandidates(package).ToList();
        var applied = new Dictionary<string, string>(StringComparer.Ordinal);
        var appliedIdentifiers = new HashSet<string>(StringComparer.Ordinal);
        var seenNames = new HashSet<string>(StringComparer.Ordinal);
        var results = new List<NamingOverrideResult>(fileErrors ?? []);

        foreach (var entry in entries)
        {
            if (string.IsNullOrWhiteSpace(entry.ConfirmedBy))
            {
                results.Add(new(entry, NamingOverrideStatus.Unconfirmed,
                    "confirmedBy is empty -- a human must read the proposal and set confirmedBy before this name applies."));
                continue;
            }

            var matches = candidates.Where(c => c.ComponentName == entry.ComponentName).ToList();
            if (matches.Count == 0)
            {
                results.Add(new(entry, NamingOverrideStatus.Invalid, $"no component named '{entry.ComponentName}' exists in this package."));
                continue;
            }
            if (matches.Count > 1)
            {
                results.Add(new(entry, NamingOverrideStatus.Invalid,
                    $"{matches.Count} components are named '{entry.ComponentName}', so the name cannot identify one of them."));
                continue;
            }
            if (!seenNames.Add(entry.ComponentName))
            {
                results.Add(new(entry, NamingOverrideStatus.Invalid, "a second entry for this component name; only the first is considered."));
                continue;
            }

            var identifierError = IdentifierError(entry.Identifier);
            if (identifierError is not null)
            {
                results.Add(new(entry, NamingOverrideStatus.Invalid, identifierError));
                continue;
            }

            var currentHash = EvidenceHash(matches[0].Spec);
            if (string.IsNullOrEmpty(entry.EvidenceSha256))
            {
                results.Add(new(entry, NamingOverrideStatus.Stale,
                    $"no evidenceSha256 recorded. The component's current hash is {currentHash}; copy it from the naming packet."));
                continue;
            }
            if (!string.Equals(entry.EvidenceSha256, currentHash, StringComparison.Ordinal))
            {
                results.Add(new(entry, NamingOverrideStatus.Stale,
                    $"evidenceSha256 {entry.EvidenceSha256} no longer matches the component (now {currentHash}). The component changed since this name was chosen; re-check it against the naming packet."));
                continue;
            }

            if (!appliedIdentifiers.Add(entry.Identifier))
            {
                results.Add(new(entry, NamingOverrideStatus.Collision,
                    $"identifier '{entry.Identifier}' is already applied to another component in this package."));
                continue;
            }

            applied[entry.ComponentName] = entry.Identifier;
            results.Add(new(entry, NamingOverrideStatus.Applied, "applied."));
        }

        return new NamingOverrideSet(applied, results);
    }

    /// <summary>
    /// Writes <c>&lt;out&gt;/naming/&lt;Package&gt;.naming-packet.md</c>'s content: every component with its current domain
    /// name, insight sentence, output columns and evidence hash, plus the skeleton a reviewer copies from. Read-only.
    /// </summary>
    public static string BuildPacket(PackageSpec package, NamingService naming, NamingOverrideSet overrides)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# Naming packet -- {package.ObjectName}");
        sb.AppendLine();
        sb.AppendLine("Every component in this package, with the domain name `--naming domain` would use today and the");
        sb.AppendLine("evidence hash a `naming.json` entry must carry to apply. Answer by writing entries into");
        sb.AppendLine($"`<fills>/{package.ObjectName}.naming.json` (see `ssisx-naming.prompt.md`). Leave `confirmedBy`");
        sb.AppendLine("EMPTY when proposing; a human sets it. Never edit generated `.cs` files.");
        sb.AppendLine();
        sb.AppendLine("| Component | Kind | Current domain name | Override | Evidence SHA-256 |");
        sb.AppendLine("|---|---|---|---|---|");

        var candidates = EnumerateCandidates(package).ToList();
        var shared = candidates.GroupBy(c => c.ComponentName, StringComparer.Ordinal)
            .Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.Ordinal);

        foreach (var c in candidates)
        {
            var current = overrides.Applied.TryGetValue(c.ComponentName, out var ov)
                ? ov
                : (naming.OverrideFor(c.ComponentName) ?? PackageGenerator.SanitizeIdentifier(NamingService.Stripped(c.ComponentName).TrimStart('@')));
            var status = shared.Contains(c.ComponentName)
                ? "cannot override (name shared)"
                : overrides.Applied.ContainsKey(c.ComponentName) ? "applied" : "none";
            sb.AppendLine($"| {c.ComponentName} | {c.Kind} | {current} | {status} | `{EvidenceHash(c.Spec)}` |");
        }

        foreach (var c in candidates)
        {
            sb.AppendLine();
            sb.AppendLine($"## {c.ComponentName}");
            sb.AppendLine();
            sb.AppendLine($"- **Kind:** {c.Kind}");
            if (shared.Contains(c.ComponentName))
                sb.AppendLine("- **Note:** this name is shared by more than one component, so an override by name cannot identify one. Leave it.");
            sb.AppendLine($"- **Insight:** {Insight(c)}");
            var columns = OutputColumnNames(c.Pipeline);
            sb.AppendLine($"- **Output columns:** {(columns.Count == 0 ? "(none)" : string.Join(", ", columns))}");
            sb.AppendLine($"- **evidenceSha256:** `{EvidenceHash(c.Spec)}`");
        }

        sb.AppendLine();
        sb.AppendLine("## naming.json skeleton");
        sb.AppendLine();
        sb.AppendLine("```json");
        sb.AppendLine("{");
        sb.AppendLine("  \"names\": {");
        sb.AppendLine("    \"<SSIS component name>\": {");
        sb.AppendLine("      \"identifier\": \"<PascalCase domain name, a valid C# identifier, not a keyword>\",");
        sb.AppendLine("      \"summary\": \"<one sentence, optional>\",");
        sb.AppendLine("      \"proposedBy\": \"<your name or the tool>\",");
        sb.AppendLine("      \"confirmedBy\": \"\",");
        sb.AppendLine("      \"evidenceSha256\": \"<from the table above>\"");
        sb.AppendLine("    }");
        sb.AppendLine("  }");
        sb.AppendLine("}");
        sb.AppendLine("```");
        return sb.ToString();
    }

    /// <summary>The evidence hash of one component: <see cref="GapIdentity.Sha256"/> of its serialized spec slice.</summary>
    public static string EvidenceHash(object spec) =>
        GapIdentity.Sha256(JsonSerializer.Serialize(spec));

    /// <summary>Every task and pipeline component, in document order, that a name can refer to.</summary>
    internal static IEnumerable<Candidate> EnumerateCandidates(PackageSpec package)
    {
        foreach (var executable in PackageTree.AllExecutables(package))
        {
            if (!string.IsNullOrWhiteSpace(executable.ObjectName))
                yield return new Candidate(executable.ObjectName!, "task", executable, null, executable);

            if (executable.DataFlowTask is null) continue;
            foreach (var component in executable.DataFlowTask.Pipeline.Components)
            {
                yield return new Candidate(component.Name, ComponentKind(component), component, component, null);
            }
        }
    }

    private static string ComponentKind(PipelineComponentSpec component) =>
        component.ComponentClassId.Contains("Source", StringComparison.OrdinalIgnoreCase) ? "source"
        : component.ComponentClassId.Contains("Destination", StringComparison.OrdinalIgnoreCase) ? "destination"
        : "transform";

    private static string Insight(Candidate c) =>
        c.Pipeline is not null ? ComponentInsight.Describe(c.Pipeline)
        : !string.IsNullOrWhiteSpace(c.Executable?.Description) ? c.Executable!.Description!
        : "(control-flow task)";

    private static List<string> OutputColumnNames(PipelineComponentSpec? component)
    {
        var names = new List<string>();
        if (component is null) return names;
        foreach (var output in component.Outputs)
            foreach (var column in output.Columns)
                names.Add(column.Name);
        return names;
    }

    /// <summary>Null when the identifier is valid; otherwise the reason it is not.</summary>
    private static string? IdentifierError(string identifier)
    {
        if (string.IsNullOrWhiteSpace(identifier)) return "identifier is empty.";
        var sanitized = PackageGenerator.SanitizeIdentifier(identifier);
        if (sanitized == "@" + identifier) return $"'{identifier}' is a C# keyword.";
        if (sanitized != identifier) return $"'{identifier}' is not a valid identifier; use '{sanitized}' or another name without spaces or punctuation.";
        return null;
    }

    private static NamingOverrideResult FileError(string path, string reason) =>
        new(new NamingOverrideEntry(Path.GetFileName(path), "", null, null, null, null),
            NamingOverrideStatus.Invalid, $"naming.json could not be read: {reason}.");

    private static string? StringOf(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}

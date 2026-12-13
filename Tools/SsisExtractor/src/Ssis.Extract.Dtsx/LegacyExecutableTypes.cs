using System.Text.RegularExpressions;

namespace Ssis.Extract.Dtsx;

/// <summary>
/// Normalizes a legacy-spelled control-flow <c>ExecutableType</c> (SQL Server 2012-era
/// <c>.dtsx</c> files that were never re-saved by a newer designer) to the canonical
/// <c>Microsoft.X</c> form every dispatch branch in <see cref="DtsxPackageReader"/> and the code
/// generator matches against verbatim. The same problem <see cref="LegacyComponentIds"/> solves for
/// pipeline components, one level up.
///
/// Two spellings, both observed on a real client package (CPC2N600):
/// <list type="bullet">
/// <item><c>SSIS.&lt;Name&gt;.N</c> -- e.g. <c>SSIS.Pipeline.3</c> for a Data Flow Task. The
/// trailing <c>.N</c> is a per-task redesign counter, so it is stripped rather than hardcoded.</item>
/// <item>An assembly-qualified .NET type name -- e.g.
/// <c>Microsoft.SqlServer.Dts.Tasks.ExecuteSQLTask.ExecuteSQLTask, Microsoft.SqlServer.SQLTask,
/// Version=11.0.0.0, Culture=neutral, PublicKeyToken=89845dcd8080cc91</c>. The class's own simple
/// name is what the canonical form is built from; the assembly and version are dropped.</item>
/// </list>
///
/// Deliberately an allowlist, not a pattern applied to anything that looks similar: a task name not
/// listed here is returned UNCHANGED, so an unrecognized task still surfaces as an unrecognized
/// task rather than being guessed into a canonical type it may not be. The SQL Server 2005/2008
/// format (<c>SSIS.Package.2</c>, <c>DTS:Property</c> elements) is a different file layout entirely
/// and is not handled here.
/// </summary>
internal static class LegacyExecutableTypes
{
    /// <summary>Simple names this table is willing to canonicalize as <c>Microsoft.{name}</c>.</summary>
    private static readonly HashSet<string> KnownTasks = new(StringComparer.Ordinal)
    {
        "ExecuteSQLTask", "ScriptTask", "FileSystemTask", "ExecutePackageTask",
        "ExecuteProcess", "ExpressionTask", "SendMailTask",
    };

    private static readonly Regex VersionedProgId = new(
        @"^SSIS\.(?<name>[A-Za-z]+)(\.\d+)?$", RegexOptions.Compiled);

    private static readonly Regex AssemblyQualified = new(
        @"^Microsoft\.SqlServer\.Dts\.Tasks\.(?<ns>[A-Za-z]+)\.(?<name>[A-Za-z]+)\s*,", RegexOptions.Compiled);

    public static string Normalize(string raw)
    {
        var progId = VersionedProgId.Match(raw);
        if (progId.Success)
        {
            var name = progId.Groups["name"].Value;
            // "Pipeline" is the Data Flow Task; the others are tasks named like their canonical form.
            if (name == "Pipeline" || KnownTasks.Contains(name)) return "Microsoft." + name;
        }

        var qualified = AssemblyQualified.Match(raw);
        if (qualified.Success && KnownTasks.Contains(qualified.Groups["name"].Value))
            return "Microsoft." + qualified.Groups["name"].Value;

        return raw;
    }
}

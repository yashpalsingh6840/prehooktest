using Ssis.Extract.Dtsx;
using Ssis.Extract.Model.Package;
using Ssis.Extract.Model.Pipeline;

namespace Ssis.Extract.Codegen;

/// <summary>
/// P3.2 (Docs/Emitter-Improvement-Plan.md, Appendix F): builds the batch <see cref="NamingService"/>
/// that <c>--naming domain</c> uses. Only data-flow SOURCES are registered, because a row type is the
/// only name P3.2 migrates and only a source carries one (F.2 "Row type").
///
/// <para>A source whose noun cannot be resolved is left out entirely, so
/// <see cref="NamingService.RowTypeName"/> returns null for it and its call site keeps the ssis name:
/// a file path that is an expression rather than a literal, a SQL statement that does not read exactly
/// one table (see <see cref="NamingService.SqlCommandSingleTable"/>), and any source type F.2 has no
/// rule for (ADO NET). Aggregate, Merge Join and Union row types have no F.2 rule at all and are never
/// registered either.</para>
/// </summary>
public static class NamingComponentBuilder
{
    /// <summary>Registers every resolvable data-flow source in the package, across all executables.</summary>
    public static NamingService Build(PackageSpec package, IReadOnlyDictionary<string, string>? overridesByComponentName = null)
    {
        var components = new List<NamingService.NamingComponent>();
        foreach (var executable in PackageTree.AllExecutables(package))
        {
            if (executable.DataFlowTask?.Pipeline is not { } pipeline) continue;
            var dataFlowName = executable.ObjectName ?? executable.RefId;
            foreach (var component in pipeline.Components)
            {
                var (format, noun) = SourceFormatAndNoun(package, component);
                if (format == NamingService.NamingFormat.None || noun is null) continue;
                components.Add(new NamingService.NamingComponent(
                    component.RefId, component.Name, dataFlowName, NamingService.NamingRole.Source, format, noun));
            }
        }
        return new NamingService(components, overridesByComponentName);
    }

    private static (NamingService.NamingFormat Format, string? Noun) SourceFormatAndNoun(PackageSpec package, PipelineComponentSpec component)
    {
        if (component.FlatFileSource is { } flatFile)
            return (NamingService.NamingFormat.Csv, FileNoun(package, flatFile.ConnectionName));

        // An XML source has no connection manager: its file is the literal XmlDataPath, unless a variable supplies it.
        if (component.XmlSource is { } xml)
            return (NamingService.NamingFormat.Xml,
                string.IsNullOrWhiteSpace(xml.XmlDataVariable) ? LastSegment(xml.XmlDataPath) : null);

        if (component.OleDbSource is { } oleDb)
            return (NamingService.NamingFormat.Sql, SqlNoun(oleDb.SqlCommand, oleDb.OpenRowset));

        if (component.ExcelSource is { } excel)
            return (NamingService.NamingFormat.Excel, SqlNoun(excel.SqlCommand, excel.OpenRowset));

        return (NamingService.NamingFormat.None, null);
    }

    /// <summary>The table a SQL source reads: the single FROM table of its SqlCommand when it has one,
    /// else its OpenRowset (table or worksheet name). A SqlCommand that does not resolve to one table gives
    /// null rather than falling back to OpenRowset, which would name a table the statement does not read.</summary>
    private static string? SqlNoun(string? sqlCommand, string? openRowset)
    {
        if (!string.IsNullOrWhiteSpace(sqlCommand)) return NamingService.SqlCommandSingleTable(sqlCommand);
        return string.IsNullOrWhiteSpace(openRowset) ? null : openRowset;
    }

    /// <summary>The file name (with extension) of a literal connection-manager path, or null when the path
    /// is missing or not a literal (an expression-driven path has no static file name to name a type after).</summary>
    private static string? FileNoun(PackageSpec package, string? connectionName)
    {
        if (connectionName is null) return null;
        return LastSegment(package.ConnectionManagers.FirstOrDefault(cm => cm.ObjectName == connectionName)?.Parsed?.FilePath);
    }

    /// <summary>The text after the last path separator (either style), or null for a missing/empty path.</summary>
    private static string? LastSegment(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var slash = path.LastIndexOfAny(['\\', '/']);
        var fileName = slash >= 0 ? path[(slash + 1)..] : path;
        return fileName.Length == 0 ? null : fileName;
    }
}

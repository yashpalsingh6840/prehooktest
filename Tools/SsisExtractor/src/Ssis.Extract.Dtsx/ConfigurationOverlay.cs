using System.Xml.Linq;
using Ssis.Extract.Model.Package;
using Ssis.Extract.Model.Shared;

namespace Ssis.Extract.Dtsx;

/// <summary>
/// Applies a legacy XML package configuration (<c>ConfigurationType=1</c>, a <c>.dtsConfig</c>
/// file) onto an already-extracted <see cref="PackageSpec"/>, the way the SSIS runtime does
/// before a package runs. Only the two override targets that change generated code are applied:
/// a connection manager's <c>ConnectionString</c>/<c>ServerName</c>/<c>InitialCatalog</c>/
/// <c>UserName</c> and a variable's <c>Value</c>. Anything else is reported, never guessed.
/// Passwords in a configured value are redacted exactly like a design-time one.
/// </summary>
public static class ConfigurationOverlay
{
    public sealed record Outcome(string ConfigName, string? FilePath, int AppliedCount, List<string> Notes);

    public static List<Outcome> Apply(PackageSpec package, IEnumerable<string> extraSearchDirs, bool noRedact = false)
    {
        var outcomes = new List<Outcome>();
        var dirs = new List<string>();
        var dtsxDir = Path.GetDirectoryName(package.SourceDtsxPath);
        if (!string.IsNullOrEmpty(dtsxDir)) dirs.Add(dtsxDir);
        dirs.AddRange(extraSearchDirs.Where(d => !string.IsNullOrWhiteSpace(d)));

        foreach (var config in package.Configurations)
        {
            if (config.ConfigurationType != "1" || string.IsNullOrWhiteSpace(config.ConfigurationString)) continue;
            var name = config.ObjectName ?? "(unnamed)";
            var file = Locate(config.ConfigurationString!, dirs);
            if (file is null) continue;

            var notes = new List<string>();
            var applied = 0;
            XDocument doc;
            try { doc = XDocument.Load(file); }
            catch (Exception ex) { outcomes.Add(new Outcome(name, file, 0, [$"could not parse '{file}': {ex.Message}"])); continue; }

            foreach (var entry in doc.Descendants("Configuration"))
            {
                var path = (string?)entry.Attribute("Path");
                var value = entry.Element("ConfiguredValue")?.Value;
                if (path is null || value is null) continue;
                if (ApplyOne(package, path, value, noRedact, notes)) applied++;
            }

            if (applied > 0) package.AppliedConfigurations.Add(name);
            outcomes.Add(new Outcome(name, file, applied, notes));
        }
        return outcomes;
    }

    private static string? Locate(string configured, List<string> dirs)
    {
        if (Path.IsPathRooted(configured) && File.Exists(configured)) return configured;
        var fileName = Path.GetFileName(configured.Replace('\\', Path.DirectorySeparatorChar));
        foreach (var dir in dirs)
        {
            foreach (var candidate in new[] { Path.Combine(dir, configured), Path.Combine(dir, fileName) })
                if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    private static bool ApplyOne(PackageSpec package, string path, string value, bool noRedact, List<string> notes)
    {
        // \Package.Connections[Name].Properties[Prop]  /  \Package.Variables[User::Name].Properties[Value]
        var m = System.Text.RegularExpressions.Regex.Match(path,
            @"^\\Package\.(?<kind>Connections|Variables)\[(?<name>[^\]]+)\]\.Properties\[(?<prop>[^\]]+)\]$");
        if (!m.Success) { notes.Add($"not applied (unsupported target): {path}"); return false; }

        var name = m.Groups["name"].Value;
        var prop = m.Groups["prop"].Value;

        if (m.Groups["kind"].Value == "Variables")
        {
            var i = package.Variables.FindIndex(v => string.Equals($"{v.Namespace}::{v.ObjectName}", name, StringComparison.OrdinalIgnoreCase)
                                                    || string.Equals(v.ObjectName, name, StringComparison.OrdinalIgnoreCase));
            if (i < 0 || prop != "Value") { notes.Add($"not applied (variable or property not found): {path}"); return false; }
            var v = package.Variables[i];
            package.Variables[i] = new VariableSpec
            {
                Namespace = v.Namespace, ObjectName = v.ObjectName, DtsId = v.DtsId, CreationName = v.CreationName,
                DeclaredDataTypeRaw = v.DeclaredDataTypeRaw, DeclaredDataTypeName = v.DeclaredDataTypeName,
                Value = value, EvaluateAsExpression = v.EvaluateAsExpression, Expression = v.Expression,
                ReadOnly = v.ReadOnly, IncludeInDebugDump = v.IncludeInDebugDump, OwningContainerRefId = v.OwningContainerRefId,
            };
            return true;
        }

        var ci = package.ConnectionManagers.FindIndex(c => string.Equals(c.ObjectName, name, StringComparison.OrdinalIgnoreCase));
        if (ci < 0) { notes.Add($"not applied (connection manager not found): {path}"); return false; }
        var cm = package.ConnectionManagers[ci];

        string? raw = cm.UnredactedConnectionString ?? cm.ConnectionString;
        switch (prop)
        {
            case "ConnectionString": raw = value; break;
            case "ServerName": raw = SetKey(raw, ["Data Source", "Server"], value); break;
            case "InitialCatalog": raw = SetKey(raw, ["Initial Catalog", "Database"], value); break;
            case "UserName": raw = SetKey(raw, ["User ID", "UID"], value); break;
            default: notes.Add($"not applied (unsupported connection property '{prop}'): {path}"); return false;
        }

        var isFlat = cm.CreationName is "FLATFILE" or "MULTIFLATFILE";
        package.ConnectionManagers[ci] = new ConnectionManagerSpec
        {
            ObjectName = cm.ObjectName, RefId = cm.RefId, DtsId = cm.DtsId, Description = cm.Description,
            CreationName = cm.CreationName, Scope = cm.Scope,
            ConnectionString = raw is null ? null : DtsxPackageReader.RedactConnectionString(raw),
            UnredactedConnectionString = noRedact ? raw : null,
            WasRedacted = cm.WasRedacted || (raw is not null && DtsxPackageReader.RedactConnectionString(raw) != raw),
            Parsed = raw is null ? cm.Parsed : DtsxPackageReader.ParseConnectionString(raw, isFlat, cm.CreationName == "EXCEL"),
            DelayValidation = cm.DelayValidation, RetainSameConnection = cm.RetainSameConnection,
            PropertyExpressions = cm.PropertyExpressions, FlatFileFormat = cm.FlatFileFormat,
            EncryptedProperties = cm.EncryptedProperties,
        };
        return true;
    }

    /// <summary>Replaces (or appends) one key in a ';'-separated connection string.</summary>
    private static string SetKey(string? raw, string[] keys, string value)
    {
        var parts = (raw ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries).ToList();
        var idx = parts.FindIndex(p => keys.Any(k => p.TrimStart().StartsWith(k + "=", StringComparison.OrdinalIgnoreCase)));
        var replacement = $"{keys[0]}={value}";
        if (idx >= 0) parts[idx] = replacement; else parts.Add(replacement);
        return string.Join(";", parts) + ";";
    }
}

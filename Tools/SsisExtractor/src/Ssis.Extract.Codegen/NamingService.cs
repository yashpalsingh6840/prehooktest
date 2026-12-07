using System.Text;

namespace Ssis.Extract.Codegen;

/// <summary>
/// P3.1 naming rules (Docs/Emitter-Improvement-Plan.md, Appendix F). Pure: no call site uses this yet.
///
/// Decisions recorded from the orchestrator (they override the F.1/F.2 prose where it conflicts with F.4):
/// 1. SQL task method names get NO verb prefix: <c>SQL_TruncateEnriched</c> becomes <c>TruncateEnriched</c>.
/// 2. A single word whose lowercase form is a C# reserved keyword is escaped as <c>@keyword</c> and skips
///    capitalisation (F.4 #20: <c>class</c> becomes <c>@class</c>). Any other input is capitalised per F.1.
/// 3. Collisions (F.3): within one namespace (stripped names, row types, method names), the component with
///    the lowest RefId (ordinal) keeps the bare name. Every other colliding component is qualified with its
///    owning Data Flow Task's stripped name when that DFT differs from the leader's DFT. When the owning DFTs
///    are the same (or the qualified name still collides), a numeric suffix 2, 3, ... is used (F.4 #31).
/// 4. The batch API is <see cref="NamingService(IEnumerable{NamingComponent})"/>. Lookups are by RefId.
///    The single-name helpers (<see cref="RouterName"/>, <see cref="LookupClass"/>, ...) take the raw
///    SSIS component name and need no batch.
/// 5. Every returned identifier passes through <see cref="PackageGenerator.SanitizeIdentifier"/>.
/// </summary>
public sealed class NamingService
{
    /// <summary>Role of a component. Only the roles the P3.1 rules distinguish are listed.</summary>
    public enum NamingRole { Source, Destination, Task, Other }

    /// <summary>Source format. Decides the row-type suffix and how the noun is extracted.</summary>
    public enum NamingFormat { None, Csv, Sql, Excel, Xml }

    /// <param name="RefId">Stable identifier; ordering for collisions is ordinal on this value.</param>
    /// <param name="ComponentName">The SSIS component name, for example <c>FF_SRC_Customers</c>.</param>
    /// <param name="DataFlowName">The owning Data Flow Task name, for example <c>DFT_DerivedAndSplit</c>.</param>
    /// <param name="Role">Role of the component.</param>
    /// <param name="Format">Source format (None for non-sources).</param>
    /// <param name="SourceNoun">File name (Csv/Xml/Excel), sheet name (Excel, with or without <c>$</c>), or table (Sql).</param>
    public sealed record NamingComponent(
        string RefId,
        string ComponentName,
        string DataFlowName,
        NamingRole Role,
        NamingFormat Format = NamingFormat.None,
        string? SourceNoun = null);

    // Longest first, so FF_SRC wins over FF and CSPLIT wins over CS (F.1).
    private static readonly string[] Prefixes =
    {
        "FF_SRC", "FFSRC", "FF_DST", "FFDST", "OLESRC", "OLE_SRC", "OLEDST", "OLE_DST", "ADO_SRC", "ADO_DST",
        "EXCEL_SRC", "XML_SRC", "DFT", "DER", "DCONV", "DC", "CSPLIT", "CS", "LKP", "AGG", "MRG", "MJ", "MCAST",
        "UNION", "UA", "SORT", "SCR", "SQL", "EST", "FST", "SEQ", "FEL", "FLC", "EXPR", "CNT", "RC", "SCD", "OLECMD",
    };

    private static readonly string[] PrefixesLongestFirst =
        Prefixes.OrderByDescending(p => p.Length).ThenBy(p => p, StringComparer.Ordinal).ToArray();

    // Normalised (letters and digits only, uppercase) names of SSIS default component names.
    private static readonly HashSet<string> SsisDefaultNames = new(StringComparer.Ordinal)
    {
        "OLEDBSOURCE", "OLEDBDESTINATION", "FLATFILESOURCE", "FLATFILEDESTINATION",
        "EXCELSOURCE", "XMLSOURCE", "ADONETSOURCE", "ADONETDESTINATION",
    };

    private readonly Dictionary<string, string> _stripped;
    private readonly Dictionary<string, string> _method;
    private readonly Dictionary<string, string> _rowType;
    private readonly Dictionary<string, NamingComponent> _byRefId;
    private readonly IReadOnlyDictionary<string, string> _overrides;

    /// <summary>Builds every batch-level name once, so collisions are resolved across the whole batch.
    /// <paramref name="overridesByComponentName"/> (P3.7, <c>naming.json</c>) is consulted FIRST: an applied
    /// identifier replaces the derived stripped and method names of the component with that SSIS name.</summary>
    public NamingService(IEnumerable<NamingComponent> components, IReadOnlyDictionary<string, string>? overridesByComponentName = null)
    {
        var list = components.ToList();
        _byRefId = list.ToDictionary(c => c.RefId, StringComparer.Ordinal);
        _overrides = overridesByComponentName ?? new Dictionary<string, string>();

        _stripped = ResolveCollisions(
            list.Select(c => (c, Candidate: Sanitize(Overridden(c, StrippedOrNoun)))));

        _method = ResolveCollisions(
            list.Select(c => (c, Candidate: Sanitize(Overridden(c, MethodBase)))));

        _rowType = ResolveCollisions(
            list.Where(c => c.Format != NamingFormat.None)
                .Select(c => (c, Candidate: Sanitize(EntityName(c) + SuffixFor(c.Format)))));
    }

    /// <summary>The collision-resolved stripped name (F.2 Lookup/Accumulator/Router base, F.4 #31).</summary>
    public string Name(string refId) => _stripped[refId];

    /// <summary>P3.5 (Appendix F.2 config keys): the stripped name, or null when the component was never registered
    /// (no F.2 rule for it, or not a data-flow source at all).</summary>
    public string? TryName(string refId) => _stripped.TryGetValue(refId, out var n) ? n : null;

    /// <summary>The collision-resolved method name (F.2 Source Read+Noun, Destination Write+Entity, Task name).</summary>
    public string MethodName(string refId) => _method[refId];

    /// <summary>P3.7: the applied <c>naming.json</c> identifier for an SSIS component name, or null when none applies.
    /// Used by the emitter for components that are not registered in this batch (tasks, destinations).</summary>
    public string? OverrideFor(string componentName) => _overrides.TryGetValue(componentName, out var ov) ? ov : null;

    private string Overridden(NamingComponent c, Func<NamingComponent, string> derived) =>
        _overrides.TryGetValue(c.ComponentName, out var ov) ? ov : derived(c);

    /// <summary>The collision-resolved row type name (F.2 Row type), or null when the component has no format.</summary>
    public string? RowTypeName(string refId) => _rowType.TryGetValue(refId, out var n) ? n : null;

    /// <summary>The singular entity name derived from the noun (F.2 Row type stem, F.4 #28-#30).</summary>
    public string EntityName(string refId) => EntityName(_byRefId[refId]);

    // ---------------------------------------------------------------- single-name helpers (F.2 unit classes)

    /// <summary>F.4 #4: <c>CSPLIT_Validity</c> becomes <c>ValidityRouter</c>.</summary>
    public static string RouterName(string componentName) => Stripped(componentName) + "Router";

    /// <summary>F.4 #5: output <c>Valid</c> with entity <c>CustomerEnriched</c> becomes <c>ValidCustomerEnrichedTransform</c>.</summary>
    public static string BranchTransform(string outputName, string entity) =>
        Pascal(outputName) + Pascal(entity) + "Transform";

    /// <summary>F.4 #6 and #32: <c>LKP_Country</c> becomes <c>CountryLookup</c>. <c>LKP_CountryCache</c> becomes <c>CountryCacheLookup</c>.</summary>
    public static string LookupClass(string componentName) => Stripped(componentName) + "Lookup";

    /// <summary>F.4 #6: the lookup field, <c>_</c> plus camel case of the stripped name plus <c>Lookup</c>.</summary>
    public static string LookupField(string componentName)
    {
        var stripped = Stripped(componentName);
        var camel = stripped.Length == 0 ? "" : char.ToLowerInvariant(stripped[0]) + stripped[1..];
        return "_" + camel + "Lookup";
    }

    /// <summary>F.4 #7: <c>AGG_ByRegion</c> becomes <c>ByRegionAccumulator</c>.</summary>
    public static string Accumulator(string componentName) => Stripped(componentName) + "Accumulator";

    /// <summary>F.4 #8: <c>DCONV_Types</c> becomes <c>TypesConversion</c>.</summary>
    public static string Conversion(string componentName) => Stripped(componentName) + "Conversion";

    /// <summary>F.4 #9: <c>SORT_Canada</c> becomes <c>CanadaSortOrder</c>.</summary>
    public static string SortOrder(string componentName) => Stripped(componentName) + "SortOrder";

    /// <summary>F.4 #10: the mapper for <c>MRG_CustomerContacts</c> is <c>CustomerContactsMapper</c>.</summary>
    public static string MapperName(string componentName) => Stripped(componentName) + "Mapper";

    /// <summary>
    /// P3.2 (F.2 Row type, noun from a SqlCommand): the single table a SQL statement reads, when it
    /// reads exactly one. Returns null when the statement has zero or several FROM keywords, a JOIN,
    /// or any parenthesis (a subquery or function call); the caller then falls back to its ssis name.
    /// Schema and brackets are stripped, so <c>SELECT ID FROM [dbo].[X] WHERE ...</c> gives <c>X</c>.
    /// </summary>
    public static string? SqlCommandSingleTable(string? sql)
    {
        if (string.IsNullOrWhiteSpace(sql)) return null;
        if (sql.Contains('(') || FromKeyword.Matches(sql).Count != 1 || JoinKeyword.IsMatch(sql)) return null;
        var match = FromTable.Match(sql);
        if (!match.Success) return null;
        var table = match.Groups["table"].Value.Replace("[", "").Replace("]", "");
        return table.Length == 0 ? null : table;
    }

    private static readonly System.Text.RegularExpressions.Regex FromKeyword =
        new(@"\bFROM\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static readonly System.Text.RegularExpressions.Regex JoinKeyword =
        new(@"\bJOIN\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    // At most two qualifiers (db.schema.table, schema.table, table); the table is the last segment. A segment
    // is either bracketed (may contain spaces, e.g. [Customer Export Log]) or a bare word.
    private static readonly System.Text.RegularExpressions.Regex FromTable =
        new(@"\bFROM\s+(?:(?:\[[^\]]+\]|\w+)\.){0,2}(?<table>\[[^\]]+\]|\w+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>F.4 #36: <c>OLECMD_SetFlag</c> gets the unit class <c>SetFlagCommand</c>.</summary>
    public static string CommandUnit(string componentName) => Stripped(componentName) + "Command";

    /// <summary>F.4 #37: <c>SCD_DimCustomer</c> gets the unit class <c>DimCustomerScd</c>.</summary>
    public static string ScdUnit(string componentName) => Stripped(componentName) + "Scd";

    /// <summary>F.6.1: the static holder class for a Derived Column, <c>DER_Enrich</c> becomes <c>EnrichDerivation</c>.</summary>
    public static string DerivationClass(string componentName) => Stripped(componentName) + "Derivation";

    /// <summary>F.6.2: the Merge Join row type, <c>MRG_CustomerContacts</c> becomes <c>CustomerContactsRow</c>.
    /// The mapper keeps <see cref="MapperName"/> (F.4 #10).</summary>
    public static string MergeJoinRow(string componentName) => Stripped(componentName) + "Row";

    /// <summary>F.6.3: the Lookup unit class (logic over the cache), <c>LKP_Country</c> becomes <c>CountryLookupUnit</c>.
    /// The cache class itself keeps <see cref="LookupClass"/> (F.4 #6).</summary>
    public static string LookupUnit(string componentName) => Stripped(componentName) + "LookupUnit";

    /// <summary>F.6.4: the flat-file destination entity, from the owning Data Flow Task name:
    /// <c>DFT_ExportCustomers</c> becomes <c>ExportCustomersRecord</c>. Its transform is <c>{Entity}Transform</c>.</summary>
    public static string FlatFileRecord(string dataFlowName) => Stripped(dataFlowName) + "Record";

    /// <summary>F.6.5 and F.6.6: a Multicast or SCD branch transform, <c>MCAST_FixedRows</c> + output <c>Output 1</c>
    /// becomes <c>FixedRowsOutput1Transform</c>; <c>SCD_DimCustomer</c> + <c>Changing Attribute Updates</c> becomes
    /// <c>DimCustomerChangingAttributeUpdatesTransform</c>.</summary>
    public static string BranchOutputTransform(string componentName, string outputName) =>
        Stripped(componentName) + Pascal(outputName) + "Transform";

    /// <summary>F.6.7: the Percentage Sampling router is the F.2 stripped name plus <c>Router</c>, so
    /// <c>PCT_Sample</c> becomes <c>PCTSampleRouter</c>. <c>PCT</c> and <c>MC</c> are NOT in the F.1 prefix list,
    /// so they survive stripping (deliberate: F.1 is not extended in P3.9a). Adding them is a separate decision.</summary>
    public static string SamplingRouterName(string componentName) => Stripped(componentName) + "Router";

    /// <summary>F.6 batch rule: resolves unit-name candidates across one package with the F.3 collision rules
    /// (lowest RefId keeps the bare name; others take the owning Data Flow qualifier, then a numeric suffix).
    /// Pure and deterministic (ordinal RefId order), so two generations of one package match (D10).</summary>
    public static IReadOnlyDictionary<string, string> ResolveUnitNames(IEnumerable<(NamingComponent Component, string Candidate)> items) =>
        ResolveCollisions(items.Select(i => (i.Component, Candidate: Sanitize(i.Candidate))));

    // ---------------------------------------------------------------- F.1 stripping and PascalCase

    /// <summary>F.1: the stripped, PascalCase name, with no collision handling. Keywords are escaped as <c>@kw</c>.
    /// Returns an empty string for an SSIS default name (for example "OLE DB Source"), so the caller uses the noun.</summary>
    public static string Stripped(string componentName)
    {
        if (IsSsisDefault(componentName)) return "";
        var remainder = StripPrefix(componentName);
        if (remainder.Length > 0 && remainder.All(char.IsLetterOrDigit))
        {
            var lower = remainder.ToLowerInvariant();
            if (IsKeyword(lower)) return "@" + lower;
        }
        return Pascal(remainder);
    }

    /// <summary>F.1: removes one leading prefix from <see cref="Prefixes"/>, matched case-insensitively and
    /// followed by <c>_</c> or <c>-</c>. In the prefix, <c>_</c> matches either separator. Returns the input unchanged when none matches.</summary>
    public static string StripPrefix(string name)
    {
        foreach (var p in PrefixesLongestFirst)
        {
            if (name.Length <= p.Length || !IsSeparator(name[p.Length])) continue;
            if (PrefixMatches(name, p)) return name[(p.Length + 1)..];
        }
        return name;
    }

    /// <summary>F.1: split on non-alphanumerics and camel boundaries, then capitalise each part.
    /// <c>CustomerID</c> stays <c>CustomerID</c>, <c>1stLoad</c> stays <c>1stLoad</c>.</summary>
    public static string Pascal(string text)
    {
        var tokens = new List<string>();
        var current = new StringBuilder();

        void Flush()
        {
            if (current.Length > 0) tokens.Add(current.ToString());
            current.Clear();
        }

        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (!char.IsLetterOrDigit(c)) { Flush(); continue; }
            if (i > 0 && char.IsUpper(c) && (char.IsLower(text[i - 1]) || char.IsDigit(text[i - 1]))) Flush();
            current.Append(c);
        }
        Flush();

        return string.Concat(tokens.Select(t => char.ToUpperInvariant(t[0]) + t[1..]));
    }

    /// <summary>F.3 singularisation: <c>ies</c> to <c>y</c>; <c>sses</c> to <c>ss</c>; <c>xes</c> to <c>x</c>;
    /// otherwise a trailing <c>s</c> is dropped unless the word ends in <c>ss</c>, <c>us</c> or <c>is</c>.</summary>
    public static string Singular(string word)
    {
        if (word.Length > 3 && word.EndsWith("ies", StringComparison.Ordinal)) return word[..^3] + "y";
        if (word.EndsWith("sses", StringComparison.Ordinal)) return word[..^2];
        if (word.EndsWith("xes", StringComparison.Ordinal)) return word[..^2];
        if (word.EndsWith("s", StringComparison.Ordinal)
            && !word.EndsWith("ss", StringComparison.Ordinal)
            && !word.EndsWith("us", StringComparison.Ordinal)
            && !word.EndsWith("is", StringComparison.Ordinal))
        {
            return word[..^1];
        }
        return word;
    }

    // ---------------------------------------------------------------- internals

    private static string Sanitize(string raw) => PackageGenerator.SanitizeIdentifier(raw);

    private static string StrippedOrNoun(NamingComponent c)
    {
        var stripped = Stripped(c.ComponentName);
        return stripped.Length > 0 ? stripped : Pascal(NounOf(c));
    }

    private static string MethodBase(NamingComponent c) => c.Role switch
    {
        NamingRole.Source => "Read" + StrippedOrNoun(c),
        NamingRole.Destination => "Write" + (Stripped(c.ComponentName).Length > 0
            ? Stripped(c.ComponentName)
            : EntityName(c)),
        _ => StrippedOrNoun(c),
    };

    private static string EntityName(NamingComponent c) => Singular(Pascal(NounOf(c)));

    private static string SuffixFor(NamingFormat format) => format switch
    {
        NamingFormat.Csv => "CsvRow",
        NamingFormat.Sql => "SqlRow",
        NamingFormat.Excel => "ExcelRow",
        NamingFormat.Xml => "XmlRow",
        _ => "",
    };

    /// <summary>The noun with format-specific decoration removed: the extension, the Excel <c>$</c>, the SQL
    /// brackets and schema.</summary>
    private static string NounOf(NamingComponent c)
    {
        var noun = c.SourceNoun ?? "";
        switch (c.Format)
        {
            case NamingFormat.Csv:
            case NamingFormat.Xml:
                return StripExtension(noun);
            case NamingFormat.Excel:
                return StripExtension(noun.TrimEnd('$'));
            case NamingFormat.Sql:
                var unbracketed = noun.Replace("[", "").Replace("]", "");
                var dot = unbracketed.LastIndexOf('.');
                return dot >= 0 ? unbracketed[(dot + 1)..] : unbracketed;
            default:
                return noun;
        }
    }

    private static string StripExtension(string name)
    {
        var dot = name.LastIndexOf('.');
        if (dot <= 0) return name;
        var extension = name[(dot + 1)..];
        var looksLikeExtension = extension.Length <= 5 && extension.All(char.IsLetterOrDigit);
        return looksLikeExtension ? name[..dot] : name;
    }

    private static bool IsSsisDefault(string componentName)
    {
        var normalised = new string(componentName.Where(char.IsLetterOrDigit).ToArray()).ToUpperInvariant();
        return SsisDefaultNames.Contains(normalised);
    }

    private static bool IsSeparator(char c) => c == '_' || c == '-';

    private static bool PrefixMatches(string name, string prefix)
    {
        for (var i = 0; i < prefix.Length; i++)
        {
            var expected = prefix[i];
            var actual = name[i];
            if (expected == '_')
            {
                if (!IsSeparator(actual)) return false;
            }
            else if (char.ToUpperInvariant(actual) != expected)
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>True when the lowercase word is a C# reserved keyword. SanitizeIdentifier is the single
    /// source of truth for that set, so the check reuses it rather than copying the list.</summary>
    private static bool IsKeyword(string lowerWord) => Sanitize(lowerWord) == "@" + lowerWord;

    /// <summary>F.3: candidates grouped by name. The lowest RefId keeps the name. Others take the qualifier
    /// of their owning DFT when it differs from the leader's, else a numeric suffix. Numeric suffixes are
    /// also the fallback when the qualified name still collides.</summary>
    private static Dictionary<string, string> ResolveCollisions(IEnumerable<(NamingComponent C, string Candidate)> items)
    {
        var ordered = items.OrderBy(i => i.C.RefId, StringComparer.Ordinal).ToList();
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        var used = new HashSet<string>(StringComparer.Ordinal);
        var groups = ordered.GroupBy(i => i.Candidate, StringComparer.Ordinal).ToList();

        // Pass 1: every name that is not a collision follower, plus each group's leader.
        foreach (var group in groups)
        {
            var leader = group.First();
            result[leader.C.RefId] = group.Key;
            used.Add(group.Key);
        }

        // Pass 2: followers, in RefId order within each group.
        foreach (var group in groups)
        {
            var leader = group.First();
            foreach (var follower in group.Skip(1))
            {
                string? name = null;
                if (!string.IsNullOrEmpty(follower.C.DataFlowName)
                    && !string.Equals(follower.C.DataFlowName, leader.C.DataFlowName, StringComparison.Ordinal))
                {
                    var qualified = Stripped(follower.C.DataFlowName) + follower.Candidate;
                    if (used.Add(qualified)) name = qualified;
                }
                if (name is null)
                {
                    var n = 2;
                    while (!used.Add(follower.Candidate + n)) n++;
                    name = follower.Candidate + n;
                }
                result[follower.C.RefId] = name;
            }
        }

        return result;
    }
}

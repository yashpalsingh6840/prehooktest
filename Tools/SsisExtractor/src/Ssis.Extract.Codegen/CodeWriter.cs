namespace Ssis.Extract.Codegen;

/// <summary>
/// Minimal indent-aware line emitter, built for <see cref="PackageClassEmitter"/> (the emitter
/// rewrite, see <c>Docs/Emitter-Rewrite-Plan.md</c>) so per-method emission doesn't hand-track a
/// "    " indent string at every call site the way the old flat-script <see cref="ProgramEmitter"/>
/// did. Every <see cref="Line"/> is indented at the writer's CURRENT level; <see cref="OpenBlock"/>/
/// <see cref="CloseBlock"/> write an Allman-style "{"/"}" pair (matching this project's own
/// generated-code convention everywhere else) and step the level; <see cref="Indent"/>/
/// <see cref="Dedent"/> are the bare primitive for a construct that needs indentation without a
/// brace pair (an array initializer's own element list, e.g.).
/// </summary>
public sealed class CodeWriter
{
    private readonly List<string> _lines = [];
    private int _indent;

    public void Line(string text = "") =>
        _lines.Add(text.Length == 0 ? "" : new string(' ', _indent * 4) + text);

    public void Blank() => _lines.Add("");

    /// <summary>Appends an ALREADY-INDENTED line verbatim, bypassing this writer's own indent
    /// level -- for splicing one writer's finished, self-contained output (e.g. a container
    /// method's own body, built at its own indent level) into another.</summary>
    public void RawLine(string alreadyFormattedLine) => _lines.Add(alreadyFormattedLine);

    public void Indent() => _indent++;
    public void Dedent() => _indent--;

    /// <summary>Writes <paramref name="header"/>, then an opening brace on its own line, then
    /// increases the indent level for everything written until the matching <see cref="CloseBlock"/>.</summary>
    public void OpenBlock(string header)
    {
        Line(header);
        Line("{");
        _indent++;
    }

    /// <summary>Decreases the indent level, then writes <paramref name="closingText"/> (default
    /// "}") -- pass e.g. "});" to close a block that is itself one argument of an enclosing call.</summary>
    public void CloseBlock(string closingText = "}")
    {
        _indent--;
        Line(closingText);
    }

    /// <summary>The longest line <see cref="CallWithArgs"/> writes on one line before it breaks
    /// the arguments out one per line. Measured including the current indent.</summary>
    public const int MaxCallLineLength = 120;

    /// <summary>Writes <c>prefix(arg1, arg2, ...)suffix</c>. When that fits within
    /// <see cref="MaxCallLineLength"/> (measured with the current indent) and no argument spans
    /// several lines, it is one line. Otherwise the opening <c>prefix(</c> goes on its own line,
    /// each argument goes on its own indented line (a multi-line argument keeps its own relative
    /// indentation), and <c>)suffix</c> closes the call. The output is a pure function of its inputs.</summary>
    public void CallWithArgs(string prefix, IReadOnlyList<string> args, string suffix, int maxLength = MaxCallLineLength)
    {
        var singleLine = prefix + "(" + string.Join(", ", args) + ")" + suffix;
        var fits = _indent * 4 + singleLine.Length <= maxLength;
        if (fits && args.All(a => !a.Contains('\n')))
        {
            Line(singleLine);
            return;
        }

        Line(prefix + "(");
        _indent++;
        for (var i = 0; i < args.Count; i++)
        {
            var comma = i < args.Count - 1 ? "," : "";
            var argLines = args[i].Split('\n');
            for (var j = 0; j < argLines.Length; j++)
            {
                var isLastArgLine = j == argLines.Length - 1;
                Line(argLines[j] + (isLastArgLine ? comma : ""));
            }
        }
        _indent--;
        Line(")" + suffix);
    }
    /// <summary>The number of columns the current indent level occupies (4 per level).</summary>
    public int IndentColumns => _indent * 4;

    /// <summary>Writes one XML doc summary. Kept on a single line when it fits within
    /// <paramref name="maxLength"/> (the generator's own 160-column limit); otherwise
    /// word-wrapped across several <c>///</c> lines, each at most <paramref name="wrapWidth"/>
    /// columns including the indent. Never breaks inside a word, so an XML entity is never split.</summary>
    public void DocSummary(string xmlEscapedText, int maxLength = 160, int wrapWidth = 120)
    {
        const string open = "/// <summary>";
        const string close = "</summary>";
        var single = open + xmlEscapedText + close;
        if (IndentColumns + single.Length <= maxLength)
        {
            Line(single);
            return;
        }

        var lines = new List<string>();
        var current = open;
        var hasWord = false;
        foreach (var word in xmlEscapedText.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = hasWord ? current + " " + word : current + word;
            if (hasWord && IndentColumns + candidate.Length > wrapWidth)
            {
                lines.Add(current);
                current = "/// " + word;
            }
            else
            {
                current = candidate;
            }
            hasWord = true;
        }
        lines.Add(current + close);
        foreach (var line in lines) Line(line);
    }

    /// <summary>Breaks a C# expression into pieces no wider than <paramref name="maxLength"/>
    /// characters, breaking only at a token boundary: after a comma, or before a ternary, a
    /// concatenation or a logical operator. Never breaks inside a string literal. C# treats line
    /// breaks as whitespace, so joining the pieces with a newline and indentation leaves the expression
    /// unchanged. An expression with no safe boundary inside the budget is returned as one piece.</summary>
    public static IReadOnlyList<string> BreakExpression(string expression, int maxLength)
    {
        var boundaries = new SortedSet<int>();
        var inString = false;
        for (var i = 0; i < expression.Length; i++)
        {
            var c = expression[i];
            if (inString)
            {
                if (c == '\\') i++;
                else if (c == '"') inString = false;
                continue;
            }
            if (c == '"') { inString = true; continue; }
            if (c == ',' && i + 2 < expression.Length && expression[i + 1] == ' ')
                boundaries.Add(i + 2);
            else if (c == ' ' && i + 2 < expression.Length && expression[i + 2] == ' ' && "?:+&|".Contains(expression[i + 1]))
                boundaries.Add(i + 1);
        }

        var pieces = new List<string>();
        var pos = 0;
        while (pos < expression.Length)
        {
            var best = -1;
            foreach (var b in boundaries)
            {
                if (b <= pos) continue;
                if (b - pos > maxLength) break;
                best = b;
            }
            if (best < 0) best = boundaries.FirstOrDefault(b => b > pos, expression.Length);
            pieces.Add(expression[pos..best].TrimEnd());
            pos = best;
            while (pos < expression.Length && expression[pos] == ' ') pos++;
        }
        return pieces;
    }

    /// <summary>Renders <c>{header} =&gt; {expression};</c> on one line when it fits within
    /// <paramref name="maxLength"/>; otherwise the expression goes on continuation lines four columns
    /// deeper than the header. Returns the text, which may span several lines.</summary>
    public static string ExpressionMember(string header, string expression, int maxLength = 160)
    {
        var single = header + " => " + expression + ";";
        if (single.Length <= maxLength) return single;
        var indent = header.Length - header.TrimStart().Length;
        var pad = new string(' ', indent + 4);
        var pieces = BreakExpression(expression, maxLength - indent - 4);
        var body = pieces.Select((p, i) => pad + p + (i == pieces.Count - 1 ? ";" : ""));
        return header + " =>\n" + string.Join("\n", body);
    }

    public IReadOnlyList<string> Lines => _lines;

    public string Render() => Rendering.JoinLines(_lines);
}

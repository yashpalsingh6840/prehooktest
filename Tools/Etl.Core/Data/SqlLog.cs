using Microsoft.Extensions.Logging;

namespace Etl.Core.Data;

/// <summary>
/// One place every Execute SQL-style step logs the statement it is about to run. Logs the
/// statement text and the parameter COUNT always; parameter VALUES only when
/// <paramref name="logValues"/> is true (bound from <c>Pipeline:LogParameterValues</c>, default
/// false). A value is a file name, a key, or other run data that can be sensitive, so it is
/// rendered as <c>***</c> unless an operator explicitly opts in.
/// </summary>
public static class SqlLog
{
    public static void Log(ILogger logger, string step, string sql, object?[]? parameters, bool logValues)
    {
        var count = parameters?.Length ?? 0;
        if (count == 0)
        {
            logger.LogInformation("{Step}: executing {Sql}", step, sql);
            return;
        }

        var rendered = logValues
            ? string.Join(", ", parameters!.Select(p => p?.ToString() ?? "NULL"))
            : string.Join(", ", parameters!.Select(_ => "***"));

        logger.LogInformation("{Step}: executing {Sql} with {ParameterCount} parameter(s) [{ParameterValues}]",
            step, sql, count, rendered);
    }
}

using System.Diagnostics;
using Etl.Core.Abstractions;
using Etl.Core.Data;
using Etl.Core.Storage;
using Microsoft.Extensions.Logging;

namespace Etl.Core.Pipeline;

/// <summary>
/// Runs one statement per file matching <paramref name="action"/>'s own Folder/FileSpec/Recurse --
/// the ONE loop-body shape the SSIS-to-C# generator supports for a ForEach File Enumerator (see
/// <see cref="ForEachFileLoopAction"/>'s own doc comment for why every other shape is a
/// generation gap instead of being modeled here).
///
/// <para><paramref name="buildStatement"/> returns the SQL text AND its parameter values for the
/// current file. A file name must reach the database as a PARAMETER, never spliced into the SQL
/// text: when <c>Params</c> is non-empty the statement runs through
/// <see cref="IUnitOfWork.ExecuteSqlAsync(string, object?[], CancellationToken)"/>. The legacy
/// string-only constructor is kept for callers that have no parameters to pass; it runs through
/// the plain <see cref="IUnitOfWork.ExecuteSqlAsync(string, CancellationToken)"/> overload.</para>
///
/// <para>Files are enumerated in ordinal-sorted order for determinism. Every iteration runs inside
/// the SAME transaction as every other step -- one failing iteration rolls back every prior one.</para>
/// </summary>
public sealed class ForEachLoopStep(
    string name,
    ForEachFileLoopAction action,
    Func<string, (string Sql, object?[] Params)> buildStatement,
    ILogger<ForEachLoopStep> logger,
    IFileStore? fileStore = null,
    bool logParameterValues = false) : ILoadTask
{
    /// <summary>Legacy form: a statement with no parameters.</summary>
    public ForEachLoopStep(
        string name,
        ForEachFileLoopAction action,
        Func<string, string> buildSql,
        ILogger<ForEachLoopStep> logger,
        IFileStore? fileStore = null,
        bool logParameterValues = false)
        : this(name, action, file => (buildSql(file), Array.Empty<object?>()), logger, fileStore, logParameterValues)
    {
    }

    public string Name => name;

    public async Task<StepResult> RunAsync(IUnitOfWork uow, LoadContext load, CancellationToken ct)
    {
        var stopwatch = Stopwatch.StartNew();
        var files = await (fileStore ?? LocalFileStore.Instance).ListAsync(action.Folder, action.FileSpec, action.Recurse, ct);

        long iterations = 0;
        foreach (var path in files)
        {
            var currentFile = action.NameMode switch
            {
                ForEachFileNameMode.NameAndExtension => Path.GetFileName(path),
                ForEachFileNameMode.NameOnly => Path.GetFileNameWithoutExtension(path),
                _ => path,
            };

            var (sql, parameters) = buildStatement(currentFile);
            // The file name is run data like any parameter value: it is logged only when values are opted in.
            logger.LogInformation("{Step}: iteration {Iteration}{File}", name, iterations + 1, logParameterValues ? $" for {currentFile}" : "");
            SqlLog.Log(logger, name, sql, parameters, logParameterValues);

            if (parameters.Length > 0)
                await uow.ExecuteSqlAsync(sql, parameters, ct);
            else
                await uow.ExecuteSqlAsync(sql, ct);

            iterations++;
        }

        return new StepResult(name, 0, iterations, stopwatch.Elapsed);
    }
}

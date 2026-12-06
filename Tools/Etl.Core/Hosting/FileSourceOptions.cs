using System.Text.RegularExpressions;
using Etl.Core.Storage;
using Microsoft.Extensions.Options;

namespace Etl.Core.Hosting;

/// <summary>
/// Fails startup on Linux when a configured <see cref="FileSourceEntry"/> still carries a Windows
/// path (a drive letter, a UNC prefix, or a backslash). SSIS on Windows accepted these silently;
/// on Linux they would only fail later, at the first file access, with a "not found" that hides
/// the real cause. Skipped entirely when the package reads from S3, where paths are object keys.
/// </summary>
public sealed class FileSourceOptionsValidator(IFileStore store) : IValidateOptions<FileSourceOptions>
{
    private static readonly Regex DriveLetter = new(@"^[A-Za-z]:", RegexOptions.Compiled);

    public ValidateOptionsResult Validate(string? name, FileSourceOptions options)
    {
        if (OperatingSystem.IsWindows()) return ValidateOptionsResult.Success;
        if (store is not LocalFileStore) return ValidateOptionsResult.Success;

        var failures = new List<string>();
        foreach (var (key, entry) in options.Files)
        {
            var folder = entry.SourceFolder;
            if (DriveLetter.IsMatch(folder) || folder.StartsWith(@"\\", StringComparison.Ordinal) || folder.Contains('\\'))
                failures.Add(
                    $"FileSource:Files:{key}:SourceFolder is a Windows path ('{folder}'). " +
                    $"Override it for Linux (env var FileSource__Files__{key}__SourceFolder=/data/...).");

            if (entry.SourceFileName.Contains('\\'))
                failures.Add(
                    $"FileSource:Files:{key}:SourceFileName contains a Windows path separator ('{entry.SourceFileName}'). " +
                    "Linux file names do not split on '\\'.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}

/// <summary>One named Flat File Source: the folder/filename pair SSIS would have carried as a
/// pair of project/package parameters.</summary>
public sealed class FileSourceEntry
{
    public required string SourceFolder { get; init; }
    public required string SourceFileName { get; init; }

    public string ResolvedPath => Path.Combine(SourceFolder, SourceFileName);
}

/// <summary>
/// Replaces SSIS's SourceFolder/SourceFileName project and package parameters.
/// </summary>
/// <remarks>
/// An earlier version of this type carried exactly one <see cref="FileSourceEntry"/>'s worth of
/// properties directly, so a package needing more than one Flat File Source (LoadReferenceData,
/// with Department + Designation) had no way to use it and invented its own bespoke options type
/// instead -- exactly the per-package divergence this skeleton exists to close. This version
/// holds any number of named entries, keyed by whatever name a package's Program.cs chooses
/// (e.g. "Employees", or "Department"/"Designation"), so every package binds the same
/// "FileSource" configuration section shape regardless of how many sources it has.
/// </remarks>
public sealed class FileSourceOptions
{
    public Dictionary<string, FileSourceEntry> Files { get; init; } = new();

    public FileSourceEntry this[string name] =>
        Files.TryGetValue(name, out var entry)
            ? entry
            : throw new KeyNotFoundException(
                $"No FileSource entry named '{name}' is configured. Configured entries: " +
                string.Join(", ", Files.Keys));
}

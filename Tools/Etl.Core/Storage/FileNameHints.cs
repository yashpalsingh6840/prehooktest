namespace Etl.Core.Storage;

/// <summary>
/// Helps a "file not found" message point at the likely typo when the only difference is letter
/// case. Linux file names are case-sensitive while SSIS on Windows matched them regardless of
/// case, so a package that worked on the client's Windows box can fail on Linux with a message
/// that otherwise looks like the file is simply missing.
/// </summary>
public static class FileNameHints
{
    /// <summary>
    /// The actual name of a file in <paramref name="path"/>'s folder that differs from its file
    /// name only by case, or null when there is no such file. Local file system only -- an object
    /// store's keys are not folders, so callers must not ask this for an S3 path.
    /// </summary>
    public static string? CaseInsensitiveMatch(string path)
    {
        var name = Path.GetFileName(path);
        if (string.IsNullOrEmpty(name)) return null;

        var folder = Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(folder)) folder = ".";
        if (!Directory.Exists(folder)) return null;

        var options = new EnumerationOptions { IgnoreInaccessible = true };
        string? match = null;
        foreach (var candidate in Directory.EnumerateFiles(folder, "*", options))
        {
            var candidateName = Path.GetFileName(candidate);
            if (candidateName == name) return null; // exact file exists -- not a case problem
            if (string.Equals(candidateName, name, StringComparison.OrdinalIgnoreCase)) match ??= candidateName;
        }
        return match;
    }

    /// <summary>
    /// The sentence to append to a "file not found" message: empty when there is no case-only match
    /// (or the store is not the local file system), otherwise the "Did you mean" hint.
    /// </summary>
    public static string NotFoundSuffix(IFileStore store, string path)
    {
        if (store is not LocalFileStore) return "";
        var actual = CaseInsensitiveMatch(path);
        return actual is null
            ? ""
            : $" Did you mean '{actual}'? Linux file names are case-sensitive.";
    }
}

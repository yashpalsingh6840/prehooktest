using System.Text.Json;

namespace Ssis.Extract.Codegen;

/// <summary>
/// A <c>generate-settings.json</c> problem, located by JSON path (e.g. <c>$.packages.LoadX.sql.port</c>).
/// Surfaced by <c>ssisx generate --settings</c> as exit 2 with the path in the message.
/// </summary>
public sealed class GenerateSettingsException(string jsonPath, string message) : Exception($"{jsonPath}: {message}")
{
    public string JsonPath { get; } = jsonPath;
}

/// <summary><c>logging</c>. <c>Provider</c>/<c>Sinks</c>/<c>FilePath</c> are validated and carried for a later
/// Serilog round (Chunk D); only <c>Level</c> and <c>IncludeScopes</c> are emitted into appsettings.json today.</summary>
public sealed record LoggingSettings(string? Provider, IReadOnlyList<string>? Sinks, string? FilePath, string? Level, bool? IncludeScopes);

/// <summary><c>storage</c>. Maps onto <c>Etl.Core.Storage.StorageOptions</c>: useS3 -> UseS3 (the runtime switch, emitted
/// as written and false by default), bucket/region/prefix/serviceUrl/forcePathStyle -> the same-named options. <c>mode</c>
/// decides whether a package is S3-capable at all (<c>s3</c>); <c>local</c> folders apply to the FileSource entries.</summary>
public sealed record StorageSettings(
    string? Mode, string? Bucket, string? Region, string? Prefix,
    bool? UseS3 = null, string? ServiceUrl = null, bool? ForcePathStyle = null, LocalFolderSettings? Local = null);

/// <summary><c>storage.local</c>. Local folders that replace the .dtsx-derived FileSource SourceFolder: <c>inputFolder</c> for
/// entries that READ files (flat file / Excel / XML sources, ForEach loop folders), <c>outputFolder</c> for entries that WRITE
/// (flat file destinations, File System task destinations). Blank (unset) leaves the .dtsx path unchanged.</summary>
public sealed record LocalFolderSettings(string? InputFolder, string? OutputFolder);

/// <summary><c>sql</c>. Deliberately has no password: secrets live in User Secrets or an environment variable only.</summary>
public sealed record SqlSettings(string? Server, string? Database, string? AuthMode, string? UserId, bool? Encrypt, bool? TrustServerCertificate);

/// <summary><c>notifications.smtp</c>. Maps onto <c>Etl.Core.Notifications.NotificationOptions</c>: host -> SmtpHost,
/// port -> SmtpPort, senderAddress -> FromAddress, useSsl -> UseSsl.</summary>
public sealed record SmtpSettings(string? Host, int? Port, string? SenderAddress, bool? UseSsl);

/// <summary><c>notifications</c>. <c>SendEmail</c> maps onto <c>Notification:SendEmail</c> (emitted as written, false by default:
/// a generated package never mails unless the settings explicitly say so). <c>OnSuccess</c>/<c>OnFailure</c> have no Etl.Core
/// binding; they are applied at generation time by emitting the corresponding recipient list empty when false.</summary>
public sealed record NotificationSettings(
    bool? SendEmail, bool? OnSuccess, bool? OnFailure,
    IReadOnlyList<string>? OnSuccessRecipients, IReadOnlyList<string>? OnFailureRecipients, SmtpSettings? Smtp);

/// <summary>One scope's worth of settings (the <c>defaults</c> block, or one <c>packages.&lt;name&gt;</c> block).
/// Every leaf is nullable: null means "not set at this scope".</summary>
public sealed record GenerateSettingsScope(LoggingSettings? Logging, StorageSettings? Storage, SqlSettings? Sql, NotificationSettings? Notifications, string? TimeZone = null)
{
    public static GenerateSettingsScope Empty { get; } = new(null, null, null, null);
}

/// <summary>
/// The parsed, validated <c>generate-settings.json</c>. Read-only input: ssisx never writes this file.
/// Strict by design -- an unknown key, a wrong type, an out-of-range value or any key named like a password
/// rejects the whole file, so a typo can never silently fall back to a default.
/// </summary>
public sealed class GenerateSettings
{
    private static readonly string[] RootKeys = ["defaults", "packages"];
    private static readonly string[] ScopeKeys = ["logging", "storage", "sql", "notifications", "timeZone"];
    private static readonly string[] LoggingKeys = ["provider", "sinks", "filePath", "level", "includeScopes"];
    private static readonly string[] StorageKeys = ["mode", "bucket", "region", "prefix", "useS3", "serviceUrl", "forcePathStyle", "local"];
    private static readonly string[] LocalKeys = ["inputFolder", "outputFolder"];
    private static readonly string[] SqlKeys = ["server", "database", "authMode", "userId", "encrypt", "trustServerCertificate"];
    private static readonly string[] NotificationKeys = ["sendEmail", "onSuccess", "onFailure", "onSuccessRecipients", "onFailureRecipients", "smtp"];
    private static readonly string[] SmtpKeys = ["host", "port", "senderAddress", "useSsl"];

    private static readonly string[] LogLevels = ["Trace", "Debug", "Information", "Warning", "Error", "Critical"];

    public static GenerateSettings Empty { get; } = new(GenerateSettingsScope.Empty, new Dictionary<string, GenerateSettingsScope>(StringComparer.OrdinalIgnoreCase));

    private readonly Dictionary<string, GenerateSettingsScope> _packages;

    private GenerateSettings(GenerateSettingsScope defaults, Dictionary<string, GenerateSettingsScope> packages)
    {
        Defaults = defaults;
        _packages = packages;
    }

    public GenerateSettingsScope Defaults { get; }

    /// <summary>The package names that have an override block, as written in the file.</summary>
    public IReadOnlyCollection<string> PackageNames => _packages.Keys;

    /// <summary>The effective settings for one package: its own block merged over <see cref="Defaults"/>, leaf by leaf
    /// (a package value wins; an unset package value falls through to the default). A package with no block gets the defaults.</summary>
    public GenerateSettingsScope ForPackage(string packageName) =>
        _packages.TryGetValue(packageName, out var own) ? Merge(Defaults, own) : Defaults;

    public static GenerateSettings Load(string path)
    {
        var json = File.ReadAllText(path);
        return Parse(json);
    }

    public static GenerateSettings Parse(string json)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Disallow, AllowTrailingCommas = false, MaxDepth = 32 });
        }
        catch (JsonException ex)
        {
            throw new GenerateSettingsException("$", $"not valid JSON: {ex.Message}");
        }

        using (doc)
        {
            var root = doc.RootElement;
            RejectSecrets(root, "$");

            var rootProps = ObjectProps(root, "$", RootKeys);
            var defaults = rootProps.TryGetValue("defaults", out var d) ? ParseScope(d, "$.defaults") : GenerateSettingsScope.Empty;

            var packages = new Dictionary<string, GenerateSettingsScope>(StringComparer.OrdinalIgnoreCase);
            if (rootProps.TryGetValue("packages", out var pk))
            {
                if (pk.ValueKind != JsonValueKind.Object) throw new GenerateSettingsException("$.packages", "must be an object keyed by package name");
                foreach (var p in pk.EnumerateObject())
                {
                    var path = $"$.packages.{p.Name}";
                    if (string.IsNullOrWhiteSpace(p.Name)) throw new GenerateSettingsException("$.packages", "a package name must not be empty");
                    if (packages.ContainsKey(p.Name)) throw new GenerateSettingsException(path, "duplicate package name (names are matched case-insensitively)");
                    packages[p.Name] = ParseScope(p.Value, path);
                }
            }

            return new GenerateSettings(defaults, packages);
        }
    }

    // ---- scope / section parsing -------------------------------------------------------------

    private static GenerateSettingsScope ParseScope(JsonElement el, string path)
    {
        var props = ObjectProps(el, path, ScopeKeys);
        return new GenerateSettingsScope(
            props.TryGetValue("logging", out var l) ? ParseLogging(l, $"{path}.logging") : null,
            props.TryGetValue("storage", out var s) ? ParseStorage(s, $"{path}.storage") : null,
            props.TryGetValue("sql", out var q) ? ParseSql(q, $"{path}.sql") : null,
            props.TryGetValue("notifications", out var n) ? ParseNotifications(n, $"{path}.notifications") : null,
            TimeZone(props, path));
    }

    /// <summary>The zone GETDATE() is evaluated in. Must be an id this machine knows (IANA such as America/Toronto, or a Windows id);
    /// an unknown id is rejected here rather than failing the generated package at run time.</summary>
    private static string? TimeZone(Dictionary<string, JsonElement> p, string path)
    {
        var s = Text(p, path, "timeZone");
        if (s is null) return null;
        if (!TimeZoneInfo.TryFindSystemTimeZoneById(s, out _))
            throw new GenerateSettingsException($"{path}.timeZone", $"'{s}' is not a time zone id this machine knows (use e.g. America/Toronto or UTC)");
        return s;
    }

    private static LoggingSettings ParseLogging(JsonElement el, string path)
    {
        var p = ObjectProps(el, path, LoggingKeys);
        return new LoggingSettings(
            OneOf(p, path, "provider", "ilogger", "serilog"),
            Sinks(p, path),
            Text(p, path, "filePath"),
            OneOf(p, path, "level", LogLevels),
            Bool(p, path, "includeScopes"));
    }

    private static StorageSettings ParseStorage(JsonElement el, string path)
    {
        var p = ObjectProps(el, path, StorageKeys);
        LocalFolderSettings? local = null;
        if (p.TryGetValue("local", out var lo))
        {
            var lp = ObjectProps(lo, $"{path}.local", LocalKeys);
            local = new LocalFolderSettings(Text(lp, $"{path}.local", "inputFolder"), Text(lp, $"{path}.local", "outputFolder"));
        }

        return new StorageSettings(
            OneOf(p, path, "mode", "local", "s3"),
            Text(p, path, "bucket"),
            Text(p, path, "region"),
            Text(p, path, "prefix"),
            Bool(p, path, "useS3"),
            HttpUrl(p, path, "serviceUrl"),
            Bool(p, path, "forcePathStyle"),
            local);
    }

    private static SqlSettings ParseSql(JsonElement el, string path)
    {
        var p = ObjectProps(el, path, SqlKeys);
        return new SqlSettings(
            Text(p, path, "server"),
            Text(p, path, "database"),
            OneOf(p, path, "authMode", "Windows", "SqlServer"),
            Text(p, path, "userId"),
            Bool(p, path, "encrypt"),
            Bool(p, path, "trustServerCertificate"));
    }

    private static NotificationSettings ParseNotifications(JsonElement el, string path)
    {
        // The rename is called out by name: a plain "unknown key" would leave a reader guessing what replaced it.
        if (el.ValueKind == JsonValueKind.Object && el.TryGetProperty("enabled", out _))
            throw new GenerateSettingsException($"{path}.enabled",
                "renamed to \"sendEmail\" -- \"enabled\" is no longer accepted (it defaulted to true; sendEmail defaults to false, so a silent rename would change behaviour)");
        var p = ObjectProps(el, path, NotificationKeys);
        SmtpSettings? smtp = null;
        if (p.TryGetValue("smtp", out var sm))
        {
            var sp = ObjectProps(sm, $"{path}.smtp", SmtpKeys);
            smtp = new SmtpSettings(
                Text(sp, $"{path}.smtp", "host"),
                Port(sp, $"{path}.smtp"),
                Email(sp, $"{path}.smtp", "senderAddress"),
                Bool(sp, $"{path}.smtp", "useSsl"));
        }

        return new NotificationSettings(
            Bool(p, path, "sendEmail"),
            Bool(p, path, "onSuccess"),
            Bool(p, path, "onFailure"),
            Emails(p, path, "onSuccessRecipients"),
            Emails(p, path, "onFailureRecipients"),
            smtp);
    }

    // ---- leaf readers ------------------------------------------------------------------------

    private static Dictionary<string, JsonElement> ObjectProps(JsonElement el, string path, string[] allowed)
    {
        if (el.ValueKind != JsonValueKind.Object) throw new GenerateSettingsException(path, "must be an object");
        var dict = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var prop in el.EnumerateObject())
        {
            if (!allowed.Contains(prop.Name, StringComparer.Ordinal))
                throw new GenerateSettingsException($"{path}.{prop.Name}",
                    $"unknown key '{prop.Name}' (allowed here: {string.Join(", ", allowed)})");
            dict[prop.Name] = prop.Value;
        }
        return dict;
    }

    private static string? Text(Dictionary<string, JsonElement> p, string path, string key)
    {
        if (!p.TryGetValue(key, out var v)) return null;
        var at = $"{path}.{key}";
        if (v.ValueKind != JsonValueKind.String) throw new GenerateSettingsException(at, "must be a string");
        var s = v.GetString()!;
        if (string.IsNullOrWhiteSpace(s)) throw new GenerateSettingsException(at, "must not be empty");
        return s;
    }

    private static bool? Bool(Dictionary<string, JsonElement> p, string path, string key)
    {
        if (!p.TryGetValue(key, out var v)) return null;
        if (v.ValueKind is JsonValueKind.True or JsonValueKind.False) return v.GetBoolean();
        throw new GenerateSettingsException($"{path}.{key}", "must be true or false");
    }

    private static string? OneOf(Dictionary<string, JsonElement> p, string path, string key, params string[] allowed)
    {
        var s = Text(p, path, key);
        if (s is null) return null;
        var match = allowed.FirstOrDefault(a => a.Equals(s, StringComparison.OrdinalIgnoreCase));
        if (match is null)
            throw new GenerateSettingsException($"{path}.{key}", $"'{s}' is not one of: {string.Join(", ", allowed)}");
        return match;
    }

    private static IReadOnlyList<string>? Sinks(Dictionary<string, JsonElement> p, string path)
    {
        if (!p.TryGetValue("sinks", out var v)) return null;
        var at = $"{path}.sinks";
        if (v.ValueKind != JsonValueKind.Array) throw new GenerateSettingsException(at, "must be an array");
        var result = new List<string>();
        var index = 0;
        foreach (var item in v.EnumerateArray())
        {
            var itemAt = $"{at}[{index++}]";
            if (item.ValueKind != JsonValueKind.String) throw new GenerateSettingsException(itemAt, "must be a string");
            var s = item.GetString()!;
            var match = new[] { "console", "file" }.FirstOrDefault(a => a.Equals(s, StringComparison.OrdinalIgnoreCase))
                ?? throw new GenerateSettingsException(itemAt, $"'{s}' is not one of: console, file");
            if (result.Contains(match)) throw new GenerateSettingsException(itemAt, $"duplicate sink '{match}'");
            result.Add(match);
        }
        if (result.Count == 0) throw new GenerateSettingsException(at, "must not be empty (omit the key to use the default)");
        return result;
    }

    private static int? Port(Dictionary<string, JsonElement> p, string path)
    {
        if (!p.TryGetValue("port", out var v)) return null;
        var at = $"{path}.port";
        if (v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out var port))
            throw new GenerateSettingsException(at, "must be a whole number");
        if (port is < 1 or > 65535) throw new GenerateSettingsException(at, $"{port} is out of range (1-65535)");
        return port;
    }

    /// <summary>An absolute http or https URL (e.g. an S3-compatible endpoint). Anything else is rejected with its path.</summary>
    private static string? HttpUrl(Dictionary<string, JsonElement> p, string path, string key)
    {
        var s = Text(p, path, key);
        if (s is null) return null;
        if (!Uri.TryCreate(s, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            throw new GenerateSettingsException($"{path}.{key}", $"'{s}' is not an absolute http or https URL");
        return s;
    }

    private static string? Email(Dictionary<string, JsonElement> p, string path, string key)
    {
        var s = Text(p, path, key);
        if (s is not null && !s.Contains('@')) throw new GenerateSettingsException($"{path}.{key}", $"'{s}' is not an email address");
        return s;
    }

    private static IReadOnlyList<string>? Emails(Dictionary<string, JsonElement> p, string path, string key)
    {
        if (!p.TryGetValue(key, out var v)) return null;
        var at = $"{path}.{key}";
        if (v.ValueKind != JsonValueKind.Array) throw new GenerateSettingsException(at, "must be an array of email addresses");
        var result = new List<string>();
        var index = 0;
        foreach (var item in v.EnumerateArray())
        {
            var itemAt = $"{at}[{index++}]";
            if (item.ValueKind != JsonValueKind.String) throw new GenerateSettingsException(itemAt, "must be a string");
            var s = item.GetString()!;
            if (!s.Contains('@') || string.IsNullOrWhiteSpace(s)) throw new GenerateSettingsException(itemAt, $"'{s}' is not an email address");
            result.Add(s);
        }
        return result;
    }

    /// <summary>Secrets must never live in this file. Any property whose name is <c>pwd</c> or contains
    /// <c>password</c> (any casing, at any depth) rejects the whole file, before any other validation runs.</summary>
    private static void RejectSecrets(JsonElement el, string path)
    {
        if (el.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in el.EnumerateObject())
            {
                var at = $"{path}.{prop.Name}";
                if (prop.Name.Equals("pwd", StringComparison.OrdinalIgnoreCase) || prop.Name.Contains("password", StringComparison.OrdinalIgnoreCase))
                    throw new GenerateSettingsException(at,
                        "secrets must never be stored in generate-settings.json -- remove this key and supply the value via User Secrets or an environment variable on the generated package");
                RejectSecrets(prop.Value, at);
            }
        }
        else if (el.ValueKind == JsonValueKind.Array)
        {
            var index = 0;
            foreach (var item in el.EnumerateArray()) RejectSecrets(item, $"{path}[{index++}]");
        }
    }

    // ---- merge -------------------------------------------------------------------------------

    private static GenerateSettingsScope Merge(GenerateSettingsScope d, GenerateSettingsScope p) => new(
        MergeLogging(d.Logging, p.Logging),
        MergeStorage(d.Storage, p.Storage),
        MergeSql(d.Sql, p.Sql),
        MergeNotifications(d.Notifications, p.Notifications),
        p.TimeZone ?? d.TimeZone);

    private static LoggingSettings? MergeLogging(LoggingSettings? d, LoggingSettings? p) => d is null ? p : p is null ? d : new(
        p.Provider ?? d.Provider, p.Sinks ?? d.Sinks, p.FilePath ?? d.FilePath, p.Level ?? d.Level, p.IncludeScopes ?? d.IncludeScopes);

    private static StorageSettings? MergeStorage(StorageSettings? d, StorageSettings? p) => d is null ? p : p is null ? d : new(
        p.Mode ?? d.Mode, p.Bucket ?? d.Bucket, p.Region ?? d.Region, p.Prefix ?? d.Prefix,
        p.UseS3 ?? d.UseS3, p.ServiceUrl ?? d.ServiceUrl, p.ForcePathStyle ?? d.ForcePathStyle, MergeLocal(d.Local, p.Local));

    private static LocalFolderSettings? MergeLocal(LocalFolderSettings? d, LocalFolderSettings? p) => d is null ? p : p is null ? d : new(
        p.InputFolder ?? d.InputFolder, p.OutputFolder ?? d.OutputFolder);

    private static SqlSettings? MergeSql(SqlSettings? d, SqlSettings? p) => d is null ? p : p is null ? d : new(
        p.Server ?? d.Server, p.Database ?? d.Database, p.AuthMode ?? d.AuthMode, p.UserId ?? d.UserId,
        p.Encrypt ?? d.Encrypt, p.TrustServerCertificate ?? d.TrustServerCertificate);

    private static NotificationSettings? MergeNotifications(NotificationSettings? d, NotificationSettings? p) => d is null ? p : p is null ? d : new(
        p.SendEmail ?? d.SendEmail, p.OnSuccess ?? d.OnSuccess, p.OnFailure ?? d.OnFailure,
        p.OnSuccessRecipients ?? d.OnSuccessRecipients, p.OnFailureRecipients ?? d.OnFailureRecipients,
        MergeSmtp(d.Smtp, p.Smtp));

    private static SmtpSettings? MergeSmtp(SmtpSettings? d, SmtpSettings? p) => d is null ? p : p is null ? d : new(
        p.Host ?? d.Host, p.Port ?? d.Port, p.SenderAddress ?? d.SenderAddress, p.UseSsl ?? d.UseSsl);
}

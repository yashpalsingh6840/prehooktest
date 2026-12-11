using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Ssis.Extract.Codegen;

/// <summary>One FileSource entry. <paramref name="Writes"/> is true for an entry that WRITES files (a Flat File Destination,
/// a File System task destination) and false for one that READS them (sources, ForEach loop folders). It decides which
/// generate-settings local folder (<c>storage.local.inputFolder</c> or <c>outputFolder</c>) replaces <c>SourceFolder</c>.</summary>
public sealed record FileSourceEntryRequest(string Key, string SourceFolder, string SourceFileName, bool Writes = false);

/// <summary>"Windows" or "SqlServer" -- mirrors Etl.Core.Hosting.SqlAuthMode. UserId is required
/// (and rendered) only for SqlServer; the password itself is never emitted anywhere, matching
/// the skeleton's own "User Secrets/env var only, never appsettings.json" rule.</summary>
public sealed record DatabaseAuthRequest(string AuthMode, string? UserId);

/// <summary>One Execute SQL Task's own connection manager, when it resolves to a DIFFERENT
/// server/database than the package's primary <see cref="DatabaseAuthRequest"/> -- e.g.
/// RBC_Demo_ETL's own <c>CM_SQL_SSISDemoCache</c>, a second database the primary
/// TargetDatabase/appsettings.Shared.json config has no way to describe. Unlike
/// <see cref="DatabaseAuthRequest"/>, <see cref="Server"/>/<see cref="Database"/> are written
/// directly into THIS package's own appsettings.json rather than the portfolio-wide shared
/// file -- a secondary connection is inherently package-specific, so there is no shared file
/// for it to belong to. Never a password here either, same rule as everywhere else: User
/// Secrets/an environment variable only.</summary>
public sealed record SecondaryConnectionRequest(
    string ConnectionManagerName, string AuthMode, string? UserId, string Server, string Database);

public sealed record ProjectRequest(
    string PackageName,
    List<FileSourceEntryRequest> FileSourceEntries,
    DatabaseAuthRequest DatabaseAuth,
    List<string> OnSuccessRecipients,
    List<string> OnFailureRecipients,
    List<SecondaryConnectionRequest>? SecondaryConnections = null,
    List<(string Name, BulkCopySettings Bulk)>? Destinations = null,
    List<string>? LookupNames = null)
{
    /// <summary>P2.5: one entry per Lookup flow, written as the "Lookups" section (Strategy/BatchSize/
    /// MaxCacheMegabytes, read by the generated RunAsync via LookupStrategySelector). Empty = no section.</summary>
    public List<string> LookupNames { get; init; } = LookupNames ?? [];

    /// <summary>Defaults to empty so every pre-existing call site (none of which knows about
    /// secondary connections) keeps compiling unchanged.</summary>
    public List<SecondaryConnectionRequest> SecondaryConnections { get; init; } = SecondaryConnections ?? [];

    /// <summary>P2.1: one entry per OLE DB Destination, written as the "Destinations" section that the
    /// generated Destination(name) helper binds BulkCopyOptions from. Empty = no section written.</summary>
    public List<(string Name, BulkCopySettings Bulk)> Destinations { get; init; } = Destinations ?? [];

    /// <summary>Mirrors ProgramRequest's own flag of the same name -- when false (the default),
    /// no "Notification" section is written into appsettings.json at all, since nothing in the
    /// generated code reads it (IPackageResultNotifier is never wired).</summary>
    public bool IncludeNotifications { get; init; }

    /// <summary>Written as <c>Notification:SendEmail</c>. Always false unless generate-settings.json sets
    /// <c>notifications.sendEmail</c> true: a generated package never mails by default.</summary>
    public bool SendEmail { get; init; }

    /// <summary>True for <c>--storage s3</c>: appsettings.json gets a "Storage" section (bucket/region,
    /// to be filled in) and the Development override stops pointing file sources at a local TestData folder.</summary>
    public bool UseS3Storage { get; init; }

    /// <summary>P2.2 (D2): "WholePackage" or "PerTask", written as appsettings.json's
    /// Package:TransactionMode, read at runtime by the generated RunAsync.</summary>
    public string TransactionMode { get; init; } = "PerTask";

    /// <summary>X4 (D9): true when the generated production code reads ctx.LoadedAtLocal or
    /// _load.StartedAtLocal (GETDATE()). Writes an empty Package:TimeZoneId so the operator sets the zone.</summary>
    public bool UsesGetDate { get; init; }

    /// <summary>The time zone chosen in generate-settings.json. Written as Package:TimeZoneId even if the package never calls
    /// GETDATE(), so it can be changed later without regenerating. Null leaves the id empty (the machine zone).</summary>
    public string? TimeZoneId { get; init; }

    /// <summary>Chunk C: the merged <c>sql</c> block from generate-settings.json for this package (null = none).
    /// Server/Database/Encrypt/TrustServerCertificate are written into this package's TargetDatabase section when
    /// set (a package appsettings.json outranks Shared's); AuthMode/UserId override DatabaseAuth when set. Never a password.</summary>
    public SqlSettings? SqlOverride { get; init; }

    /// <summary>Chunk C: the merged <c>storage</c> block. Bucket/Region fill the Storage section when <see cref="UseS3Storage"/>.</summary>
    public StorageSettings? StorageOverride { get; init; }

    /// <summary>Chunk C: the merged <c>logging</c> block. Level -> Logging:LogLevel:Default, IncludeScopes ->
    /// Logging:Console:IncludeScopes. Null (or neither value set) writes no Logging section.</summary>
    public LoggingSettings? LoggingOverride { get; init; }

    /// <summary>Chunk D: true only when generate-settings.json resolves <c>logging.provider</c> to "serilog".
    /// Every Serilog emission (csproj references, the Program.cs AddSerilog call, the appsettings Serilog
    /// section) is gated on this; "ilogger" or no settings at all emits nothing new.</summary>
    public bool UseSerilog => LoggingOverride?.Provider == "serilog";

    /// <summary>Chunk D: the sinks to wire when <see cref="UseSerilog"/>; defaults to console only.</summary>
    public IReadOnlyList<string> SerilogSinks => LoggingOverride?.Sinks ?? ["console"];
}

/// <summary>
/// Emits one package's project-level files: the .csproj and its appsettings.json. Does NOT
/// emit the repo-wide files (Directory.Build.props, Directory.Packages.props,
/// appsettings.Shared.json, the .slnx) -- those are written once per `--out` directory
/// regardless of package count, not per package, so they don't fit this type's per-package
/// Emit(ProjectRequest) shape; the future CLI command writes them directly as fixed content.
/// </summary>
public static class ProjectEmitter
{
    public static EmitResult Emit(ProjectRequest request) =>
        new([EmitCsproj(request), EmitAppSettings(request), EmitAppSettingsDevelopment(request)], []);

    private static GeneratedFile EmitCsproj(ProjectRequest request)
    {
        var lines = new List<string>
        {
            "<Project Sdk=\"Microsoft.NET.Sdk\">",
            "",
            "  <ItemGroup>",
            "    <ProjectReference Include=\"..\\Etl.Core\\Etl.Core.csproj\" />",
            "  </ItemGroup>",
            "",
        };

        // Chunk D: Serilog packages, central versions (Directory.Packages.props pins them).
        if (request.UseSerilog)
        {
            lines.Add("  <ItemGroup>");
            lines.Add("    <PackageReference Include=\"Serilog.Extensions.Hosting\" />");
            lines.Add("    <PackageReference Include=\"Serilog.Settings.Configuration\" />");
            lines.Add("    <PackageReference Include=\"Serilog.Sinks.Console\" />");
            if (request.SerilogSinks.Contains("file"))
                lines.Add("    <PackageReference Include=\"Serilog.Sinks.File\" />");
            lines.Add("  </ItemGroup>");
            lines.Add("");
        }

        // A secondary connection can need its own SQL-auth secret even when the PRIMARY one is
        // Windows-auth (not evidenced anywhere yet, but a real possible shape) -- so this checks
        // every connection this package uses, not just DatabaseAuth.
        var needsUserSecrets = (request.SqlOverride?.AuthMode ?? request.DatabaseAuth.AuthMode) == "SqlServer"
            || request.SecondaryConnections.Any(s => s.AuthMode == "SqlServer");

        if (needsUserSecrets)
        {
            lines.Add("  <ItemGroup>");
            lines.Add("    <PackageReference Include=\"Microsoft.Extensions.Configuration.UserSecrets\" />");
            lines.Add("  </ItemGroup>");
            lines.Add("");
        }

        lines.Add("  <PropertyGroup>");
        lines.Add("    <OutputType>Exe</OutputType>");
        // X-d: generated packages need ICU (see EtlHost.Create's own guard), so never opt into invariant globalization.
        lines.Add("    <InvariantGlobalization>false</InvariantGlobalization>");
        if (needsUserSecrets)
            lines.Add($"    <UserSecretsId>{DeterministicUserSecretsId(request.PackageName)}</UserSecretsId>");
        lines.Add("  </PropertyGroup>");
        lines.Add("");
        lines.Add("  <ItemGroup>");
        lines.Add("    <None Update=\"appsettings.json;appsettings.*.json\" CopyToOutputDirectory=\"PreserveNewest\" />");
        lines.Add("    <Content Include=\"..\\Shared\\appsettings.Shared.json\" Link=\"appsettings.Shared.json\" CopyToOutputDirectory=\"PreserveNewest\" />");
        // Tier B sample data (Docs/Generated-Tests-Plan.md): a package-relative TestData folder,
        // empty until a LOCAL-DATA fill supplies real files -- this glob matches zero items and
        // is a harmless no-op until then, exactly like every other CopyToOutputDirectory item in
        // this project that may or may not have anything to copy yet.
        lines.Add("    <None Include=\"TestData\\**\" CopyToOutputDirectory=\"PreserveNewest\" />");
        lines.Add("  </ItemGroup>");
        lines.Add("");
        lines.Add("  <ItemGroup>");
        lines.Add($"    <InternalsVisibleTo Include=\"{request.PackageName}.Tests\" />");
        lines.Add("  </ItemGroup>");
        lines.Add("");
        lines.Add("</Project>");

        return new GeneratedFile($"{request.PackageName}.csproj", Rendering.JoinLines(lines));
    }

    /// <summary>
    /// Real bug found by Phase 4 layer 3 (diffing generated LoadEmployees against the
    /// hand-written D:\PoC\SSIS_Rewrite reference, 2026-08-25): a SqlServer-auth package's
    /// generated .csproj had the UserSecrets package reference but no &lt;UserSecretsId&gt;.
    /// `Etl.Core.Hosting.EtlHost.Create` calls `AddUserSecrets(entryAssembly, ...)` -- the
    /// assembly-instance overload, which reads the `[assembly: UserSecretsId(...)]` attribute
    /// the SDK generates FROM this csproj element at build time. Without it, that call throws
    /// `InvalidOperationException` at startup ("Could not find 'UserSecretsId'..."), so the
    /// generated app never even reached the point of needing the actual secret. Confirmed by
    /// reading EtlHost.cs directly, not guessed.
    ///
    /// The GUID must be DETERMINISTIC, not `Guid.NewGuid()` -- generation has to be idempotent
    /// (same input .dtsx -> byte-identical output, what GenerateGoldenFileTests pins) the same
    /// way every other emitted file already is. Derived from the package name via MD5, which
    /// only needs to be stable and distinct per package, not cryptographically meaningful --
    /// this is a local secrets-store folder name, not a security boundary.
    /// </summary>
    private static Guid DeterministicUserSecretsId(string packageName)
    {
        var hash = MD5.HashData(Encoding.UTF8.GetBytes(packageName));
        return new Guid(hash);
    }

    private static GeneratedFile EmitAppSettings(ProjectRequest request)
    {
        var files = new JsonObject();
        foreach (var entry in request.FileSourceEntries)
        {
            files[entry.Key] = new JsonObject
            {
                ["SourceFolder"] = LocalFolderFor(entry, request.StorageOverride?.Local) ?? entry.SourceFolder,
                ["SourceFileName"] = entry.SourceFileName,
            };
        }

        // Chunk C: generate-settings.json's sql block wins over the .dtsx-derived auth where it is set.
        var sql = request.SqlOverride;
        var targetDatabase = new JsonObject();
        if (sql?.Server is not null) targetDatabase["Server"] = sql.Server;
        if (sql?.Database is not null) targetDatabase["Database"] = sql.Database;
        targetDatabase["AuthMode"] = sql?.AuthMode ?? request.DatabaseAuth.AuthMode;
        var userId = sql?.UserId ?? request.DatabaseAuth.UserId;
        if (userId is not null)
            targetDatabase["UserId"] = userId;
        targetDatabase["ApplicationName"] = request.PackageName;
        if (sql?.Encrypt is { } encrypt) targetDatabase["Encrypt"] = encrypt;
        if (sql?.TrustServerCertificate is { } trustCertificate) targetDatabase["TrustServerCertificate"] = trustCertificate;

        var root = new JsonObject
        {
            ["FileSource"] = new JsonObject { ["Files"] = files },
            ["TargetDatabase"] = targetDatabase,
        };

        // P2.2 (D2): see ProjectRequest.TransactionMode.
        var packageSection = new JsonObject { ["TransactionMode"] = request.TransactionMode };
        if (!string.IsNullOrWhiteSpace(request.TimeZoneId)) packageSection["TimeZoneId"] = request.TimeZoneId;
        else if (request.UsesGetDate) packageSection["TimeZoneId"] = "";
        root["Package"] = packageSection;

        // P2.4: pipeline behaviour, bound by the generated Opt<PipelineOptions>() (Etl.Core.Pipeline.PipelineOptions).
        root["Pipeline"] = new JsonObject { ["BranchFlushRows"] = 100000, ["FailOnEmptySource"] = false };

        // Chunk C: a Logging section only when generate-settings.json sets a level or IncludeScopes for this package.
        if (request.LoggingOverride is { } logging && (logging.Level is not null || logging.IncludeScopes is not null))
        {
            var loggingSection = new JsonObject();
            if (logging.Level is not null)
                loggingSection["LogLevel"] = new JsonObject { ["Default"] = logging.Level };
            if (logging.IncludeScopes is { } includeScopes)
                loggingSection["Console"] = new JsonObject { ["IncludeScopes"] = includeScopes };
            root["Logging"] = loggingSection;
        }

        // Chunk D: Serilog section, read by Program.cs's builder.Services.AddSerilog(...ReadFrom.Configuration).
        if (request.UseSerilog)
            root["Serilog"] = BuildSerilogSection(request);

        // UseS3 is a runtime switch, false unless generate-settings.json says otherwise: the same build runs
        // against the local disk in a lower environment and against S3 once Storage__UseS3=true is set.
        // Bucket stays empty unless settings name one (nothing in a .dtsx does), and AddS3FileStore fails fast at
        // startup only when UseS3 is switched on without one. No credentials, ever.
        if (request.UseS3Storage)
        {
            var storage = request.StorageOverride;
            var s3 = new JsonObject
            {
                ["UseS3"] = storage?.UseS3 ?? false,
                ["Bucket"] = storage?.Bucket ?? "",
                ["Region"] = storage?.Region ?? "",
                ["Prefix"] = storage?.Prefix ?? "",
            };
            if (storage?.ServiceUrl is { } serviceUrl && serviceUrl.Trim().Length > 0)
                s3["ServiceUrl"] = serviceUrl;
            s3["ForcePathStyle"] = storage?.ForcePathStyle ?? false;
            root["Storage"] = s3;
        }

        if (request.IncludeNotifications)
        {
            root["Notification"] = new JsonObject
            {
                ["SendEmail"] = request.SendEmail,
                ["OnFailureRecipients"] = new JsonArray(request.OnFailureRecipients.Select(r => (JsonNode)r).ToArray()),
                ["OnSuccessRecipients"] = new JsonArray(request.OnSuccessRecipients.Select(r => (JsonNode)r).ToArray()),
            };
        }

        // Server/Database live HERE, unlike TargetDatabase's own (Shared/appsettings.Shared.json) --
        // a secondary connection is package-specific, so there is no portfolio-wide shared file
        // for it to belong to. Same shape as that shared file's own TargetDatabase block
        // (Encrypt/TrustServerCertificate/ConnectTimeoutSeconds), minus Password -- never written,
        // same rule as everywhere else: User Secrets ("SecondaryConnections:<CM name>:Password")
        // or an environment variable only.
        if (request.SecondaryConnections.Count > 0)
        {
            var secondaryConnections = new JsonObject();
            foreach (var secondary in request.SecondaryConnections)
            {
                var entry = new JsonObject
                {
                    ["Server"] = secondary.Server,
                    ["Database"] = secondary.Database,
                    ["AuthMode"] = secondary.AuthMode,
                };
                if (secondary.UserId is not null)
                    entry["UserId"] = secondary.UserId;
                entry["Encrypt"] = true;
                entry["TrustServerCertificate"] = true;
                entry["ConnectTimeoutSeconds"] = 15;
                secondaryConnections[secondary.ConnectionManagerName] = entry;
            }
            root["SecondaryConnections"] = secondaryConnections;
        }

        // P2.1: fast-load settings per OLE DB Destination, read from the .dtsx (see BulkCopySettings).
        if (request.Destinations.Count > 0)
        {
            var destinations = new JsonObject();
            foreach (var (name, bulk) in request.Destinations)
            {
                destinations[name] = new JsonObject
                {
                    ["UseTableLock"] = bulk.TableLock,
                    ["CheckConstraints"] = bulk.CheckConstraints,
                    ["FireTriggers"] = bulk.FireTriggers,
                    ["KeepIdentity"] = bulk.KeepIdentity,
                    ["KeepNulls"] = bulk.KeepNulls,
                    ["BatchSize"] = bulk.BatchSize,
                };
            }
            root["Destinations"] = destinations;
        }

        // P2.5: Lookup strategy defaults, one entry per Lookup (Appendix E.4). Auto picks from the real row count.
        if (request.LookupNames.Count > 0)
        {
            var lookups = new JsonObject();
            foreach (var name in request.LookupNames)
            {
                lookups[name] = new JsonObject
                {
                    ["Strategy"] = "Auto",
                    ["BatchSize"] = 10000,
                    ["MaxCacheMegabytes"] = 1024,
                };
            }
            root["Lookups"] = lookups;
        }

        // JsonNode.ToJsonString's line endings/indentation are a serializer implementation
        // detail, not something to trust blindly against the LF-only rule every other emitter
        // in this project follows -- normalize explicitly rather than assume.
        var json = root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        var normalized = json.Replace("\r\n", "\n").TrimEnd('\n') + "\n";

        return new GeneratedFile("appsettings.json", normalized);
    }

    /// <summary>The local generate-settings folder that replaces this entry's SourceFolder, or null to keep the .dtsx path.</summary>
    private static string? LocalFolderFor(FileSourceEntryRequest entry, LocalFolderSettings? local) =>
        entry.Writes ? local?.OutputFolder : local?.InputFolder;

    /// <summary>
    /// Chunk D: the Serilog configuration section. Serilog's own level names differ from
    /// Microsoft.Extensions.Logging's: Trace is Verbose and Critical is Fatal, so the validated
    /// settings value is mapped here rather than written through unchanged (an unknown level name
    /// would silently fail Serilog's own config binding at startup).
    /// </summary>
    private static JsonObject BuildSerilogSection(ProjectRequest request)
    {
        const string outputTemplate = "{Timestamp:o} [{Level:u3}] {Message:lj} {Properties:j}{NewLine}{Exception}";
        var level = request.LoggingOverride?.Level switch
        {
            "Trace" => "Verbose",
            "Critical" => "Fatal",
            null => "Information",
            var other => other,
        };

        var usingAssemblies = new JsonArray();
        var writeTo = new JsonArray();
        if (request.SerilogSinks.Contains("console"))
        {
            usingAssemblies.Add((JsonNode)"Serilog.Sinks.Console");
            writeTo.Add(new JsonObject
            {
                ["Name"] = "Console",
                ["Args"] = new JsonObject { ["outputTemplate"] = outputTemplate },
            });
        }
        if (request.SerilogSinks.Contains("file"))
        {
            usingAssemblies.Add((JsonNode)"Serilog.Sinks.File");
            writeTo.Add(new JsonObject
            {
                ["Name"] = "File",
                ["Args"] = new JsonObject
                {
                    ["path"] = request.LoggingOverride?.FilePath ?? $"logs/{request.PackageName}-.log",
                    ["rollingInterval"] = "Day",
                    ["retainedFileCountLimit"] = 14,
                    ["shared"] = false,
                    ["outputTemplate"] = outputTemplate,
                },
            });
        }

        return new JsonObject
        {
            ["Using"] = usingAssemblies,
            ["MinimumLevel"] = new JsonObject
            {
                ["Default"] = level,
                ["Override"] = new JsonObject { ["Microsoft"] = "Warning" },
            },
            ["WriteTo"] = writeTo,
        };
    }

    /// <summary>
    /// Tier B sample data (Docs/Generated-Tests-Plan.md's own "Design" section): overrides every
    /// <c>FileSource:Files:&lt;Key&gt;:SourceFolder</c> to a package-relative <c>TestData</c>
    /// folder -- ASP.NET Core's own config layering (<c>Host.CreateApplicationBuilder</c> already
    /// adds <c>appsettings.{Environment}.json</c> on top of the base file) means only the ONE key
    /// that actually needs to change is written here; <c>SourceFileName</c> is left to the base
    /// <c>appsettings.json</c>, unchanged. This is the deterministic WIRING half of Tier B -- the
    /// DATA itself (real files under <c>TestData/</c>) is not derivable from the .dtsx at all (the
    /// original connection manager's own path belongs to the original SSIS author's machine), so
    /// it becomes a <c>LOCAL-DATA</c> gap/fill instead of being guessed here. Written even when
    /// <see cref="ProjectRequest.FileSourceEntries"/> is empty -- an empty override file is still
    /// correct (nothing to override), and its mere presence is what fixes the OneDrive-path
    /// portability problem: running with <c>DOTNET_ENVIRONMENT=Development</c> never touches the
    /// original author's machine-specific path, with or without real TestData files supplied yet.
    /// </summary>
    private static GeneratedFile EmitAppSettingsDevelopment(ProjectRequest request)
    {
        var files = new JsonObject();
        // Always TestData, S3-capable or not: Storage:UseS3 is false by default and this file never turns it on,
        // so a development run reads the package-relative TestData folder (or, with UseS3 switched on by hand, the
        // TestData/ prefix of the configured bucket, the same convention the Integration tests use).
        foreach (var entry in request.FileSourceEntries)
            files[entry.Key] = new JsonObject { ["SourceFolder"] = "TestData" };

        var root = new JsonObject { ["FileSource"] = new JsonObject { ["Files"] = files } };

        var json = root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        var normalized = json.Replace("\r\n", "\n").TrimEnd('\n') + "\n";

        return new GeneratedFile("appsettings.Development.json", normalized);
    }
}

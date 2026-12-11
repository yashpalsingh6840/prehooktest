using System.Runtime.CompilerServices;
using System.Text.Json;

namespace Ssis.Extract.Cli.Tests;

/// <summary>Chunk C, end to end through <see cref="GenerateCommand.Run"/>: <c>--settings</c> exit codes, the
/// CLI-flag-beats-file precedence, and what lands in the generated appsettings files. Real temp directories and a real
/// fixture package; no mocks.</summary>
public class GenerateSettingsCliTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ssisx-generate-settings-tests-").FullName;

    private static string ThisFilePath([CallerFilePath] string path = "") => path;

    private static readonly string FixtureDtsx = Path.GetFullPath(Path.Combine(
        Path.GetDirectoryName(ThisFilePath())!, "..", "Ssis.Extract.Tests", "Fixtures", "SyntheticPostFlowSql.dtsx"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best-effort cleanup */ }
    }

    private string WriteSettings(string json)
    {
        var path = Path.Combine(_root, "generate-settings.json");
        File.WriteAllText(path, json);
        return path;
    }

    private static (int Exit, string Stdout, string Stderr) Run(params string[] args)
    {
        var oldOut = Console.Out;
        var oldErr = Console.Error;
        var outWriter = new StringWriter();
        var errWriter = new StringWriter();
        Console.SetOut(outWriter);
        Console.SetError(errWriter);
        try
        {
            var exit = GenerateCommand.Run(args);
            return (exit, outWriter.ToString(), errWriter.ToString());
        }
        finally
        {
            Console.SetOut(oldOut);
            Console.SetError(oldErr);
        }
    }

    private string OutDir(string name) => Path.Combine(_root, name);

    private static JsonDocument PackageAppSettings(string outDir)
    {
        var files = Directory.GetFiles(Path.Combine(outDir, "generate"), "appsettings.json", SearchOption.AllDirectories);
        Assert.Single(files);
        return JsonDocument.Parse(File.ReadAllText(files[0]));
    }

    private static JsonDocument SharedAppSettings(string outDir) =>
        JsonDocument.Parse(File.ReadAllText(Path.Combine(outDir, "generate", "Shared", "appsettings.Shared.json")));

    [Fact]
    public void MissingSettingsFile_IsExitTwo()
    {
        var (exit, _, stderr) = Run("--input", FixtureDtsx, "--out", OutDir("missing"), "--settings", Path.Combine(_root, "nope.json"));

        Assert.Equal(2, exit);
        Assert.Contains("does not exist", stderr);
    }

    [Fact]
    public void PasswordKeyInTheFile_IsExitTwo_AndTheMessageNamesThePath()
    {
        var settings = WriteSettings("{\"defaults\":{\"sql\":{\"password\":\"hunter2\"}}}");

        var (exit, _, stderr) = Run("--input", FixtureDtsx, "--out", OutDir("password"), "--settings", settings);

        Assert.Equal(2, exit);
        Assert.Contains("generate-settings.json: $.defaults.sql.password", stderr);
        Assert.Contains("secrets must never be stored", stderr);
        Assert.DoesNotContain("hunter2", stderr);
        Assert.False(Directory.Exists(OutDir("password")), "a rejected settings file must write nothing");
    }

    [Fact]
    public void BadEnumValue_IsExitTwo()
    {
        var settings = WriteSettings("{\"defaults\":{\"logging\":{\"level\":\"Loud\"}}}");

        var (exit, _, stderr) = Run("--input", FixtureDtsx, "--out", OutDir("badenum"), "--settings", settings);

        Assert.Equal(2, exit);
        Assert.Contains("$.defaults.logging.level", stderr);
    }

    [Fact]
    public void FileStorageS3_IsWrittenToThePackageAppSettings_WhenNoFlagOverridesIt()
    {
        var settings = WriteSettings("""
        {"defaults":{"storage":{"mode":"s3","bucket":"my-bucket","region":"eu-west-1"}}}
        """);
        var outDir = OutDir("s3file");

        var (exit, _, _) = Run("--input", FixtureDtsx, "--out", outDir, "--settings", settings);

        Assert.NotEqual(2, exit);
        using var doc = PackageAppSettings(outDir);
        var storage = doc.RootElement.GetProperty("Storage");
        Assert.Equal("my-bucket", storage.GetProperty("Bucket").GetString());
        Assert.Equal("eu-west-1", storage.GetProperty("Region").GetString());
    }

    [Fact]
    public void ExplicitStorageFlag_BeatsTheFile()
    {
        var settings = WriteSettings("""
        {"defaults":{"storage":{"mode":"s3","bucket":"my-bucket","region":"eu-west-1"}}}
        """);
        var outDir = OutDir("flagwins");

        var (exit, _, _) = Run("--input", FixtureDtsx, "--out", outDir, "--settings", settings, "--storage", "local");

        Assert.NotEqual(2, exit);
        using var doc = PackageAppSettings(outDir);
        Assert.False(doc.RootElement.TryGetProperty("Storage", out _), "--storage local must win over the file's s3");
    }

    [Fact]
    public void SettingsFile_DrivesTheSharedServerLoggingAndSmtp()
    {
        var settings = WriteSettings("""
        {"defaults":{
          "sql":{"server":"SQL01,1433","database":"EtlTarget"},
          "logging":{"level":"Warning","includeScopes":false},
          "notifications":{"smtp":{"host":"smtp.example.com","port":587,"senderAddress":"from@example.com","useSsl":true}}
        }}
        """);
        var outDir = OutDir("shared");

        var (exit, _, _) = Run("--input", FixtureDtsx, "--out", outDir, "--settings", settings);

        Assert.NotEqual(2, exit);
        using var shared = SharedAppSettings(outDir);
        var root = shared.RootElement;
        Assert.Equal("SQL01,1433", root.GetProperty("TargetDatabase").GetProperty("Server").GetString());
        Assert.Equal("EtlTarget", root.GetProperty("TargetDatabase").GetProperty("Database").GetString());
        Assert.Equal("Warning", root.GetProperty("Logging").GetProperty("LogLevel").GetProperty("Default").GetString());
        Assert.False(root.GetProperty("Logging").GetProperty("Console").GetProperty("IncludeScopes").GetBoolean());
        Assert.Equal("smtp.example.com", root.GetProperty("Notification").GetProperty("SmtpHost").GetString());
        Assert.Equal(587, root.GetProperty("Notification").GetProperty("SmtpPort").GetInt32());
        Assert.True(root.GetProperty("Notification").GetProperty("UseSsl").GetBoolean());
        Assert.Equal("from@example.com", root.GetProperty("Notification").GetProperty("FromAddress").GetString());
    }

    [Fact]
    public void NotificationsFlag_BeatsAFileThatDisablesThem()
    {
        var settings = WriteSettings("""{"defaults":{"notifications":{"sendEmail":false,"onFailureRecipients":["oncall@example.com"]}}}""");
        var outDir = OutDir("notifyflag");

        var (exit, _, _) = Run("--input", FixtureDtsx, "--out", outDir, "--settings", settings, "--notifications");

        Assert.NotEqual(2, exit);
        using var doc = PackageAppSettings(outDir);
        Assert.Equal("oncall@example.com",
            doc.RootElement.GetProperty("Notification").GetProperty("OnFailureRecipients")[0].GetString());
    }

    [Fact]
    public void FileSetsSendEmailFalse_AndNoFlagIsGiven_NotificationSectionIsWrittenButNeverSends()
    {
        var settings = WriteSettings("""{"defaults":{"notifications":{"sendEmail":false,"onFailureRecipients":["oncall@example.com"]}}}""");
        var outDir = OutDir("notifyoff");

        Run("--input", FixtureDtsx, "--out", outDir, "--settings", settings);

        using var doc = PackageAppSettings(outDir);
        Assert.False(doc.RootElement.GetProperty("Notification").GetProperty("SendEmail").GetBoolean());
    }

    [Fact]
    public void WithoutSettings_TheSharedFileKeepsItsDefaults_PlusIncludeScopes()
    {
        var outDir = OutDir("nosettings");

        var (exit, _, _) = Run("--input", FixtureDtsx, "--out", outDir);

        Assert.NotEqual(2, exit);
        using var shared = SharedAppSettings(outDir);
        var root = shared.RootElement;
        Assert.Equal("Information", root.GetProperty("Logging").GetProperty("LogLevel").GetProperty("Default").GetString());
        Assert.True(root.GetProperty("Logging").GetProperty("Console").GetProperty("IncludeScopes").GetBoolean());
        Assert.Equal("localhost", root.GetProperty("Notification").GetProperty("SmtpHost").GetString());
        Assert.False(root.GetProperty("Notification").GetProperty("SendEmail").GetBoolean());
    }

    [Fact]
    public void S3Mode_WritesAStorageSection_WithUseS3False_AndTheSettingsFieldsItNames()
    {
        var settings = WriteSettings("""{"defaults":{"storage":{"mode":"s3","bucket":"my-bucket","region":"us-east-1","prefix":"ssis/","serviceUrl":"http://minio:9000","forcePathStyle":true}}}""");
        var outDir = OutDir("s3-section");

        var (exit, _, _) = Run("--input", FixtureDtsx, "--out", outDir, "--settings", settings);

        Assert.NotEqual(2, exit);
        using var doc = PackageAppSettings(outDir);
        var storage = doc.RootElement.GetProperty("Storage");
        Assert.False(storage.GetProperty("UseS3").GetBoolean());
        Assert.Equal("my-bucket", storage.GetProperty("Bucket").GetString());
        Assert.Equal("ssis/", storage.GetProperty("Prefix").GetString());
        Assert.Equal("http://minio:9000", storage.GetProperty("ServiceUrl").GetString());
        Assert.True(storage.GetProperty("ForcePathStyle").GetBoolean());
    }

    [Fact]
    public void LocalMode_WritesNoStorageSection()
    {
        var outDir = OutDir("local-no-storage");

        Run("--input", FixtureDtsx, "--out", outDir);

        using var doc = PackageAppSettings(outDir);
        Assert.False(doc.RootElement.TryGetProperty("Storage", out _));
    }

    [Fact]
    public void LocalFolders_ApplyInputFolderToReadEntries()
    {
        // SyntheticPostFlowSql reads one CSV (a read entry) and writes only to a database.
        var settings = WriteSettings("""{"defaults":{"storage":{"local":{"inputFolder":"/data/in"}}}}""");
        var outDir = OutDir("local-read");

        Run("--input", FixtureDtsx, "--out", outDir, "--settings", settings);

        using var doc = PackageAppSettings(outDir);
        var files = doc.RootElement.GetProperty("FileSource").GetProperty("Files").EnumerateObject().ToList();
        Assert.NotEmpty(files);
        Assert.All(files, f => Assert.Equal("/data/in", f.Value.GetProperty("SourceFolder").GetString()));
    }

    [Fact]
    public void LocalFolders_ApplyOutputFolderToWriteEntries_ForAFlatFileDestination()
    {
        // SyntheticFlatFileDestination writes two flat files and reads none: every FileSource entry is a write.
        var fixture = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(ThisFilePath())!, "..", "Ssis.Extract.Tests", "Fixtures", "SyntheticFlatFileDestination.dtsx"));
        var settings = WriteSettings("""{"defaults":{"storage":{"local":{"inputFolder":"/data/in","outputFolder":"/data/out"}}}}""");
        var outDir = OutDir("local-write");

        Run("--input", fixture, "--out", outDir, "--settings", settings);

        var appSettings = Directory.EnumerateFiles(Path.Combine(outDir, "generate"), "appsettings.json", SearchOption.AllDirectories).Single();
        using var doc = JsonDocument.Parse(File.ReadAllText(appSettings));
        var files = doc.RootElement.GetProperty("FileSource").GetProperty("Files").EnumerateObject().ToList();
        Assert.NotEmpty(files);
        Assert.All(files, f => Assert.Equal("/data/out", f.Value.GetProperty("SourceFolder").GetString()));
    }
}

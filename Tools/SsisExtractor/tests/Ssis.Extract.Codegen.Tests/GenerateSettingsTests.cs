using System.Text.Json;

namespace Ssis.Extract.Codegen.Tests;

/// <summary>Chunk C: <c>generate-settings.json</c> parsing, strict validation, defaults-plus-package merge, and the
/// resulting appsettings.json emission through <see cref="ProjectEmitter"/>.</summary>
public class GenerateSettingsTests
{
    /// <summary>Single quotes are written in the test source for readability and turned into JSON double quotes here.</summary>
    private static string Json(string singleQuoted) => singleQuoted.Replace('\'', '"');

    private static readonly string Full = Json("""
    {
      'defaults': {
        'logging': { 'provider': 'ilogger', 'sinks': ['console'], 'level': 'Information', 'includeScopes': true },
        'storage': { 'mode': 'local', 'bucket': 'default-bucket', 'region': 'us-east-1', 'prefix': 'ssis/' },
        'sql': { 'server': 'SQL01,1433', 'database': 'DefaultDb', 'authMode': 'Windows', 'encrypt': true, 'trustServerCertificate': false },
        'notifications': {
          'sendEmail': false, 'onSuccess': true, 'onFailure': false,
          'onSuccessRecipients': ['ok@example.com'], 'onFailureRecipients': ['bad@example.com'],
          'smtp': { 'host': 'smtp.example.com', 'port': 587, 'senderAddress': 'from@example.com', 'useSsl': true }
        }
      },
      'packages': {
        'LoadEmployees': {
          'logging': { 'level': 'Debug' },
          'storage': { 'mode': 's3' },
          'sql': { 'database': 'EmployeeDb', 'authMode': 'SqlServer', 'userId': 'ssis_loader' },
          'notifications': { 'sendEmail': true, 'onFailureRecipients': ['oncall@example.com'] }
        }
      }
    }
    """);

    [Fact]
    public void Parse_ReadsDefaultsAndPackageOverrides()
    {
        var settings = GenerateSettings.Parse(Full);

        Assert.Equal("Information", settings.Defaults.Logging!.Level);
        Assert.Equal("local", settings.Defaults.Storage!.Mode);
        Assert.Equal("SQL01,1433", settings.Defaults.Sql!.Server);
        Assert.Equal(587, settings.Defaults.Notifications!.Smtp!.Port);
        Assert.Equal(new[] { "LoadEmployees" }, settings.PackageNames);
    }

    [Fact]
    public void ForPackage_MergesEachLeafOverTheDefaults_PackageWinsWhereSet()
    {
        var merged = GenerateSettings.Parse(Full).ForPackage("LoadEmployees");

        // Package values win.
        Assert.Equal("Debug", merged.Logging!.Level);
        Assert.Equal("s3", merged.Storage!.Mode);
        Assert.Equal("EmployeeDb", merged.Sql!.Database);
        Assert.Equal("SqlServer", merged.Sql.AuthMode);
        Assert.Equal("ssis_loader", merged.Sql.UserId);
        Assert.True(merged.Notifications!.SendEmail);
        Assert.Equal(new[] { "oncall@example.com" }, merged.Notifications.OnFailureRecipients);

        // Unset package values fall through to the defaults, leaf by leaf.
        Assert.True(merged.Logging.IncludeScopes);
        Assert.Equal("default-bucket", merged.Storage.Bucket);
        Assert.Equal("SQL01,1433", merged.Sql.Server);
        Assert.False(merged.Sql.TrustServerCertificate);
        Assert.Equal(new[] { "ok@example.com" }, merged.Notifications.OnSuccessRecipients);
        Assert.Equal("smtp.example.com", merged.Notifications.Smtp!.Host);
        Assert.Equal("from@example.com", merged.Notifications.Smtp.SenderAddress);
    }

    [Fact]
    public void TimeZone_IsReadMergedAndValidated()
    {
        var s = GenerateSettings.Parse("{\"defaults\":{\"timeZone\":\"UTC\"},\"packages\":{\"A\":{\"timeZone\":\"America/Toronto\"}}}");
        Assert.Equal("America/Toronto", s.ForPackage("A").TimeZone);
        Assert.Equal("UTC", s.ForPackage("B").TimeZone);
        var ex = Assert.Throws<GenerateSettingsException>(() => GenerateSettings.Parse("{\"defaults\":{\"timeZone\":\"Mars/Olympus\"}}"));
        Assert.Contains("timeZone", ex.JsonPath);
    }

    [Fact]
    public void ForPackage_ReturnsTheDefaults_WhenThePackageHasNoBlock()
    {
        var settings = GenerateSettings.Parse(Full);

        var merged = settings.ForPackage("SomeOtherPackage");

        Assert.Equal("Information", merged.Logging!.Level);
        Assert.Equal("local", merged.Storage!.Mode);
        Assert.Equal("Windows", merged.Sql!.AuthMode);
    }

    [Fact]
    public void ForPackage_MatchesPackageNamesCaseInsensitively()
    {
        var merged = GenerateSettings.Parse(Full).ForPackage("loademployees");

        Assert.Equal("Debug", merged.Logging!.Level);
    }

    [Fact]
    public void Parse_AnEmptyDocument_IsValidAndChangesNothing()
    {
        var settings = GenerateSettings.Parse("{}");

        Assert.Null(settings.Defaults.Logging);
        Assert.Null(settings.ForPackage("Anything").Sql);
    }

    [Theory]
    [InlineData("{'bogus': 1}", "$.bogus", "unknown key 'bogus'")]
    [InlineData("{'defaults': {'logging': {'level': 'Loud'}}}", "$.defaults.logging.level", "'Loud' is not one of")]
    [InlineData("{'defaults': {'sql': {'server': 'x', 'port': 1}}}", "$.defaults.sql.port", "unknown key 'port'")]
    [InlineData("{'defaults': {'notifications': {'smtp': {'port': 70000}}}}", "$.defaults.notifications.smtp.port", "out of range")]
    [InlineData("{'defaults': {'notifications': {'smtp': {'port': 'x'}}}}", "$.defaults.notifications.smtp.port", "whole number")]
    [InlineData("{'defaults': {'logging': {'includeScopes': 'yes'}}}", "$.defaults.logging.includeScopes", "true or false")]
    [InlineData("{'defaults': {'logging': {'sinks': ['console', 'console']}}}", "$.defaults.logging.sinks[1]", "duplicate sink")]
    [InlineData("{'defaults': {'logging': {'sinks': ['syslog']}}}", "$.defaults.logging.sinks[0]", "'syslog' is not one of")]
    [InlineData("{'packages': {'A': {'storage': {'mode': 'ftp'}}}}", "$.packages.A.storage.mode", "'ftp' is not one of")]
    [InlineData("{'defaults': {'notifications': {'onSuccessRecipients': ['notanemail']}}}", "$.defaults.notifications.onSuccessRecipients[0]", "not an email address")]
    [InlineData("{'defaults': {'notifications': {'smtp': {'senderAddress': 'nope'}}}}", "$.defaults.notifications.smtp.senderAddress", "not an email address")]
    [InlineData("{'defaults': {'sql': {'server': '   '}}}", "$.defaults.sql.server", "must not be empty")]
    [InlineData("{'packages': {'A': {}, 'a': {}}}", "$.packages.a", "duplicate package name")]
    [InlineData("{'packages': {'A': {'packages': {}}}}", "$.packages.A.packages", "unknown key 'packages'")]
    public void Parse_RejectsAnInvalidDocument_NamingTheJsonPath(string singleQuoted, string expectedPath, string expectedMessageFragment)
    {
        var ex = Assert.Throws<GenerateSettingsException>(() => GenerateSettings.Parse(Json(singleQuoted)));

        Assert.Equal(expectedPath, ex.JsonPath);
        Assert.Contains(expectedMessageFragment, ex.Message);
    }

    [Fact]
    public void Parse_RejectsInvalidJson()
    {
        var ex = Assert.Throws<GenerateSettingsException>(() => GenerateSettings.Parse("{ not json"));

        Assert.Equal("$", ex.JsonPath);
        Assert.Contains("not valid JSON", ex.Message);
    }

    [Theory]
    [InlineData("{'defaults': {'sql': {'password': 'hunter2'}}}", "$.defaults.sql.password")]
    [InlineData("{'defaults': {'sql': {'Password': 'hunter2'}}}", "$.defaults.sql.Password")]
    [InlineData("{'defaults': {'sql': {'pwd': 'hunter2'}}}", "$.defaults.sql.pwd")]
    [InlineData("{'defaults': {'notifications': {'smtp': {'smtpPassword': 'x'}}}}", "$.defaults.notifications.smtp.smtpPassword")]
    [InlineData("{'packages': {'A': {'notifications': {'smtp': {'password': 'x'}}}}}", "$.packages.A.notifications.smtp.password")]
    public void Parse_RejectsAnyPasswordLikeKey_BeforeAnythingElseIsChecked(string singleQuoted, string expectedPath)
    {
        var ex = Assert.Throws<GenerateSettingsException>(() => GenerateSettings.Parse(Json(singleQuoted)));

        Assert.Equal(expectedPath, ex.JsonPath);
        Assert.Contains("secrets must never be stored", ex.Message);
    }

    // ---- emission (ProjectEmitter) ----------------------------------------------------------

    private static JsonDocument Appsettings(ProjectRequest request)
    {
        var file = ProjectEmitter.Emit(request).Files.Single(f => f.RelativePath == "appsettings.json");
        return JsonDocument.Parse(file.Content);
    }

    [Fact]
    public void Emit_WritesStorageTargetDatabaseNotificationAndLogging_FromTheResolvedSettings()
    {
        var merged = GenerateSettings.Parse(Full).ForPackage("LoadEmployees");
        var request = new ProjectRequest(
            "LoadEmployees",
            [new FileSourceEntryRequest("Employees", @"D:\Data\Input", "Employees.csv")],
            new DatabaseAuthRequest("Windows", null),
            OnSuccessRecipients: merged.Notifications!.OnSuccessRecipients!.ToList(),
            OnFailureRecipients: merged.Notifications.OnFailureRecipients!.ToList())
        {
            IncludeNotifications = true,
            UseS3Storage = true,
            SqlOverride = merged.Sql,
            StorageOverride = merged.Storage,
            LoggingOverride = merged.Logging,
        };

        using var doc = Appsettings(request);
        var root = doc.RootElement;

        var target = root.GetProperty("TargetDatabase");
        Assert.Equal("SQL01,1433", target.GetProperty("Server").GetString());
        Assert.Equal("EmployeeDb", target.GetProperty("Database").GetString());
        Assert.Equal("SqlServer", target.GetProperty("AuthMode").GetString());
        Assert.Equal("ssis_loader", target.GetProperty("UserId").GetString());
        Assert.False(target.GetProperty("TrustServerCertificate").GetBoolean());
        Assert.False(target.TryGetProperty("Password", out _), "a password must never be written");

        var storage = root.GetProperty("Storage");
        Assert.Equal("default-bucket", storage.GetProperty("Bucket").GetString());
        Assert.Equal("us-east-1", storage.GetProperty("Region").GetString());

        Assert.Equal("Debug", root.GetProperty("Logging").GetProperty("LogLevel").GetProperty("Default").GetString());
        Assert.True(root.GetProperty("Logging").GetProperty("Console").GetProperty("IncludeScopes").GetBoolean());

        Assert.Equal("oncall@example.com", root.GetProperty("Notification").GetProperty("OnFailureRecipients")[0].GetString());
        Assert.Equal("ok@example.com", root.GetProperty("Notification").GetProperty("OnSuccessRecipients")[0].GetString());
    }

    [Fact]
    public void Emit_AddsUserSecrets_WhenTheSettingsSwitchTheAuthModeToSqlServer()
    {
        var request = new ProjectRequest(
            "LoadEmployees",
            [new FileSourceEntryRequest("Employees", @"D:\Data\Input", "Employees.csv")],
            new DatabaseAuthRequest("Windows", null), [], [])
        {
            SqlOverride = new SqlSettings(null, null, "SqlServer", "ssis_loader", null, null),
        };

        var csproj = ProjectEmitter.Emit(request).Files.Single(f => f.RelativePath == "LoadEmployees.csproj");
        Assert.Contains("Microsoft.Extensions.Configuration.UserSecrets", csproj.Content);

        using var doc = Appsettings(request);
        Assert.Equal("SqlServer", doc.RootElement.GetProperty("TargetDatabase").GetProperty("AuthMode").GetString());
    }

    [Fact]
    public void Emit_WritesNoOverrideKeys_WhenNoSettingsAreGiven()
    {
        var request = new ProjectRequest(
            "LoadEmployees",
            [new FileSourceEntryRequest("Employees", @"D:\Data\Input", "Employees.csv")],
            new DatabaseAuthRequest("Windows", null), [], []);

        using var doc = Appsettings(request);
        var root = doc.RootElement;

        Assert.False(root.TryGetProperty("Logging", out _));
        Assert.False(root.TryGetProperty("Storage", out _));
        var target = root.GetProperty("TargetDatabase");
        Assert.False(target.TryGetProperty("Server", out _));
        Assert.False(target.TryGetProperty("Database", out _));
        Assert.False(target.TryGetProperty("Encrypt", out _));
    }
}

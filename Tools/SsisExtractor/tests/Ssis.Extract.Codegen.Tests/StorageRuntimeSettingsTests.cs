using System.Text.Json;
using Xunit;

namespace Ssis.Extract.Codegen.Tests;

/// <summary>Runtime storage/notification switches: the settings schema (useS3, serviceUrl, forcePathStyle, local folders,
/// sendEmail) and the appsettings.json they produce. Storage__UseS3 and Notification__SendEmail default to false.</summary>
public class StorageRuntimeSettingsTests
{
    private static string Json(string singleQuoted) => singleQuoted.Replace('\'', '"');

    private static GenerateSettingsException Rejects(string singleQuoted)
    {
        var ex = Assert.Throws<GenerateSettingsException>(() => GenerateSettings.Parse(Json(singleQuoted)));
        return ex;
    }

    private static JsonDocument PackageAppSettings(EmitResult result) =>
        JsonDocument.Parse(result.Files.Single(f => f.RelativePath == "appsettings.json").Content);

    private static ProjectRequest S3Request(StorageSettings? storage, bool includeNotifications = false, bool sendEmail = false) => new(
        "LoadEmployees",
        [new FileSourceEntryRequest("Employees", @"D:\Data\Input", "Employees.csv")],
        new DatabaseAuthRequest("Windows", UserId: null),
        OnSuccessRecipients: ["reports@example.local"],
        OnFailureRecipients: ["oncall@example.local"])
    {
        UseS3Storage = true,
        IncludeNotifications = includeNotifications,
        SendEmail = sendEmail,
        StorageOverride = storage,
    };

    [Fact]
    public void Parse_ReadsUseS3ServiceUrlForcePathStyleAndLocalFolders()
    {
        var s = GenerateSettings.Parse(Json("""{'defaults':{'storage':{'mode':'s3','useS3':true,'bucket':'b','serviceUrl':'http://minio:9000','forcePathStyle':true,'local':{'inputFolder':'D:/in','outputFolder':'D:/out'}}}}""")).Defaults.Storage!;

        Assert.Equal(true, s.UseS3);
        Assert.Equal("http://minio:9000", s.ServiceUrl);
        Assert.Equal(true, s.ForcePathStyle);
        Assert.Equal("D:/in", s.Local!.InputFolder);
        Assert.Equal("D:/out", s.Local.OutputFolder);
    }

    [Fact]
    public void Parse_RejectsTheRenamedEnabledKey_NamingSendEmailAsItsReplacement()
    {
        var ex = Rejects("""{'defaults':{'notifications':{'enabled':true}}}""");
        Assert.Equal("$.defaults.notifications.enabled", ex.JsonPath);
        Assert.Contains("sendEmail", ex.Message);
    }

    [Theory]
    [InlineData("ftp://bucket.example")]
    [InlineData("not a url")]
    [InlineData("/relative/path")]
    public void Parse_RejectsAServiceUrlThatIsNotAbsoluteHttpOrHttps(string url)
    {
        var ex = Rejects("""{'defaults':{'storage':{'serviceUrl':'""" + url + """'}}}""");
        Assert.Equal("$.defaults.storage.serviceUrl", ex.JsonPath);
    }

    [Fact]
    public void Parse_RejectsAnUnknownKeyInsideLocal()
    {
        var ex = Rejects("""{'defaults':{'storage':{'local':{'inputFolder':'D:/in','folder':'x'}}}}""");
        Assert.Equal("$.defaults.storage.local.folder", ex.JsonPath);
    }

    [Fact]
    public void Parse_RejectsANonBooleanUseS3()
    {
        var ex = Rejects("""{'defaults':{'storage':{'useS3':'yes'}}}""");
        Assert.Equal("$.defaults.storage.useS3", ex.JsonPath);
    }

    [Fact]
    public void Merge_PackageLocalFolderWins_AndAnUnsetOneFallsThroughToTheDefault()
    {
        var merged = GenerateSettings.Parse(Json("""
            {'defaults':{'storage':{'local':{'inputFolder':'D:/default-in','outputFolder':'D:/default-out'}}},
             'packages':{'LoadEmployees':{'storage':{'local':{'outputFolder':'D:/pkg-out'}}}}}
            """)).ForPackage("LoadEmployees").Storage!.Local!;

        Assert.Equal("D:/default-in", merged.InputFolder);
        Assert.Equal("D:/pkg-out", merged.OutputFolder);
    }

    [Fact]
    public void Emit_WritesStorageUseS3False_ByDefault_WithNoServiceUrlWhenUnset()
    {
        var root = PackageAppSettings(ProjectEmitter.Emit(S3Request(new StorageSettings("s3", "b", "us-east-1", "ssis/"))));

        var storage = root.RootElement.GetProperty("Storage");
        Assert.False(storage.GetProperty("UseS3").GetBoolean());
        Assert.Equal("b", storage.GetProperty("Bucket").GetString());
        Assert.Equal("us-east-1", storage.GetProperty("Region").GetString());
        Assert.Equal("ssis/", storage.GetProperty("Prefix").GetString());
        Assert.False(storage.GetProperty("ForcePathStyle").GetBoolean());
        Assert.False(storage.TryGetProperty("ServiceUrl", out _));
    }

    [Fact]
    public void Emit_WritesServiceUrlAndForcePathStyleAndUseS3_WhenSettingsSetThem()
    {
        var root = PackageAppSettings(ProjectEmitter.Emit(S3Request(new StorageSettings("s3", "b", "us-east-1", "p",
            UseS3: true, ServiceUrl: "http://minio:9000", ForcePathStyle: true))));

        var storage = root.RootElement.GetProperty("Storage");
        Assert.True(storage.GetProperty("UseS3").GetBoolean());
        Assert.Equal("http://minio:9000", storage.GetProperty("ServiceUrl").GetString());
        Assert.True(storage.GetProperty("ForcePathStyle").GetBoolean());
    }

    [Fact]
    public void Emit_WritesNoStorageSection_ForAPackageThatIsNotS3Capable()
    {
        var request = new ProjectRequest("LoadEmployees", [], new DatabaseAuthRequest("Windows", UserId: null), [], []);
        var root = PackageAppSettings(ProjectEmitter.Emit(request));
        Assert.False(root.RootElement.TryGetProperty("Storage", out _));
    }

    [Fact]
    public void Emit_NotificationSendEmailIsFalse_ByDefault_AndOnlyTrueWhenSettingsSayso()
    {
        var off = PackageAppSettings(ProjectEmitter.Emit(S3Request(null, includeNotifications: true)));
        Assert.False(off.RootElement.GetProperty("Notification").GetProperty("SendEmail").GetBoolean());

        var on = PackageAppSettings(ProjectEmitter.Emit(S3Request(null, includeNotifications: true, sendEmail: true)));
        Assert.True(on.RootElement.GetProperty("Notification").GetProperty("SendEmail").GetBoolean());
    }

    [Fact]
    public void Emit_AppliesInputFolder_ToReadEntries_AndOutputFolder_ToWriteEntries()
    {
        var request = new ProjectRequest("Pkg",
            [
                new FileSourceEntryRequest("Read", @"D:\orig\in", "a.csv"),
                new FileSourceEntryRequest("Write", @"D:\orig\out", "b.csv", Writes: true),
            ],
            new DatabaseAuthRequest("Windows", UserId: null), [], [])
        {
            StorageOverride = new StorageSettings(null, null, null, null, Local: new LocalFolderSettings("/data/in", "/data/out")),
        };

        var files = PackageAppSettings(ProjectEmitter.Emit(request)).RootElement.GetProperty("FileSource").GetProperty("Files");

        Assert.Equal("/data/in", files.GetProperty("Read").GetProperty("SourceFolder").GetString());
        Assert.Equal("a.csv", files.GetProperty("Read").GetProperty("SourceFileName").GetString());
        Assert.Equal("/data/out", files.GetProperty("Write").GetProperty("SourceFolder").GetString());
        Assert.Equal("b.csv", files.GetProperty("Write").GetProperty("SourceFileName").GetString());
    }

    [Fact]
    public void Emit_KeepsTheDtsxPath_WhenNoLocalFolderIsSet()
    {
        var request = new ProjectRequest("Pkg", [new FileSourceEntryRequest("Read", @"D:\orig\in", "a.csv")],
            new DatabaseAuthRequest("Windows", UserId: null), [], []);

        var files = PackageAppSettings(ProjectEmitter.Emit(request)).RootElement.GetProperty("FileSource").GetProperty("Files");
        Assert.Equal(@"D:\orig\in", files.GetProperty("Read").GetProperty("SourceFolder").GetString());
    }

    [Fact]
    public void Development_AlwaysRedirectsToTestData_EvenWhenS3Capable()
    {
        var result = ProjectEmitter.Emit(S3Request(new StorageSettings("s3", "b", "r", "p")));
        var dev = JsonDocument.Parse(result.Files.Single(f => f.RelativePath == "appsettings.Development.json").Content);

        Assert.Equal("TestData", dev.RootElement.GetProperty("FileSource").GetProperty("Files").GetProperty("Employees").GetProperty("SourceFolder").GetString());
        Assert.False(dev.RootElement.TryGetProperty("Storage", out _));
    }
}
using System.Text.Json.Nodes;

namespace Ssis.Extract.Codegen.Tests;

/// <summary>Chunk D: the Serilog provider's emitted shape, and the proof that every other provider emits none of it.</summary>
public class SerilogLoggingTests
{
    private static ProjectRequest Project(LoggingSettings? logging) => new(
        "LoadEmployees",
        [new FileSourceEntryRequest("Employees", @"D:\Data\Input", "Employees.csv")],
        new DatabaseAuthRequest("Windows", UserId: null),
        OnSuccessRecipients: [],
        OnFailureRecipients: [])
    {
        LoggingOverride = logging,
    };

    private static string Csproj(ProjectRequest request) =>
        ProjectEmitter.Emit(request).Files.Single(f => f.RelativePath == "LoadEmployees.csproj").Content;

    private static JsonNode AppSettings(ProjectRequest request) =>
        JsonNode.Parse(ProjectEmitter.Emit(request).Files.Single(f => f.RelativePath == "appsettings.json").Content)!;

    [Fact]
    public void Serilog_ConsoleOnly_ReferencesConsoleSinkOnly_AndWritesOneConsoleSink()
    {
        var request = Project(new LoggingSettings("serilog", ["console"], null, "Debug", null));

        var csproj = Csproj(request);
        Assert.Contains("<PackageReference Include=\"Serilog.Extensions.Hosting\" />", csproj);
        Assert.Contains("<PackageReference Include=\"Serilog.Settings.Configuration\" />", csproj);
        Assert.Contains("<PackageReference Include=\"Serilog.Sinks.Console\" />", csproj);
        Assert.DoesNotContain("Serilog.Sinks.File", csproj);

        var serilog = AppSettings(request)["Serilog"]!;
        Assert.Equal("Debug", serilog["MinimumLevel"]!["Default"]!.GetValue<string>());
        Assert.Equal("Warning", serilog["MinimumLevel"]!["Override"]!["Microsoft"]!.GetValue<string>());
        Assert.Equal("Serilog.Sinks.Console", serilog["Using"]!.AsArray().Single()!.GetValue<string>());
        var writeTo = serilog["WriteTo"]!.AsArray();
        Assert.Single(writeTo);
        Assert.Equal("Console", writeTo[0]!["Name"]!.GetValue<string>());
    }

    [Fact]
    public void Serilog_ConsoleAndFile_ReferencesFileSink_AndWritesDailyRollingFileWithDefaultPath()
    {
        var request = Project(new LoggingSettings("serilog", ["console", "file"], null, null, null));

        Assert.Contains("<PackageReference Include=\"Serilog.Sinks.File\" />", Csproj(request));

        var serilog = AppSettings(request)["Serilog"]!;
        Assert.Equal("Information", serilog["MinimumLevel"]!["Default"]!.GetValue<string>());
        Assert.Equal(2, serilog["Using"]!.AsArray().Count);
        var file = serilog["WriteTo"]!.AsArray()[1]!;
        Assert.Equal("File", file["Name"]!.GetValue<string>());
        Assert.Equal("logs/LoadEmployees-.log", file["Args"]!["path"]!.GetValue<string>());
        Assert.Equal("Day", file["Args"]!["rollingInterval"]!.GetValue<string>());
        Assert.Equal(14, file["Args"]!["retainedFileCountLimit"]!.GetValue<int>());
        Assert.False(file["Args"]!["shared"]!.GetValue<bool>());
    }

    [Fact]
    public void Serilog_FilePath_IsUsedVerbatim_WhenSet()
    {
        var request = Project(new LoggingSettings("serilog", ["file"], @"D:\tmp\logs\run-.log", "Warning", null));

        var file = AppSettings(request)["Serilog"]!["WriteTo"]!.AsArray().Single()!;
        Assert.Equal(@"D:\tmp\logs\run-.log", file["Args"]!["path"]!.GetValue<string>());
        Assert.Equal("Warning", AppSettings(request)["Serilog"]!["MinimumLevel"]!["Default"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("Trace", "Verbose")]
    [InlineData("Critical", "Fatal")]
    [InlineData("Debug", "Debug")]
    public void Serilog_MapsOnlyTheNamesSerilogDoesNotShareWithMicrosoftLogging(string setting, string serilogName)
    {
        var request = Project(new LoggingSettings("serilog", null, null, setting, null));

        Assert.Equal(serilogName, AppSettings(request)["Serilog"]!["MinimumLevel"]!["Default"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("ilogger")]
    [InlineData(null)]
    public void NonSerilog_EmitsNoSerilogAnything_InProjectOrAppSettings(string? provider)
    {
        var request = Project(provider is null ? null : new LoggingSettings(provider, ["console", "file"], null, "Debug", null));

        Assert.DoesNotContain("Serilog", Csproj(request));
        Assert.Null(AppSettings(request)["Serilog"]);
    }

    [Fact]
    public void Program_Serilog_WiresAddSerilogBeforeBuild_AndAddsTheUsing()
    {
        var program = ProgramEmitter.Emit(new ProgramRequest("P", "P", "PDbContext", [], [], []) { UseSerilog = true })
            .Files.Single(f => f.RelativePath == "Program.cs").Content;

        Assert.Contains("using Serilog;", program);
        var add = program.IndexOf("builder.Services.AddSerilog((services, cfg) =>", StringComparison.Ordinal);
        var build = program.IndexOf("using var host = builder.Build();", StringComparison.Ordinal);
        Assert.True(add >= 0 && add < build, "AddSerilog must come before builder.Build()");
        Assert.Contains("Enrich.FromLogContext()", program);
    }

    [Fact]
    public void Program_NonSerilog_HasNoSerilogReferenceAtAll()
    {
        var program = ProgramEmitter.Emit(new ProgramRequest("P", "P", "PDbContext", [], [], [])).Files.Single(f => f.RelativePath == "Program.cs").Content;

        Assert.DoesNotContain("Serilog", program);
    }
}
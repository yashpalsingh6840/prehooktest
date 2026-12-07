namespace Ssis.Extract.Codegen;

/// <summary>
/// Emits <c>{Package}.Tests/RunAsyncTests.cs</c> -- the one generated test the taxonomy table
/// (<c>Docs/Generated-Tests-Plan.md</c>) marks "always emittable", regardless of a package's own
/// shape. For most packages the fault is injected at <c>GetBindTokenAsync</c> specifically: every
/// generated <c>RunAsync</c> calls it, unconditionally, as the first statement inside its own
/// <c>try</c> block after BeginAsync succeeds (see <c>PackageClassEmitter</c>'s own emitted
/// bootstrap) -- so that test needs no real file, no real row, and no knowledge of which step a
/// package happens to have first. A Lookup-bearing package is the one real exception: its own
/// reference-table preload runs even earlier, before BeginAsync, and always fails for real against
/// PackageHarness's deliberately-unreachable connection string (LookupCache.LoadAsync takes a raw
/// connection string, never IUnitOfWork, so nothing can fake it) -- that failure is what such a
/// package's test exercises instead, and its assertions differ accordingly (see this class's own
/// <c>Emit</c> method and its <c>usesLookupPreload</c> parameter). A package whose very first
/// wave is itself concurrent (8.6) is a second exception: RunAsync defers that initial
/// <c>BeginAsync</c>/<c>GetBindTokenAsync</c> pair until after the wave, since nothing sequential
/// runs before it to need one, so the fault instead fires inside each concurrent branch's own
/// <c>RunBranchAsync</c> call (see <c>Emit</c>'s own <c>firstWaveIsConcurrent</c> parameter). The
/// failure-path Fact above is still generatable from nothing but the package's own name and
/// shape; the optional happy-path
/// Fact (phase 6.9) needs one more thing -- the generated source method name/row type pair for
/// each SQL/Excel source PackageClassEmitter gave a fake-override seam, so it can set that seam
/// before calling RunAsync -- unlike every other row in the taxonomy table, which needs the
/// package's own full real shape (a row count, a statement's own SQL text, ...).
/// </summary>
public static class RunAsyncFailureTestEmitter
{
    /// <param name="supportsHappyPath">See <c>PackageClassEmitter.Emit</c>'s own
    /// <c>supportsFakeHappyPath</c> out parameter -- true only when every source/step in this
    /// package is one FakeUnitOfWork/PackageHarness can fully fake with no real connectivity at
    /// all, which is what makes a genuine, whole-package, no-database RunAsync happy-path
    /// assertion meaningful rather than a coin flip on whichever component happens to need a
    /// real server.</param>
    /// <param name="usesLookupPreload">See <c>PackageClassEmitter.Emit</c>'s own parameter of the
    /// same name -- when true, this package's own Lookup reference-table preload runs FIRST inside
    /// RunAsync's try block, before BeginAsync, and always fails for real against PackageHarness's
    /// deliberately-unreachable fake connection string (see TestDoublesEmitter's own
    /// ConnectTimeoutSeconds=1 comment). That real failure -- not a ThrowOnGetBindToken fault
    /// injection, which such a package's RunAsync never even reaches -- is what this test exercises,
    /// and it means BeginAsync itself never ran, so nothing was ever rolled back.</param>
    /// <param name="includeNotifications">Mirrors PackageGenerator.Generate's own parameter of the
    /// same name -- when false, the generated RunAsync never calls IPackageResultNotifier at all,
    /// so `harness.Notifier.Result` stays null on every path and these assertions must be
    /// skipped rather than asserted against.</param>
    /// <param name="fakeOverrideSources">Phase 6.9 -- one (generated source method name, fully
    /// qualified row type name) pair per SQL/Excel source PackageClassEmitter gave its own
    /// {Method}FakeOverride seam (see ComponentMethodEntry.FakeOverrideNamespaceSuffix's own doc
    /// comment). Empty for a CSV/fixed-width-only package -- that shape never needed an override
    /// to support the happy path. Ignored when <paramref name="supportsHappyPath"/> is false.</param>
    /// <param name="firstWaveIsConcurrent">8.6 -- see <c>PackageClassEmitter.Emit</c>'s own
    /// parameter of the same name. When true (and <paramref name="usesLookupPreload"/> is false,
    /// which always takes priority -- a Lookup preload's own failure mode is unrelated to
    /// concurrency), RunAsync's generated bootstrap never calls <c>BeginAsync</c>/
    /// <c>GetBindTokenAsync</c> on the AMBIENT uow before the wave at all, so
    /// <c>ThrowOnGetBindToken</c> instead fires inside EVERY concurrent branch's own
    /// <c>RunBranchAsync</c> call (each branch resolves its own FakeUnitOfWork, and the harness
    /// applies the same fault to every one resolved -- see TestDoublesEmitter's own factory). More
    /// than one FakeUnitOfWork is created as a result, so the single-<c>uow</c> assertions the
    /// other shape uses no longer apply; see this method's own branch below for what does.</param>
    /// <summary>U5: seeds each Lookup cache's {Field}FakeOverride with ONE reference row whose key is the
    /// default value of the join property on a fresh source row (string "" by the generated row type's own
    /// initializer), so the happy path's lookup finds a match without any real reference table.</summary>
    private static List<string> LookupOverrideLines(string rootNamespace, IReadOnlyList<(string FieldName, LookupPreload Lookup)> lookupOverrides)
    {
        var lines = new List<string>();
        foreach (var (fieldName, lookup) in lookupOverrides)
        {
            var cacheRow = $"{rootNamespace}.Mapping.{lookup.CacheClassName}.ReferenceRow";
            var rowType = $"{lookup.RowTypeNamespace}.{lookup.RowTypeName}";
            var key = $"new {rowType}().{PackageGenerator.SanitizeIdentifier(lookup.JoinInputColumn)}";
            lines.Add("        // Lookup '" + lookup.LookupName + "': one reference row keyed by the default join value, so the lookup matches.");
            lines.Add($"        package.{fieldName}FakeOverride = () => new Etl.Core.Data.DictionaryLookupCache<{lookup.KeyClrType}, {cacheRow}>(");
            lines.Add($"            new System.Collections.Generic.Dictionary<{lookup.KeyClrType}, {cacheRow}> {{ [{key}] = new {cacheRow}() }});");
        }
        return lines;
    }

    /// <summary>P4.4: the seed lines shared by both happy-path tests -- an SCD reference loader is
    /// overridden with an empty dictionary (every source row becomes New), and each ForEach File Loop
    /// folder gets one file so the loop body runs once in the in-memory store.</summary>
    private static List<string> HappyPathSeedLines(IReadOnlyList<(string MethodName, string KeyClrType)> scd, IReadOnlyList<(string Key, string FileName)> seeds)
    {
        var lines = new List<string>();
        foreach (var (methodName, keyClrType) in scd)
            lines.Add($"        package.{methodName} = () => new System.Collections.Generic.Dictionary<{keyClrType}, object?[]>();");
        foreach (var (key, fileName) in seeds)
            lines.Add($"        await harness.WriteFileAsync(Path.Combine(harness.ForEachLoopFolder({ProgramEmitter.CSharpStringLiteral(key)}), {ProgramEmitter.CSharpStringLiteral(fileName)}), \"seed\");");
        return lines;
    }

    /// <summary>P4.4: the file name a ForEach File Loop happy-path seed uses, so the loop's own FileSpec
    /// matches it. Null (no seed, the loop just enumerates zero files as before) for any mask this
    /// simple rule cannot express.</summary>
    public static string? SeedFileNameFor(string fileSpec)
    {
        if (fileSpec == "*") return "seed.txt";
        if (fileSpec.StartsWith("*.", StringComparison.Ordinal) && fileSpec.IndexOfAny(new[] { '*', '?', ';' }, 1) < 0)
            return "seed" + fileSpec.Substring(1);
        return null;
    }

    public static GeneratedFile Emit(
        string rootNamespace, string packageClassName, bool hasFailureHandlers, bool supportsHappyPath, bool usesLookupPreload,
        bool firstWaveIsConcurrent = false,
        bool includeNotifications = false,
        IReadOnlyList<(string MethodName, string FullyQualifiedRowTypeName)>? fakeOverrideSources = null,
        IReadOnlyList<(string FieldName, LookupPreload Lookup)>? lookupOverrides = null,
        IReadOnlyList<string>? fileSystemSourceKeys = null,
        IReadOnlyList<(string MethodName, string KeyClrType)>? scdReferenceOverrides = null,
        IReadOnlyList<(string Key, string FileName)>? forEachSeeds = null)
    {
        fakeOverrideSources ??= [];
        lookupOverrides ??= [];
        fileSystemSourceKeys ??= [];
        scdReferenceOverrides ??= [];
        forEachSeeds ??= [];
        var lines = new List<string>
        {
            "// <auto-generated>",
            "// Generated by `ssisx generate` -- starter tests proving RunAsync's own failure path",
            "// (rollback, failure handlers if any, a Succeeded=false notification) and, where this",
            "// package's own shape allows it with no real connectivity, its happy path too, all",
            "// without a real database. Regenerating this file freely discards any hand edits.",
            "// </auto-generated>",
            "#nullable enable",
            "using Etl.Core.Hosting;",
            "using Xunit;",
            $"using {rootNamespace}.TestDoubles;",
            "",
            $"namespace {rootNamespace}.Tests;",
            "",
            "public class RunAsyncTests",
            "{",
            "    [Fact]",
        };

        if (usesLookupPreload)
        {
            lines.Add("    public async Task RunAsync_RollsBackAndNotifiesFailure_WhenTheRunCannotStart()");
            lines.Add("    {");
            lines.Add("        // No ThrowOnGetBindToken here -- this package's own Lookup reference-table preload");
            lines.Add("        // runs before BeginAsync (see {Package}.cs's own bootstrap) and always fails for");
            lines.Add("        // real against PackageHarness's deliberately-unreachable fake connection string,");
            lines.Add("        // so that real failure is the fault this test exercises, not an injected one.");
            lines.Add("        using var harness = new PackageHarness();");
            lines.Add("        var package = harness.Package();");
            lines.Add("");
            lines.Add("        var exitCode = await package.RunAsync(CancellationToken.None);");
            lines.Add("");
            lines.Add("        Assert.Equal(ExitCode.LoadFailed, exitCode);");
            lines.Add("        var uow = Assert.Single(harness.CreatedUnitsOfWork);");
            lines.Add("        // BeginAsync never ran (the Lookup preload failed before reaching it), so there is");
            lines.Add("        // no transaction to roll back -- see PackageClassEmitter's own uowActive guard.");
            lines.Add("        Assert.False(uow.BeginCalled);");
            lines.Add("        Assert.False(uow.RollbackCalled);");
            lines.Add("        Assert.False(uow.CommitCalled);");
            if (includeNotifications)
            {
                lines.Add("        Assert.NotNull(harness.Notifier.Result);");
                lines.Add("        Assert.False(harness.Notifier.Result!.Succeeded);");
            }

            if (hasFailureHandlers)
            {
                lines.Add("        // A failure handler is still attempted here even though no transaction was ever");
                lines.Add("        // opened -- ExecuteSqlWithoutTransactionAsync's own precondition only blocks a");
                lines.Add("        // CURRENTLY active transaction, which this state (BeginAsync never reached) is not.");
                lines.Add("        Assert.NotEmpty(uow.ExecutedSqlWithoutTransaction);");
                if (includeNotifications)
                    lines.Add("        Assert.NotEmpty(harness.Notifier.Result!.FailureHandlersRun);");
            }

            lines.Add("    }");
        }
        else if (firstWaveIsConcurrent)
        {
            // 8.6: this package's own first wave is concurrent, so RunAsync never opens the
            // ambient transaction (or fetches its bind token) before it -- see PackageClassEmitter's
            // own emitted bootstrap. ThrowOnGetBindToken instead fires inside EACH concurrent
            // branch's own RunBranchAsync call (every FakeUnitOfWork resolved from DI gets the
            // same fault, see TestDoublesEmitter), so more than one is created: the ambient one
            // (never began at all) plus one per branch (began, then faulted before its own
            // try/catch -- RunBranchAsync's GetBindTokenAsync call sits OUTSIDE it -- so neither
            // committed nor rolled back).
            lines.Add("    public async Task RunAsync_RollsBackAndNotifiesFailure_WhenTheRunCannotStart()");
            lines.Add("    {");
            lines.Add("        using var harness = new PackageHarness();");
            lines.Add("        harness.ThrowOnGetBindToken = new InvalidOperationException(\"synthetic failure injected by RunAsyncTests\");");
            lines.Add("        var package = harness.Package();");
            lines.Add("");
            lines.Add("        var exitCode = await package.RunAsync(CancellationToken.None);");
            lines.Add("");
            lines.Add("        Assert.Equal(ExitCode.LoadFailed, exitCode);");
            lines.Add("        var uows = harness.CreatedUnitsOfWork.ToList();");
            lines.Add("        // This package's own first wave is concurrent (see {Package}.cs's own bootstrap),");
            lines.Add("        // so the fault fires inside each branch's own RunBranchAsync, not on the ambient");
            lines.Add("        // uow -- which is still resolved (the top-level `var uow = ...` always runs) but");
            lines.Add("        // never gets as far as BeginAsync.");
            lines.Add("        var ambient = Assert.Single(uows, u => !u.BeginCalled);");
            lines.Add("        Assert.False(ambient.RollbackCalled);");
            lines.Add("        Assert.False(ambient.CommitCalled);");
            lines.Add("        var branchUows = uows.Where(u => u.BeginCalled).ToList();");
            lines.Add("        Assert.NotEmpty(branchUows);");
            lines.Add("        Assert.All(branchUows, u =>");
            lines.Add("        {");
            lines.Add("            // RunBranchAsync calls GetBindTokenAsync BEFORE its own try/catch, so a fault");
            lines.Add("            // there propagates with no rollback attempted on that branch's own transaction.");
            lines.Add("            Assert.False(u.CommitCalled);");
            lines.Add("            Assert.False(u.RollbackCalled);");
            lines.Add("        });");
            if (includeNotifications)
            {
                lines.Add("        Assert.NotNull(harness.Notifier.Result);");
                lines.Add("        Assert.False(harness.Notifier.Result!.Succeeded);");
            }

            if (hasFailureHandlers)
            {
                lines.Add("        // A handler runs against the AMBIENT uow specifically (RunAsync's own catch block");
                lines.Add("        // only ever touches that one) -- its own _transactionActive precondition allows");
                lines.Add("        // this since BeginAsync was never reached on it either.");
                lines.Add("        Assert.NotEmpty(ambient.ExecutedSqlWithoutTransaction);");
                if (includeNotifications)
                    lines.Add("        Assert.NotEmpty(harness.Notifier.Result!.FailureHandlersRun);");
            }

            lines.Add("    }");
        }
        else
        {
            lines.Add("    public async Task RunAsync_RollsBackAndNotifiesFailure_WhenTheRunCannotStart()");
            lines.Add("    {");
            lines.Add("        using var harness = new PackageHarness();");
            lines.Add("        harness.ThrowOnGetBindToken = new InvalidOperationException(\"synthetic failure injected by RunAsyncTests\");");
            lines.Add("        var package = harness.Package();");
            lines.Add("");
            lines.Add("        var exitCode = await package.RunAsync(CancellationToken.None);");
            lines.Add("");
            lines.Add("        Assert.Equal(ExitCode.LoadFailed, exitCode);");
            lines.Add("        var uow = Assert.Single(harness.CreatedUnitsOfWork);");
            lines.Add("        Assert.True(uow.RollbackCalled);");
            lines.Add("        Assert.False(uow.CommitCalled);");
            if (includeNotifications)
            {
                lines.Add("        Assert.NotNull(harness.Notifier.Result);");
                lines.Add("        Assert.False(harness.Notifier.Result!.Succeeded);");
            }

            if (hasFailureHandlers)
            {
                lines.Add("        // Nothing reached its own normal position before the fault fired, so every");
                lines.Add("        // failure handler this package declares runs from the catch block -- after the");
                lines.Add("        // rollback (FakeUnitOfWork.ExecuteSqlWithoutTransactionAsync's own precondition),");
                lines.Add("        // never before it.");
                lines.Add("        Assert.NotEmpty(uow.ExecutedSqlWithoutTransaction);");
                if (includeNotifications)
                    lines.Add("        Assert.NotEmpty(harness.Notifier.Result!.FailureHandlersRun);");
            }

            lines.Add("    }");
        }

        if (supportsHappyPath)
        {
            lines.Add("");
            lines.Add("    [Fact]");
            lines.Add("    public async Task RunAsync_Succeeds_AgainstFakesWithNoFaultInjected()");
            lines.Add("    {");
            // useSampleDataForFileSources: true -- this test runs the WHOLE pipeline against fakes,
            // including a real CSV/fixed-width read, so it needs the harness's own Tier-A synthetic
            // sample rather than the real TestData/ file a LOCAL-DATA fill may not have supplied yet
            // (see PackageHarness's own doc comment on this parameter).
            lines.Add("        using var harness = new PackageHarness(useSampleDataForFileSources: true);");
            lines.Add("        var package = harness.Package();");
            if (fakeOverrideSources.Count > 0)
            {
                lines.Add("        // Each SQL/Excel source in this package gets a fake, single (default-initialized)");
                lines.Add("        // row instead of ever opening a real connection or file -- see {Package}.cs's own");
                lines.Add("        // {Method}FakeOverride seam.");
                foreach (var (methodName, rowType) in fakeOverrideSources)
                    lines.Add($"        package.{methodName}FakeOverride = () => new FakeRowSource<{rowType}>(\"{methodName}\", [new {rowType}()]);");
            }
            lines.AddRange(HappyPathSeedLines(scdReferenceOverrides, forEachSeeds));
            if (fileSystemSourceKeys.Count > 0)
                lines.Add("        // Each File System Task's source is seeded in the harness's own in-memory store, so its Copy has a real file.");
            foreach (var fstKey in fileSystemSourceKeys)
                lines.Add($"        await harness.WriteFileAsync(harness.FileSystemTaskPath({ProgramEmitter.CSharpStringLiteral(fstKey)}), \"x\");");            lines.AddRange(LookupOverrideLines(rootNamespace, lookupOverrides));
            lines.Add("");
            lines.Add("        var exitCode = await package.RunAsync(CancellationToken.None);");
            lines.Add("");
            lines.Add("        Assert.Equal(ExitCode.Success, exitCode);");
            lines.Add("        Assert.NotEmpty(harness.CreatedUnitsOfWork);");
            lines.Add("        Assert.All(harness.CreatedUnitsOfWork, uow =>");
            lines.Add("        {");
            lines.Add("            Assert.True(uow.CommitCalled);");
            lines.Add("            Assert.False(uow.RollbackCalled);");
            lines.Add("        });");
            if (includeNotifications)
            {
                lines.Add("        Assert.NotNull(harness.Notifier.Result);");
                lines.Add("        Assert.True(harness.Notifier.Result!.Succeeded);");
                lines.Add("        Assert.Empty(harness.Notifier.Result!.FailureHandlersRun);");
            }
            lines.Add("    }");

            // P2.2 (D2): a PerTask run must never open a transaction. The harness's own
            // transactionMode argument is the ONLY thing that changes between this test and the
            // happy path above.
            lines.Add("");
            lines.Add("    [Fact]");
            lines.Add("    public async Task RunAsync_PerTaskMode_NeverBeginsATransaction()");
            lines.Add("    {");
            lines.Add("        using var harness = new PackageHarness(useSampleDataForFileSources: true, transactionMode: \"PerTask\");");
            lines.Add("        var package = harness.Package();");
            foreach (var (methodName, rowType) in fakeOverrideSources)
                lines.Add($"        package.{methodName}FakeOverride = () => new FakeRowSource<{rowType}>(\"{methodName}\", [new {rowType}()]);");
            lines.AddRange(HappyPathSeedLines(scdReferenceOverrides, forEachSeeds));
            if (fileSystemSourceKeys.Count > 0)
                lines.Add("        // Each File System Task's source is seeded in the harness's own in-memory store, so its Copy has a real file.");
            foreach (var fstKey in fileSystemSourceKeys)
                lines.Add($"        await harness.WriteFileAsync(harness.FileSystemTaskPath({ProgramEmitter.CSharpStringLiteral(fstKey)}), \"x\");");            lines.AddRange(LookupOverrideLines(rootNamespace, lookupOverrides));
            lines.Add("");
            lines.Add("        var exitCode = await package.RunAsync(CancellationToken.None);");
            lines.Add("");
            lines.Add("        Assert.Equal(ExitCode.Success, exitCode);");
            lines.Add("        Assert.NotEmpty(harness.CreatedUnitsOfWork);");
            lines.Add("        Assert.All(harness.CreatedUnitsOfWork, uow =>");
            lines.Add("        {");
            lines.Add("            Assert.False(uow.BeginCalled);");
            lines.Add("            Assert.False(uow.CommitCalled);");
            lines.Add("            Assert.False(uow.RollbackCalled);");
            lines.Add("        });");
            lines.Add("    }");
        }

        // P4.4b: the two test-only seams every package class carries (PackageClassEmitter). RunAsync
        // overwrites both fields on every run, so the effect a test can observe is the stored field
        // itself, read back by reflection -- there is no production surface for it.
        lines.Add("");
        lines.Add("    [Fact]");
        lines.Add("    public void TestSeams_StoreTheLoadContextAndTransactionMode()");
        lines.Add("    {");
        lines.Add("        using var harness = new PackageHarness();");
        lines.Add("        var package = harness.Package();");
        lines.Add("        var load = new Etl.Core.Abstractions.LoadContext(Guid.NewGuid(), DateTime.UtcNow, \"SeamTest\");");
        lines.Add("        package.SetLoadContextForTests(load);");
        lines.Add("        Assert.Same(load, SeamField<Etl.Core.Abstractions.LoadContext>(package, \"_load\"));");
        lines.Add("        package.SetTransactionModeForTests(false);");
        lines.Add("        Assert.False(SeamField<bool>(package, \"_wholePackage\"));");
        lines.Add("        package.SetTransactionModeForTests(true);");
        lines.Add("        Assert.True(SeamField<bool>(package, \"_wholePackage\"));");
        lines.Add("    }");
        lines.Add("");
        lines.Add("    private static T SeamField<T>(object target, string name) =>");
        lines.Add("        (T)target.GetType().GetField(name, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(target)!;");
        lines.Add("}");

        return new GeneratedFile("RunAsyncTests.cs", Rendering.JoinLines(lines));
    }
}

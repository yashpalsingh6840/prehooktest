using System.Text;
using System.Text.RegularExpressions;
using Ssis.Extract.Dtsx;
using Ssis.Extract.Model.Analysis;
using Ssis.Extract.Model.Package;
using Ssis.Extract.Model.Pipeline;
using Ssis.Extract.Model.Shared;

namespace Ssis.Extract.Codegen;

/// <summary>What <see cref="AiPacketEmitter.Emit"/> produced for one package: the work packets
/// (one per Tier 1/2 gap) and the <see cref="GapSpec"/> index row for EVERY gap, packet or not.</summary>
public sealed record AiPacketResult(List<GeneratedFile> Packets, List<GapSpec> Gaps);

/// <summary>
/// Turns a Tier 1/2 <see cref="GenerationGap"/> into a self-contained markdown work packet: the
/// exact contract to satisfy, the real evidence already extracted from the .dtsx, and the SSIS
/// semantics a correct answer has to preserve.
///
/// <b>Why a file rather than an API call.</b> The transport is deliberately a human pasting this
/// into a chat window: a client site running this tool has no guarantee of outbound network
/// access or an API key, and a human in the loop is the point rather than an inconvenience -- an
/// AI-authored fill is reviewed work product, not a silent guess, which is the whole property
/// this tool exists to protect. Because the contract is "packet in, fill out", swapping the
/// transport later (an API call, a subagent) changes nothing about the format.
///
/// <b>What this deliberately does NOT do.</b> Tier 3 gaps (<see cref="GapTier.MissingToolSupport"/>)
/// get no packet at all. Patching those per-package would hide ONE systemic emitter gap behind N
/// one-off hand-written patches -- the opposite of what the portfolio readiness report exists to
/// surface. They belong in the emitter, with a fixture and a test.
/// </summary>
public static class AiPacketEmitter
{
    /// <summary><paramref name="generatedFiles"/> is the SAME <c>PackageGenerateResult.Files</c>
    /// list <c>ssisx generate</c> is about to write to disk -- passed through purely so a
    /// Script Task/Script Component packet can quote that class's own real <c>using</c> lines and
    /// namespace verbatim (Phase 4.1, P1) instead of a generic placeholder a literal answer can't
    /// compile against. Optional (defaults to empty) so an existing caller that only has the gaps,
    /// not the files, still gets a packet -- just without the resolved skeleton.</summary>
    public static AiPacketResult Emit(PackageSpec package, IReadOnlyList<GenerationGap> gaps, IReadOnlyList<GeneratedFile>? generatedFiles = null)
    {
        generatedFiles ??= [];
        var packets = new List<GeneratedFile>();
        var specs = new List<GapSpec>();
        var assigned = GapIdentity.AssignIds(package.ObjectName, gaps);

        // Phase 5.4 (G5): a ScriptTask/ScriptComponentColumn seam gap and its own companion
        // TestOracle gap (ScriptTaskEmitter.cs/TransformEmitter.cs both add them as a pair,
        // SAME Location, different GapId prefix) are merged into ONE file with two answer
        // sections instead of two near-duplicate ones -- both repeat the identical script
        // source and SSIS-semantics boilerplate today, which is most of the ~67% cross-packet
        // duplication this phase exists to cut. Built as a lookup up front (not inline in the
        // loop below) since a companion can be assigned its id before OR after its seam,
        // depending on gap list order.
        var testOracleCompanionByLocation = assigned
            .Where(p => p.Gap.Kind == GapKind.TestOracle)
            .ToDictionary(p => p.Gap.Location, p => p, StringComparer.Ordinal);
        var mergedIntoCompanion = new HashSet<string>(StringComparer.Ordinal);

        // Phase 5.5 (P4/G3): several LocalFileSourceData gaps often share the identical
        // ExpectedFileName -- the same CSV/Excel/fixed-width source read by more than one
        // destination/flow -- so their evidence (the connection manager's own schema) is
        // identical too. Grouped up front the same way as the seam+companion lookup above.
        var localDataGroupsByFileName = assigned
            .Where(p => p.Gap.Kind == GapKind.LocalFileSourceData)
            .GroupBy(p => LocalFileSourceDataExpectedFileName(package, p.Gap))
            .Where(g => g.Key is not null && g.Count() > 1)
            .ToDictionary(g => g.Key!, g => g.ToList());
        var mergedIntoLocalDataGroup = new HashSet<string>(StringComparer.Ordinal);

        foreach (var (gapId, gap) in assigned)
        {
            if (gap.Kind == GapKind.TestOracle && mergedIntoCompanion.Contains(gapId))
                continue; // Already folded into its seam's own packet below.
            if (gap.Kind == GapKind.LocalFileSourceData && mergedIntoLocalDataGroup.Contains(gapId))
                continue; // Already folded into its own file-name group's packet below.

            var tier = GapIdentity.TierOf(gap);
            if (!GapIdentity.HasWorkPacket(gap))
            {
                specs.Add(NewSpec(gapId, package, gap, tier, null, null));
                continue;
            }

            if (gap.Kind is GapKind.ScriptTask or GapKind.ScriptComponentColumn or GapKind.ComponentPort
                && testOracleCompanionByLocation.TryGetValue(gap.Location, out var companion))
            {
                var (testGapId, testGap) = companion;
                var seamEvidence = BuildEvidence(package, gap);
                var testEvidence = BuildEvidence(package, testGap);
                var fileName = GapIdentity.ToFileName(gapId) + ".md";
                packets.Add(new GeneratedFile(fileName,
                    BuildMergedPacket(package, gapId, gap, tier, seamEvidence, testGapId, testGap, GapIdentity.Sha256(testEvidence), generatedFiles)));
                specs.Add(NewSpec(gapId, package, gap, tier, fileName, GapIdentity.Sha256(seamEvidence)));
                specs.Add(NewSpec(testGapId, package, testGap, GapIdentity.TierOf(testGap), fileName, GapIdentity.Sha256(testEvidence)));
                mergedIntoCompanion.Add(testGapId);
                continue;
            }

            if (gap.Kind == GapKind.LocalFileSourceData
                && LocalFileSourceDataExpectedFileName(package, gap) is { } expectedFileName
                && localDataGroupsByFileName.TryGetValue(expectedFileName, out var group)
                && group[0].GapId == gapId) // build the group's ONE packet from its first member only
            {
                var canonicalEvidence = BuildEvidence(package, gap);
                var fileName = GapIdentity.ToFileName(gapId) + ".md";
                packets.Add(new GeneratedFile(fileName, BuildMergedLocalDataPacket(package, group, canonicalEvidence, generatedFiles)));
                foreach (var (memberGapId, memberGap) in group)
                {
                    var memberEvidence = memberGapId == gapId ? canonicalEvidence : BuildEvidence(package, memberGap);
                    specs.Add(NewSpec(memberGapId, package, memberGap, GapTier.MissingDatum, fileName, GapIdentity.Sha256(memberEvidence)));
                    mergedIntoLocalDataGroup.Add(memberGapId);
                }
                continue;
            }

            var evidence = BuildEvidence(package, gap);
            var plainFileName = GapIdentity.ToFileName(gapId) + ".md";
            packets.Add(new GeneratedFile(plainFileName, BuildPacket(package, gapId, gap, tier, evidence, generatedFiles)));
            specs.Add(NewSpec(gapId, package, gap, tier, plainFileName, GapIdentity.Sha256(evidence)));
        }

        return new AiPacketResult(packets, specs);
    }

    /// <summary>
    /// Phase 5.5 (P4/G3): one packet for every <see cref="GapKind.LocalFileSourceData"/> gap that
    /// shares the same <see cref="GapSpec.ExpectedFileName"/> -- the same file read by more than
    /// one destination/flow has identical schema evidence, so N near-duplicate files was pure
    /// waste. Every member's own Reason is still listed (each names its own reader), but the
    /// schema evidence -- the connection manager's own columns/format -- is shown once.
    /// </summary>
    private static string BuildMergedLocalDataPacket(PackageSpec package, List<(string GapId, GenerationGap Gap)> members, string evidence, IReadOnlyList<GeneratedFile> generatedFiles)
    {
        var (canonicalGapId, canonicalGap) = members[0];
        var sb = new StringBuilder();
        sb.Append($"# Work packet: {string.Join(" + ", members.Select(m => $"`{m.GapId}`"))}\n\n");
        sb.Append($"_Merged: these {members.Count} gaps all read the SAME file -- their schema evidence\n");
        sb.Append("(the connection manager's own columns/format) is identical, so it is shown once._\n\n");
        sb.Append($"- **Package:** `{package.ObjectName}`\n");
        sb.Append($"- **Read by:** {string.Join(", ", members.Select(m => $"`{m.Gap.Location}`"))}\n");
        sb.Append($"- **Tier:** {TierDescription(GapTier.MissingDatum, GapKind.LocalFileSourceData)}\n\n");
        sb.Append("## Why `ssisx generate` stopped here\n\n");
        foreach (var (_, memberGap) in members)
        {
            sb.Append($"- **{memberGap.Location}:** ");
            sb.Append(memberGap.Reason);
            sb.Append('\n');
        }
        sb.Append("\n## What you need to produce\n\n");
        sb.Append(Contract(package, canonicalGap, generatedFiles, canonicalGapId, GapIdentity.Sha256(evidence)));
        sb.Append("\n## Evidence from the package\n\n");
        sb.Append(evidence);
        sb.Append('\n');
        sb.Append(ResponseFormat(canonicalGap));
        return sb.ToString();
    }

    private static GapSpec NewSpec(string gapId, PackageSpec package, GenerationGap gap, GapTier tier, string? packetPath, string? evidenceHash) =>
        new()
        {
            GapId = gapId,
            Package = package.ObjectName,
            Kind = gap.Kind,
            Tier = tier,
            Location = gap.Location,
            Reason = gap.Reason,
            IsBlocking = gap.IsBlocking,
            PacketPath = packetPath,
            EvidenceSha256 = evidenceHash,
            EvidenceRefId = gap.EvidenceRefId,
            ExpectedFileName = gap.Kind == GapKind.LocalFileSourceData ? LocalFileSourceDataExpectedFileName(package, gap) : null,
            TransformClassName = gap.TransformClassName,
        };

    /// <summary>The real <c>TestData/</c> file name this gap's fill must use -- see
    /// <see cref="GapSpec.ExpectedFileName"/>'s own doc comment for why this is NOT the Tier-A
    /// sample's own name. Mirrors <see cref="LocalFileSourceDataEvidence"/>'s own three-way
    /// resolution (by connection manager RefId for CSV/fixed-width, by component name for Excel/
    /// XML) rather than sharing code with it -- each resolution is a few lines and returns a
    /// differently-shaped result (evidence text vs. a bare file name).</summary>
    private static string? LocalFileSourceDataExpectedFileName(PackageSpec package, GenerationGap gap)
    {
        if (gap.EvidenceRefId is { Length: > 0 } refId)
        {
            var cm = package.ConnectionManagers.FirstOrDefault(c => c.RefId == refId);
            return cm?.Parsed?.FilePath is { Length: > 0 } path ? Path.GetFileName(path) : null;
        }

        var component = PackageTree.AllExecutables(package)
            .Select(e => e.DataFlowTask?.Pipeline)
            .Where(p => p is not null)
            .SelectMany(p => p!.Components)
            .FirstOrDefault(c => c.Name == gap.Location && (c.ExcelSource is not null || c.XmlSource is not null));

        // An XML Source has no connection manager at all (see XmlSourcePayload's own doc
        // comment) -- its own literal XMLData path IS the file name to resolve, no connection
        // manager lookup needed.
        if (component?.XmlSource is { } xml)
            return xml.XmlDataPath is { Length: > 0 } xmlPath ? Path.GetFileName(xmlPath) : null;

        var cmName = component?.ExcelSource?.ConnectionName;
        var excelCm = cmName is null ? null : package.ConnectionManagers.FirstOrDefault(c => c.ObjectName == cmName);
        return excelCm?.Parsed?.FilePath is { Length: > 0 } excelPath ? Path.GetFileName(excelPath) : null;
    }

    private static string BuildPacket(PackageSpec package, string gapId, GenerationGap gap, GapTier tier, string evidence, IReadOnlyList<GeneratedFile> generatedFiles)
    {
        var sb = new StringBuilder();
        sb.Append($"# Work packet: `{gapId}`\n\n");
        sb.Append($"- **Package:** `{package.ObjectName}`\n");
        sb.Append($"- **Location:** `{gap.Location}`\n");
        sb.Append($"- **Tier:** {TierDescription(tier, gap.Kind)}\n");
        if (gap.Kind == GapKind.ComponentPort)
        {
            var (model, reason) = SuggestedModel(package, gap);
            sb.Append($"- **Suggested-Model:** {model} ({reason})\n");
        }
        sb.Append($"- **Evidence SHA-256:** `{GapIdentity.Sha256(evidence)}`\n\n");
        sb.Append("## Why `ssisx generate` stopped here\n\n");
        sb.Append(gap.Reason);
        sb.Append("\n\n## What you need to produce\n\n");
        sb.Append(Contract(package, gap, generatedFiles, gapId, GapIdentity.Sha256(evidence)));
        sb.Append("\n## Evidence from the package\n\n");
        sb.Append(evidence);
        sb.Append('\n');

        // Only a PORTED-EXPRESSION answer needs SSIS semantics rules -- Tier 2 (a Script Task/
        // Component port) always does; a Tier-1 answer is usually a bare fact (Lookup key,
        // secret acknowledgment) with nothing to port at all. TEST-ORACLE is the one Tier-1
        // exception: it IS code, but it exercises the ALREADY-PORTED C# (or an already-generated
        // router), never raw SSIS expression text -- the appendix would describe semantics that
        // don't apply to what it's actually testing.
        //
        // Phase 5.5 (P4/G3): a script whose own declared Language is ALREADY C# has no SSIS
        // expression logic to reproduce at all -- the appendix's own closing sentence already
        // said as much ("these rules apply to SSIS expression logic being reproduced, not to C#
        // that was already C#"), but still printed the whole thing regardless. Omit it entirely
        // for a C# script instead of trusting the reader to notice that one caveat sentence.
        if (tier == GapTier.MissingLogic && !IsCSharpScript(package, gap) && gap.Kind != GapKind.ComponentPort) sb.Append(SsisSemanticsAppendix);

        sb.Append(ResponseFormat(gap));
        return sb.ToString();
    }

    /// <summary>
    /// Phase 5.4 (G5): one file answering BOTH a Script Task/Component seam gap and its own
    /// companion TestOracle gap. The two share nearly all their evidence today (the companion's
    /// own <c>TestOracleEvidence</c> is literally "this is the companion test... the source below
    /// is that SAME script" followed by the identical text <paramref name="seamEvidence"/> already
    /// carries) -- printed once here instead of twice. <paramref name="testEvidenceHash"/> is
    /// still computed from the companion's OWN evidence text (not reused from the seam's), so a
    /// human's fill for the TEST-ORACLE gap still carries the exact hash <c>ApplyFillsCommand</c>
    /// expects, even though that text is never reprinted.
    /// </summary>
    private static string BuildMergedPacket(PackageSpec package, string seamGapId, GenerationGap seamGap, GapTier seamTier, string seamEvidence,
        string testGapId, GenerationGap testGap, string testEvidenceHash, IReadOnlyList<GeneratedFile> generatedFiles)
    {
        var seamKindLabel = seamGap.Kind switch
        {
            GapKind.ScriptTask => "Script Task",
            GapKind.ComponentPort => "unrecognized component",
            _ => "Script Component",
        };
        var seamEvidenceHash = GapIdentity.Sha256(seamEvidence);

        var sb = new StringBuilder();
        sb.Append($"# Work packet: `{seamGapId}` + `{testGapId}`\n\n");
        sb.Append($"_Merged: this one packet answers TWO gaps -- porting the {seamKindLabel}, and writing its\n");
        sb.Append("companion test. They share the identical evidence below (a test for a filled seam exercises\n");
        sb.Append("the PORTED C#, not the original script directly), so it is shown once._\n\n");
        sb.Append($"- **Package:** `{package.ObjectName}`\n");
        sb.Append($"- **Location:** `{seamGap.Location}`\n");
        if (seamGap.Kind == GapKind.ComponentPort)
        {
            var (model, reason) = SuggestedModel(package, seamGap);
            sb.Append($"- **Suggested-Model:** {model} ({reason})\n");
        }
        sb.Append('\n');

        sb.Append("## Why `ssisx generate` stopped here\n\n");
        sb.Append(seamGap.Reason);
        sb.Append("\n\n");
        sb.Append(testGap.Reason);
        sb.Append("\n\n## Evidence from the package\n\n");
        sb.Append(seamEvidence);
        sb.Append('\n');
        // Phase 5.5 (P4/G3): same C#-script omission as BuildPacket -- a seam whose own source
        // is already C# has no SSIS expression logic to reproduce.
        if (!IsCSharpScript(package, seamGap) && seamGap.Kind != GapKind.ComponentPort) sb.Append(SsisSemanticsAppendix);

        sb.Append($"\n## Answer 1 -- port the {seamKindLabel} (`{seamGapId}`, {TierDescription(seamTier, seamGap.Kind)})\n\n");
        sb.Append($"- **Evidence SHA-256 for this answer's own provenance comment:** `{seamEvidenceHash}`\n\n");
        sb.Append(Contract(package, seamGap, generatedFiles, seamGapId, seamEvidenceHash));
        sb.Append(ResponseFormat(seamGap));

        sb.Append($"\n## Answer 2 -- write the companion test (`{testGapId}`, {TierDescription(GapTier.MissingDatum, GapKind.TestOracle)})\n\n");
        if (seamGap.Kind == GapKind.ComponentPort || ResolveTestOracleShape(package, testGap) == TestOracleShape.ComponentPort)
        {
            // Token budget: an unrecognized component has no ported source to point at and no
            // shape-specific guidance to add, so its companion answer is just the specific call,
            // the provenance line, and the pointer to the shared harness reference -- not the
            // generic whole-test-file template and its full response-format block.
            sb.Append(ComponentPortCompanionAnswer(seamGap.TransformClassName, testGapId, testEvidenceHash));
        }
        else
        {
            sb.Append("_Exercises the PORTED C# from Answer 1 once it exists (a real `PackageHarness`/call into the\n");
            sb.Append("seam's own method) -- never the original SSIS script text directly._\n\n");
            sb.Append($"- **Evidence SHA-256 for THIS answer's own provenance comment:** `{testEvidenceHash}`\n\n");
            sb.Append(Contract(package, testGap, generatedFiles, testGapId, testEvidenceHash));
            sb.Append(ResponseFormat(testGap));
        }

        return sb.ToString();
    }

    /// <summary>Phase 4.3 (G4/a): TEST-ORACLE and LOCAL-DATA are BOTH <see cref="GapTier.MissingDatum"/>
    /// (see <see cref="GapIdentity.TierOf"/>) alongside LookupJoinKey/EncryptedConnectionManagerSecret
    /// -- but "Supply one FACT... Do not write code for this" is directly wrong for either: a
    /// TEST-ORACLE answer IS a whole test file, and a LOCAL-DATA answer IS a whole data file, not a
    /// bare fact plugged into an otherwise-generated line. Each gets its own accurate banner instead
    /// of sharing the "one fact" framing that only really describes the other two kinds.</summary>
    private static string TierDescription(GapTier tier, GapKind kind) => (tier, kind) switch
    {
        (GapTier.MissingDatum, GapKind.TestOracle) => "1 -- missing datum (test coverage). Supply a whole test FILE; nothing here generates it for you.",
        (GapTier.MissingDatum, GapKind.LocalFileSourceData) => "1 -- missing datum (sample data). Supply a data FILE matching the schema below; nothing here invents realistic values for you.",
        (GapTier.MissingDatum, _) => "1 -- missing datum. Supply one FACT; the generator writes all the code. Do not write code for this.",
        (GapTier.MissingLogic, GapKind.ComponentPort) => "2 -- missing logic, UNVERIFIED. No source exists; implement only what you actually know.",
        (GapTier.MissingLogic, _) => "2 -- missing logic. The real source IS below; port it. Reviewed by a human, then verified by gate 3.",
        _ => tier.ToString(),
    };

    private static string Contract(PackageSpec package, GenerationGap gap, IReadOnlyList<GeneratedFile> generatedFiles, string gapId, string evidenceHash) => gap.Kind switch
    {
        GapKind.LookupJoinKey => LookupContract,
        GapKind.ScriptTask => BuildScriptSeamContract(gap, generatedFiles, isScriptTask: true, gapId, evidenceHash),
        GapKind.ScriptComponentColumn => BuildScriptSeamContract(gap, generatedFiles, isScriptTask: false, gapId, evidenceHash),
        GapKind.ComponentPort => ComponentPortContract(package, gap, gapId, evidenceHash, ResolveSeamSkeleton(gap, generatedFiles)),
        GapKind.EncryptedConnectionManagerSecret => EncryptedSecretContract,
        GapKind.TestOracle => TestOracleContractFor(package, gap),
        GapKind.LocalFileSourceData => LocalFileSourceDataContract,
        _ => "_(no contract defined for this gap kind)_\n",
    };

    /// <summary>The real <c>using</c> lines, namespace, and class name this seam's OWN generated
    /// file already declares -- extracted so <see cref="BuildScriptSeamContract"/> can quote them
    /// verbatim instead of a `&lt;Package&gt;` placeholder a literal answer can't compile against
    /// (Phase 4.1, P1). The seam's own exact signature is pulled from the gap's OWN reason text
    /// (both <c>ScriptTaskEmitter</c>/<c>TransformEmitter</c> already state it there, backtick-quoted,
    /// word for word) rather than re-derived from the file, so it can never disagree with what the
    /// generated class actually declares.</summary>
    private static SeamSkeleton? ResolveSeamSkeleton(GenerationGap gap, IReadOnlyList<GeneratedFile> generatedFiles)
    {
        var signatureMatch = Regex.Match(gap.Reason, "`(private partial [^`]+)`");
        if (!signatureMatch.Success) return null;

        string? className = gap.Kind switch
        {
            // TransformEmitter's own text: "...second part of '{TransformClassName}' implements it".
            GapKind.ScriptComponentColumn => Regex.Match(gap.Reason, "second part of '([^']+)'") is { Success: true } m ? m.Groups[1].Value : null,
            // ScriptTaskEmitter's own text: "...seam on '{ns}.{className}'." -- the class name is
            // the LAST dotted segment; the namespace is read straight off the file below instead
            // of parsed out of this same string, so the two can never disagree.
            GapKind.ScriptTask => Regex.Match(gap.Reason, "seam on '([^']+)'") is { Success: true } m ? m.Groups[1].Value.Split('.')[^1] : null,
            // A ComponentPort is emitted either as a transform seam ("second part of '{Class}'")
            // or as a source seam ("seam on '{ns}.{Class}'") -- try both.
            GapKind.ComponentPort =>
                Regex.Match(gap.Reason, "second part of '([^']+)'") is { Success: true } m1 ? m1.Groups[1].Value
                : Regex.Match(gap.Reason, "seam on '([^']+)'") is { Success: true } m2 ? m2.Groups[1].Value.Split('.')[^1] : null,
            _ => null,
        };
        if (className is null) return null;

        var file = generatedFiles.FirstOrDefault(f => Path.GetFileNameWithoutExtension(f.RelativePath) == className);
        if (file is null) return null;

        var lines = file.Content.Replace("\r\n", "\n").Split('\n');
        var usings = lines.Where(l => l.TrimStart().StartsWith("using ", StringComparison.Ordinal)).ToList();
        var namespaceMatch = lines.Select(l => Regex.Match(l, @"^\s*namespace\s+([\w.]+)\s*;")).FirstOrDefault(m => m.Success);
        if (namespaceMatch is null) return null;

        return new SeamSkeleton(usings, namespaceMatch.Groups[1].Value, className, signatureMatch.Groups[1].Value);
    }

    private sealed record SeamSkeleton(List<string> Usings, string Namespace, string ClassName, string Signature);

    /// <summary>
    /// Renders a COMPLETE, compilable skeleton -- real <c>using</c> lines, real namespace, real
    /// class name, real seam signature, all copied verbatim from the generated file itself -- with
    /// only the method/class BODY left as a TODO. `ssisx apply-fills` copies a fill file whole
    /// (<c>File.Copy</c>), so a literal answer to the OLD bare-method template could never compile
    /// on its own; this is what actually fixes that (Phase 4.1, P1). Falls back to a generic,
    /// placeholder-bearing template (the pre-4.1 shape) only when the skeleton can't be resolved --
    /// e.g. a caller that built the packet without passing <c>generatedFiles</c> at all.
    /// </summary>
    private static string BuildScriptSeamContract(GenerationGap gap, IReadOnlyList<GeneratedFile> generatedFiles, bool isScriptTask, string gapId, string evidenceHash)
    {
        var skeleton = ResolveSeamSkeleton(gap, generatedFiles);
        if (skeleton is null) return isScriptTask ? ScriptTaskContractFallback : ScriptComponentContractFallback;

        var usings = string.Join("\n", skeleton.Usings);
        // "private partial Task RunScriptAsync(...)" / "private partial FooResult Foo(...)" ->
        // the same declaration with its trailing ";" replaced by a body -- the exact signature the
        // generated class already declares, word for word.
        var bodySignature = skeleton.Signature.TrimEnd();
        // GapId/EvidenceSha256 are filled in HERE, not left as "<from the heading above>" -- this
        // packet already knows both, and a human transcribing them by hand is exactly the kind of
        // avoidable mistake `ssisx apply-fills`' own staleness check exists to catch, not invite.
        //
        // WHERE this comment goes differs between the two branches below, and that is NOT
        // arbitrary: ApplyFillsCommand.ExtractProvenance searches backward from a DIFFERENT
        // declaration line for each kind -- the CLASS line for a Script Task
        // (ScriptTaskFillClassPattern), but the METHOD line for a Script Component
        // (ScriptComponentSeamPattern) -- and it stops at the first non-blank line, matching or
        // not. Put it one line too high for either kind and the fill is silently reported
        // UNATTRIBUTED (still applied, just with no staleness protection) instead of APPLIED.
        var provenanceComment = $"// ssisx-fill: GapId={gapId} Author=<you> Date=<yyyy-mm-dd> EvidenceSha256={evidenceHash}";

        if (isScriptTask)
        {
            return $$"""
                A **second `partial` part** of the class `ssisx generate` already emitted for this
                task, implementing its one unimplemented seam. Do NOT write the `ILoadTask` implementation,
                the `Name` property, or the `StepResult` -- all of that is generated already. The skeleton
                below is the COMPLETE file to respond with (same `using`s, same namespace, same class name
                the generated class itself declares) -- only the body of `{{bodySignature}}` is yours to write:

                ```csharp
                {{usings}}

                namespace {{skeleton.Namespace}};

                {{provenanceComment}}
                public sealed partial class {{skeleton.ClassName}}
                {
                    // Fields are allowed here -- this is a class part, not a bare method body. A compiled
                    // Regex, a constant, a helper method: all fine.

                    {{bodySignature}}
                    {
                        // ported logic here
                    }
                }
                ```

                {{ScriptTaskDtsMappingRecap}}

                """;
        }

        var returnTypeMatch = Regex.Match(bodySignature, @"private partial (\S+) \S+\(");
        var returnType = returnTypeMatch.Success ? returnTypeMatch.Groups[1].Value : "the result type";
        var columnsMatch = Regex.Match(gap.Reason, @"column\(s\) \(([^)]+)\)");
        var columnHint = columnsMatch.Success ? columnsMatch.Groups[1].Value : "one per produced column";

        return $$"""
            The body of ONE method computing EVERY column this Script Component produces, together, for
            a single row -- not one method per column. The skeleton below is the COMPLETE file to respond
            with (same `using`s, same namespace, same class name the generated class itself declares) --
            only the body of `{{bodySignature}}` is yours to write:

            ```csharp
            {{usings}}

            namespace {{skeleton.Namespace}};

            public sealed partial class {{skeleton.ClassName}}
            {
                // Fields are allowed here -- this is a class part, not a bare method body.

                {{provenanceComment}}
                {{bodySignature}}
                {
                    // TODO: return new {{returnType}}(...) -- one named argument per column: {{columnHint}}
                }
            }
            ```

            `{{returnType}}` is already declared in the generated file, in this SAME namespace --
            do not redeclare it. Leaving the `return` out (as shown) is deliberate: `{{returnType}}` is
            a `record struct`, which -- unlike a record CLASS -- always has an implicit PARAMETERLESS
            constructor too, so `return new {{returnType}}();` would compile silently with every column
            zeroed out rather than failing loudly until you actually supply real values.

            The Script Component's full source is below -- port the WHOLE component, computing all of its
            columns from the one method (they came from one script; there is exactly one work packet for
            it, not one per column).

            This method is itself called once PER ROW -- it is exactly where `Input0_ProcessInputRow` ran
            in the original. So if the original script called `DateTime.Now`/`DateTime.UtcNow` inside that
            per-row callback, calling `DateTime.UtcNow` directly inside THIS method is the faithful port:
            it still evaluates fresh per row, only switching local time to UTC (call that timezone change
            out; do not assume it is inconsequential). Reach for `ctx.LoadedAtUtc` instead only when the
            original value was clearly meant to be ONE shared instant for the whole load -- e.g. it
            reproduces an SSIS built-in expression like `GETUTCDATE()`, which this tool's own expression
            translator already makes deterministic per load elsewhere, by design. Using `ctx.LoadedAtUtc`
            as a substitute for a per-row `DateTime.Now` changes the actual VALUES stored on every row, not
            just an implementation detail -- if you choose it anyway, say so explicitly, don't substitute
            silently.

            """;
    }

    private const string ScriptTaskContractFallback = ScriptTaskContract;
    private const string ScriptComponentContractFallback = ScriptComponentContract;

    private const string LookupContract = """
        The join key this Lookup uses. SSIS normally records it on the joining input column (a
        `JoinToReferenceColumn` property) and this tool reads it automatically -- you are seeing this
        packet because THIS Lookup carries no such property, which happens when a package was built
        programmatically rather than in SSDT. So it has to be supplied, and it will not be guessed: a
        wrong key compiles, runs, and silently produces wrong joined data on every row. Identify:

        1. the INPUT column the Lookup joins on (see the Lookup's own input columns below -- SSIS only
           keeps a column on a Lookup's input if the component actually references it, so this list is
           normally very short), and
        2. the column in the REFERENCE query's own result set it matches against.

        State a confidence and the reasoning. **A human confirms this before it is used** -- you are
        proposing, not deciding.

        """;

    private const string ScriptTaskContract = """
        A **second `partial` part** of the class `ssisx generate` already emitted for this
        task, implementing its one unimplemented seam. Do NOT write the `ILoadTask` implementation,
        the `Name` property, or the `StepResult` -- all of that is generated already. Write only this:

        ```csharp
        using Etl.Core.Abstractions;

        namespace <Package>.ScriptTasks;

        // ssisx-fill: GapId=<this gap's id> Author=<you> Date=<yyyy-mm-dd> EvidenceSha256=<from the heading above>
        public sealed partial class <TaskName>ScriptTask
        {
            // Fields are allowed here -- this is a class part, not a bare method body. A compiled
            // Regex, a constant, a helper method: all fine.

            private partial async Task RunScriptAsync(ScriptTaskContext ctx, CancellationToken ct)
            {
                // ported logic here
            }
        }
        ```

        The exact namespace and class name are in the gap's own reason text; use them verbatim or the
        part will not bind. `async` is optional -- return `Task.CompletedTask` if nothing awaits.
        Add your own `using` lines: the generated part's usings do not carry over to yours, so
        resolving anything from `ctx.Services` needs `using Microsoft.Extensions.DependencyInjection;`.

        """ + ScriptTaskDtsMappingRecap;

    /// <summary>
    /// Independent-review fix plan, packet-corpus-size round: the full `Dts.*` mapping table used
    /// to be embedded verbatim in every Script Task work packet in a run -- identical bytes
    /// repeated once per gap. The FULL table (this constant) is now written once, into
    /// <c>gaps/TESTING-API.md</c> (see <c>GenerateCommand.BuildTestingApiReference</c>); each
    /// packet embeds only <see cref="ScriptTaskDtsMappingRecap"/>, a condensed one-paragraph
    /// stand-in plus a pointer. <c>public</c> so <c>Ssis.Extract.Cli</c> can reference it directly.
    /// </summary>
    public const string ScriptTaskDtsMappingTable = """
        What a Script Task's original `Dts.*` calls map to, all reachable from `ctx`:

        | SSIS | here |
        |---|---|
        | `Dts.Connections[...].AcquireConnection` for SQL | `ctx.Uow` -- the package's one shared connection/transaction (`ExecuteSqlAsync`) |
        | `Dts.Variables["System::PackageName"]` | `ctx.Load.PackageName` (also `RunId`, `StartedAtUtc`) |
        | `Dts.Variables["User::Whatever"]` | `ctx.Variables.Get<T>(name)` / `.Set(name, value)`, shared with every other ported Script Task in this package |
        | `Dts.Connections[...].ConnectionString`, or any other configured value | resolve it from `ctx.Services` (e.g. `IOptions<FileSourceOptions>`) -- add `using Microsoft.Extensions.DependencyInjection;` for `GetRequiredService` |
        | `Dts.Events.FireError` + `Dts.TaskResult = Failure` | `throw` -- this is this rewrite's OWN documented equivalent of a Script Task `Failure` result, not merely "seemed reasonable": an unhandled exception from `RunAsync` triggers the same rollback + `FailureHandlers` path a `Value=Failure` precedence constraint or `OnError` handler would, and fails the whole run the same way SSIS's own task-failure semantics do. Treat this as settled unless the packet says otherwise. |
        | `Dts.Events.FireInformation` | an `ILogger` resolved from `ctx.Services` |
        | `DateTime.Now` / `DateTime.UtcNow` | `DateTime.UtcNow` directly -- there is no per-call "now" on `ctx` (`ctx.Load.StartedAtUtc` is fixed at the whole RUN's start, not this task's own execution moment, and would silently collapse a real elapsed-time computation to ~0). Call out the local-to-UTC timezone change; do not assume it is inconsequential. |

        Note the transaction difference and do not try to work around it: this task's SQL joins the
        package's single all-or-nothing transaction, whereas SSIS auto-committed per task.
        """;

    /// <summary>The condensed, per-packet stand-in for <see cref="ScriptTaskDtsMappingTable"/> --
    /// keeps the three highest-value mappings (SQL, failure, time) inline so a packet read in
    /// isolation is still actionable, and points at the full table for everything else.</summary>
    private const string ScriptTaskDtsMappingRecap = """
        See `gaps/TESTING-API.md` for the full `Dts.*` mapping table (identical for every Script
        Task in this run). In short: `Dts.Connections[...].AcquireConnection` for SQL -> `ctx.Uow`;
        `Dts.Variables[...]` -> `ctx.Variables.Get<T>(name)`/`.Set(name, value)`;
        `Dts.Events.FireError` + `Dts.TaskResult = Failure` -> `throw` (this rewrite's documented
        equivalent -- it triggers the same rollback + `FailureHandlers` path a real `Failure`
        constraint/`OnError` handler would); `Dts.Events.FireInformation` -> an `ILogger` from
        `ctx.Services`; `DateTime.Now`/`DateTime.UtcNow` -> `DateTime.UtcNow` directly (call out the
        local-to-UTC change; `ctx.Load.StartedAtUtc` is the RUN's start, not this call's moment).
        This task's SQL joins the package's one shared transaction -- SSIS auto-committed per task.

        **If the task's real logic cannot be reproduced against these abstractions**, say so
        explicitly instead of inventing a substitute. That answer is more useful than a plausible one.
        """;

    private const string ScriptComponentContract = """
        The body of ONE method computing EVERY column this Script Component produces, together, for
        a single row -- not one method per column. It will be spliced into the generated transform as
        a `partial` method returning the combined record `ssisx generate` already declared, so
        it must be a pure function of the row:

        ```csharp
        // ssisx-fill: GapId=<this gap's id> Author=<you> Date=<yyyy-mm-dd> EvidenceSha256=<from the heading above>
        private partial <Component>Result <Component>(<RowType> row, in RowContext ctx)
        {
            // fields/helpers are allowed here -- this is a class part, not a bare method body.
            return new(<Column1>: ..., <Column2>: ..., ...);
        }
        ```

        `<Component>`/`<Component>Result` and the exact record shape (one property per produced
        column, with its own C# type) are both already generated -- read them off the seam declaration
        this gap's own reason text points at, or the "Columns this component produces" table below.
        `<RowType>` is the generated row type, whose properties are the "Input columns available on
        `row`" table. Getting every property's type right matters -- the rest of the method signature
        is filled in for you when the fill is applied.

        The Script Component's full source is below -- port the WHOLE component, computing all of its
        columns from the one method (they came from one script; there is exactly one work packet for
        it, not one per column).

        This method is itself called once PER ROW -- it is exactly where `Input0_ProcessInputRow` ran
        in the original. So if the original script called `DateTime.Now`/`DateTime.UtcNow` inside that
        per-row callback, calling `DateTime.UtcNow` directly inside THIS method is the faithful port:
        it still evaluates fresh per row, only switching local time to UTC (call that timezone change
        out; do not assume it is inconsequential). Reach for `ctx.LoadedAtUtc` instead only when the
        original value was clearly meant to be ONE shared instant for the whole load -- e.g. it
        reproduces an SSIS built-in expression like `GETUTCDATE()`, which this tool's own expression
        translator already makes deterministic per load elsewhere, by design. Using `ctx.LoadedAtUtc`
        as a substitute for a per-row `DateTime.Now` changes the actual VALUES stored on every row, not
        just an implementation detail -- if you choose it anyway, say so explicitly, don't substitute
        silently.

        """;

    /// <summary>
    /// The ONE pinned reference block for writing a generated test, defined once here and reused
    /// VERBATIM by <c>Tools/.github/prompts/ssisx-test.prompt.md</c> and
    /// <c>Tools/COPILOT_TESTING_GUIDE.md</c> -- so neither can silently drift out of agreement with
    /// what <see cref="TestDoublesEmitter"/> actually emits. Covers exactly what a TEST-ORACLE
    /// packet's own reader needs and nothing else: this is not a general testing tutorial.
    ///
    /// <para><b>Independent-review fix plan, packet-corpus-size round:</b> this used to be embedded
    /// VERBATIM inside every TEST-ORACLE answer (<see cref="TestOracleContractFor"/>) -- identical
    /// bytes repeated once per Script Task/Component/router/Aggregate/ForEach-loop gap in a run, the
    /// single largest contributor to cross-packet duplication (measured: ~2.4K chars x 6 occurrences
    /// = ~14.8K of RBC's 79.7K-char corpus). <c>GenerateCommand</c> now writes this SAME constant
    /// ONCE per run, unconditionally, to <c>&lt;out&gt;/gaps/TESTING-API.md</c> (same
    /// written-every-time-regardless pattern as <c>secrets-checklist.md</c>, Phase 5.3) --
    /// <see cref="TestOracleContractFor"/> embeds only a short recap plus a pointer to that file.
    /// Promoted from <c>internal</c> to <c>public</c> so <c>Ssis.Extract.Cli</c> can reference it
    /// directly instead of a second, driftable copy.</para>
    /// </summary>
    public const string PinnedTestingApiBlock = """
        **Known-good testing API -- do not read `TestDoubles/` to confirm any of this:**

        - `using var harness = new PackageHarness();` -- one per test, disposed at the end (a `using`
          statement is enough). `harness.Package()` returns a fresh instance of the generated package
          class, wired to fakes (no database, no real file server, no real Script Task connections).
          Pass `new PackageHarness(useSampleDataForFileSources: true)` instead for a happy-path
          `RunAsync` test on a CSV/fixed-width-sourced package -- it points those sources at the
          already-generated Tier-A `SampleData/` files rather than `TestData/`, which needs no real
          data supplied at all.
        - `harness.NewUnitOfWork()` -- a standalone `FakeUnitOfWork` for calling one method directly
          (`await package.SomeMethod(uow, CancellationToken.None)`), without going through `RunAsync`.
          Its public surface: `BeginCalled`/`CommitCalled`/`RollbackCalled` (bool), `ExecutedSql`
          (`List<string>`), `ExecutedParameterizedSql` (`List<ParameterizedSqlCall>`),
          `ExecutedSqlWithoutTransaction` (`List<string>`), `BulkInserts` (`List<BulkInsertCall>`,
          each with `DestinationTable`/`ColumnMappings`/`RowsWritten`, plus `Rows` (the written row values) and
          `ColumnNames`). `package.SetLoadContextForTests(new LoadContext(...))` lets a test call a
          step method such as `DFT_X(uow, ct)` directly. Set `ThrowOnGetBindToken`
          (an `Exception?`) before the call to make the very next `GetBindTokenAsync` throw it,
          or `ThrowOnSqlWithoutTransactionContaining` (a `string?` substring match) to make the
          next `ExecuteSqlWithoutTransactionAsync` whose SQL contains it throw instead.
        - `harness.NewRealUnitOfWorkAsync()` -- a REAL `UnitOfWork` against an actual SQL Server
          (the connection string comes from this file's own `_databaseOptions` field, unreachable
          by default -- edit that one line for a local run). Only for an `[Trait("Category",
          "Integration")]` test; never call it from an always-green test.
        - `harness.CreatedUnitsOfWork` -- every `FakeUnitOfWork` actually resolved via DI so far (one
          per scope), for asserting on a run made through `RunAsync` itself rather than a direct call.
        - `harness.Notifier.Result` -- the captured `PackageResult` after a `RunAsync` call.
        - `harness.SinkFilePath(key)` / `FileSystemTaskPath(key)` / `ForEachLoopFolder(key)` -- the
          real, resolved path a Flat File Destination / File System Task / ForEach Loop method keyed
          by `key` reads from or writes to, matching `FileSourceOptions` exactly.
        - A test needing something the harness fakes for free CANNOT provide (a real database, a
          real `.xlsx` file, a real secondary-connection server) gets
          `[Trait("Category", "Integration")]` -- the always-green baseline is
          `dotnet test --filter Category!=Integration`, so this tag is required, not optional, on
          such a test.
        - **Get every method's exact signature from `<Package>/README.md`'s own component table,
          never by reading `<Package>.cs` top to bottom.** It is generated fresh every run
          specifically so an assistant never has to.
        """;

    /// <summary>The per-packet stand-in for <see cref="PinnedTestingApiBlock"/> -- same facts,
    /// condensed, pointing at the one full copy this run wrote to <c>gaps/TESTING-API.md</c>
    /// (identical for every package in the run, so reading it twice is pure waste; see that
    /// file's own header). Keeps the two highest-value facts inline (the harness constructor
    /// shape, and that anything needing a real dependency must carry the Integration trait) so a
    /// packet read in isolation is still actionable without the sibling file.</summary>
    private const string TestingApiRecap = """
        **Known-good testing API (full reference: `gaps/TESTING-API.md`, written once per run,
        identical for every package in it) -- do not read `TestDoubles/` to confirm this:**

        `new PackageHarness()` gives you `.Package()` (a package instance wired to fakes -- no
        database, file server, or Script Task connections) and `.NewUnitOfWork()` (a standalone
        `FakeUnitOfWork` for calling one method directly). Pass
        `new PackageHarness(useSampleDataForFileSources: true)` for a happy-path `RunAsync` test
        on a CSV/fixed-width-sourced package. Anything needing a real dependency this harness
        cannot fake for free (a real database, `.xlsx` file, or secondary-connection server)
        needs `[Trait("Category", "Integration")]` -- `dotnet test --filter Category!=Integration`
        is the always-green baseline, so this tag is required, not optional, on such a test. See
        `gaps/TESTING-API.md` for the fake's full member list (fault injection, bulk-insert/SQL
        capture, file-path helpers) -- and get every method's exact signature from
        `<Package>/README.md`'s own component table, never by reading `<Package>.cs` top to
        bottom.
        """;

    /// <summary>ComponentPort: the contract above already carries the whole response format, so
    /// nothing is repeated here (token budget).</summary>
    private static string ComponentPortContract(PackageSpec package, GenerationGap gap, string gapId, string evidenceHash, SeamSkeleton? skeleton)
    {
        var classId = FindComponent(package, gap.EvidenceRefId)?.Component.ComponentClassId ?? "(unknown)";
        // The generated part's usings do NOT carry over to a second part of a partial class, and
        // a Haiku pilot omitted them (CS0246). Quote them, the namespace and the exact signature.
        var skel = skeleton is null ? "" :
            "Skeleton (copy these usings; they do not carry over from the generated part):\n```csharp\n" +
            string.Join("\n", skeleton.Usings.Select(u => u.Trim())) +
            $"\nnamespace {skeleton.Namespace};\npublic sealed partial class {skeleton.ClassName}\n{{\n    {skeleton.Signature} {{ ... }}\n}}\n```\n";
        return skel +
            $"No source exists for this component: you only have its class id (`{classId}`), properties and output columns above.\n" +
            "1. If you do NOT actually know this component's behaviour, reply with ONE line saying so and write nothing.\n" +
            "2. Otherwise implement the `private partial` seam named in the reason above, as a second part of the generated class, yielding rows of the type shown.\n" +
            $"3. First line of your file must be: `// ssisx-fill: GapId={gapId} Author=<you> Date=<yyyy-mm-dd> EvidenceSha256={evidenceHash} Basis=<documented|vendor-doc|inferred>`\n" +
            "4. Add a `// Assumptions:` comment block listing every assumption. Never invent behaviour. This fill is recorded as UNVERIFIED.\n" +
            "5. Reply with the C# file only, no prose.\n";
    }

    /// <summary>ComponentPort only: the companion TEST-ORACLE answer inside a merged packet, kept
    /// deliberately short (token budget). Names the seam's own generated class so the test calls it
    /// correctly, and carries the provenance line the fill must start with.</summary>
    private static string ComponentPortCompanionAnswer(string? seamClassName, string testGapId, string testEvidenceHash)
    {
        var cls = seamClassName ?? "(the seam's generated class)";
        return
            $"Write a whole xUnit test FILE (copied to `<Package>.Tests/Fills/` by `ssisx apply-fills`) that calls the seam through `new {cls}(variables)` " +
            "and asserts only values you can justify from the columns above. If you cannot, say so instead of guessing. " +
            "Harness API: `gaps/TESTING-API.md`.\n\n" +
            $"- **Evidence SHA-256 for THIS answer's own provenance comment:** `{testEvidenceHash}`\n\n" +
            $"First line of the file must be: `// ssisx-fill: GapId={testGapId} Author=<you> Date=<yyyy-mm-dd> EvidenceSha256={testEvidenceHash}`\n" +
            "Reply with the C# file only, no prose.\n";
    }

    /// <summary>ComponentPort only: a cheap model hint for the packet header. A stock Microsoft
    /// component with few output columns is mechanical enough for a small model; anything
    /// third-party or wide gets the stronger one.</summary>
    private static (string Model, string Reason) SuggestedModel(PackageSpec package, GenerationGap gap)
    {
        var component = FindComponent(package, gap.EvidenceRefId)?.Component;
        var classId = component?.ComponentClassId ?? "";
        var columnCount = component?.Outputs.FirstOrDefault(o => o.IsErrorOut != true)?.Columns.Count() ?? 0;
        if (classId.StartsWith("Microsoft.", StringComparison.Ordinal) && columnCount <= 12)
            return ("haiku", "stock Microsoft component, <=12 columns");
        if (columnCount > 12)
            return ("sonnet", "more than 12 columns");
        return ("sonnet", "third-party or unknown component");
    }

    private static string ResponseFormat(GenerationGap gap) => gap.Kind switch
    {
        GapKind.ComponentPort => "",
        GapKind.LookupJoinKey => LookupResponseFormat,
        GapKind.EncryptedConnectionManagerSecret => EncryptedSecretResponseFormat,
        GapKind.TestOracle => TestOracleResponseFormat,
        GapKind.LocalFileSourceData => LocalFileSourceDataResponseFormat,
        _ => CodeResponseFormat,
    };

    private const string LookupResponseFormat = """

        ## Respond with

        A JSON object exactly in this shape, and nothing else:

        ```json
        {
          "inputColumn": "...",
          "referenceColumn": "...",
          "confidence": "High | Medium | Low",
          "rationale": "one or two sentences",
          "evidenceSha256": "<the Evidence SHA-256 from the heading above, copied verbatim>"
        }
        ```

        A human copies this into `fills/<Package>.decisions.json` keyed by this gap's id, adding
        `confirmedBy`/`confirmedOn` themselves -- **that confirmation, not your confidence, is what
        makes it used.** `evidenceSha256` is what lets a LATER run tell a decision made against this
        package apart from one made against a version of it that has since changed; include it even
        though it feels redundant with the heading above.
        """;

    private const string EncryptedSecretContract = """
        Nothing to propose or write. There is no fact in this package an AI (or a human reading the
        .dtsx) can recover here -- the value is DPAPI-encrypted and only ever decryptable by the
        original author's own Windows account. What actually closes this:

        1. Obtain the real credential from wherever it lives outside this package (a password vault,
           the DBA, the target server's own connection-manager configuration, an existing deployment's
           SSISDB environment variable, etc.) -- NOT by attempting to decrypt the ciphertext in the
           .dtsx, which is not possible outside the original machine/account.
        2. Set it via User Secrets in the generated package's own project directory, e.g.:
           `dotnet user-secrets set "TargetDatabase:Password" "<the real password>"`
           (or `SecondaryConnections:<connection manager name>:Password` -- see the gap's own reason
           text and the generated appsettings.json for which key applies).
        3. Record an acknowledgment -- NEVER the value itself -- in this package's
           `fills/<Package>.decisions.json`, keyed by this gap's own id, with `ConfirmedBy` set and
           `EvidenceSha256` copied from the heading above. This only silences the report; it changes
           nothing about what gets generated. `EvidenceSha256` is what lets a later run detect that
           the connection manager changed underneath this acknowledgment and ask for a fresh one.

        Do not put the real secret anywhere in a chat response, a work packet answer, or
        `decisions.json`. This packet exists to make the requirement visible, not to collect the value.

        """;

    /// <summary>Phase 5.5 (P4/G3): emits only the ONE bullet actually applicable to this gap,
    /// not all five -- <see cref="ResolveTestOracleShape"/> mirrors <see cref="TestOracleEvidence"/>'s
    /// own dispatch order exactly, so the shape named here always matches the evidence printed
    /// below it in the same packet.</summary>
    private static string TestOracleContractFor(PackageSpec package, GenerationGap gap)
    {
        var sb = new StringBuilder();
        sb.Append("""
            A whole, self-contained xUnit test FILE -- not a seam spliced into existing generated code
            (there is nothing to splice into here; unlike a Script Task/Component gap, this one has no
            `partial` method waiting for you). It will be copied verbatim into
            `<Package>.Tests/Fills/` by `ssisx apply-fills`, alongside the generated starter tests.

            """);
        sb.Append(TestingApiRecap);
        sb.Append("\n\n");
        sb.Append(ResolveTestOracleShape(package, gap) switch
        {
            TestOracleShape.ConditionalSplit => """
                This is a Conditional Split case this pilot's own oracle-based evaluator could not resolve to a
                boolean for a representative row (see the reason above). Construct your OWN representative
                row (you are not limited to the pilot's single hard-coded row) and assert
                `new <RouterClass>().SelectBranch(row, ctx)` lands in the branch you expect, with a comment
                explaining WHY that branch is correct for that input.
                """,
            TestOracleShape.ScriptTask => """
                This is a Script Task seam, once it is filled. Call the generated task directly through a
                `PackageHarness`-backed `IUnitOfWork` and assert its real, observable effect (a row it wrote
                via `uow.ExecutedSql`, a variable it set via `ctx.Variables` if you construct the context
                yourself, etc.) -- not merely that it does not throw.
                """,
            TestOracleShape.ScriptComponent => """
                This is a Script Component seam, once it is filled. The seam is `private`, so it is never
                directly callable from a separate `.Tests` project -- construct a representative row and
                call `new <TransformClass>().Map(row, ctx)` instead, then assert the exact expected value(s)
                on the returned entity for however many of the component's own columns you can verify --
                state your reasoning for what "correct" means for each, since nothing here computes it for
                you the way `TransformTestEmitter`'s own oracle-verified assertions do.
                """,
            TestOracleShape.ComponentPort => """
                This is the companion test for an unrecognized source component's ported seam, once it is
                filled. Call the seam through the generated partial class and assert the rows it yields
                (state what you know the component produces; do not invent expected values).
                """,
            TestOracleShape.Aggregate => """
                This is an Aggregate GroupBy/count source, whose own starter test could not be generated
                because its GroupBy key resolves through a Lookup cache rather than a plain row property.
                Construct a real `AggregateRowSource<TSourceRow,TKey,TRow>` directly (the same class
                production code uses), feeding it a small in-memory fake `IRowSource<TSourceRow>` and a
                key-selector function using a plain dictionary as a stand-in for the Lookup cache (no real
                database needed) -- then assert the grouped/counted output rows.
                """,
            TestOracleShape.ForEachDataFlowLoop => """
                This is a ForEach-Loop-over-a-Data-Flow-Task's own loop body, whose per-iteration source has no
                static Tier-A sample file to point a test at (its path is computed fresh each iteration, not
                a fixed location). Write two small temp files into `harness.ForEachLoopFolder(key)` (the
                evidence below names the real folder/file-spec/destination the real package uses) and assert
                the destination sink receives rows from both.
                """,
            _ => """
                The evidence below should make clear what this gap is actually testing -- if it genuinely
                doesn't, report this (it is likely a bug in AiPacketEmitter). Otherwise: construct a
                representative input, call the relevant generated method/type directly, and assert its
                real, observable behaviour.
                """,
        });
        sb.Append("""


            **If you cannot determine a correct expected value with confidence, say so instead of
            guessing one** -- a test asserting a wrong value is worse than no test at all, since it looks
            like proof of something that was never actually checked.

            """);
        return sb.ToString();
    }

    /// <summary>Which of <see cref="TestOracleEvidence"/>'s five shapes a TEST-ORACLE gap is --
    /// factored out of that method so <see cref="TestOracleContractFor"/> can name the ONE
    /// applicable bullet instead of listing all five. Must stay in the exact same dispatch order
    /// as <see cref="TestOracleEvidence"/> or the contract and the evidence could name different
    /// shapes for the same gap.</summary>
    private enum TestOracleShape { ScriptTask, ScriptComponent, ComponentPort, ConditionalSplit, ForEachDataFlowLoop, Aggregate, Unknown }

    /// <summary>An UNRECOGNIZED source component ported via a ComponentPort seam (see
    /// <see cref="SourceInfo.IsPortableUnknownSource"/>) -- no ScriptComponent payload at all.</summary>
    private static bool IsComponentPort(PipelineComponentSpec component) =>
        component.ScriptComponent is null && SourceInfo.IsPortableUnknownSource(component);

    private static TestOracleShape ResolveTestOracleShape(PackageSpec package, GenerationGap gap)
    {
        if (gap.Location.EndsWith(".ScriptTask", StringComparison.Ordinal)
            && FindExecutable(package, gap.EvidenceRefId) is { ScriptTask: not null })
        {
            return TestOracleShape.ScriptTask;
        }

        var found = FindComponent(package, gap.EvidenceRefId);
        if (found?.Component.ScriptComponent is not null) return TestOracleShape.ScriptComponent;
        if (found?.Component.ConditionalSplit is not null) return TestOracleShape.ConditionalSplit;
        if (FindForEachDataFlowLoop(package, gap.EvidenceRefId) is not null) return TestOracleShape.ForEachDataFlowLoop;
        if (found?.Component.Aggregate is not null) return TestOracleShape.Aggregate;
        if (found is { } portFound && IsComponentPort(portFound.Component)) return TestOracleShape.ComponentPort;
        return TestOracleShape.Unknown;
    }

    /// <summary>Phase 5.5 (P4/G3): whether a ScriptTask/ScriptComponentColumn gap's own real
    /// source is ALREADY C# -- gates <see cref="SsisSemanticsAppendix"/>, which describes SSIS
    /// EXPRESSION semantics (e.g. Derived Column translation) that simply don't apply when the
    /// thing being ported is already .NET code, not raw SSIS expression text.</summary>
    private static bool IsCSharpScript(PackageSpec package, GenerationGap gap) => gap.Kind switch
    {
        GapKind.ScriptTask => FindExecutable(package, gap.EvidenceRefId)?.ScriptTask?.Language
            is { } taskLang && taskLang.Equals("CSharp", StringComparison.OrdinalIgnoreCase),
        GapKind.ScriptComponentColumn => FindComponent(package, gap.EvidenceRefId)?.Component.ScriptComponent?.Language
            is { } componentLang && componentLang.Equals("CSharp", StringComparison.OrdinalIgnoreCase),
        _ => false,
    };

    /// <summary>
    /// Docs/Generated-Tests-Plan.md's own Tier B: the wiring (`appsettings.Development.json`'s
    /// `TestData` override) is ALREADY generated unconditionally -- this packet is asked for only
    /// the DATA, a realistic file matching the exact declared schema below.
    /// </summary>
    private const string LocalFileSourceDataContract = """
        A realistic sample data file matching the EXACT schema in the evidence below (same columns,
        same order, same delimiter/fixed-width positions, same header presence) -- not a redesign of
        the format, just believable VALUES in place of the placeholder shown. If `svk sampledata` is
        available in this environment, running it first produces a schema-correct starting point (see
        `Tools/COPILOT_GUIDE.md`); this packet is asking you to make ITS output realistic, not to
        invent a file from nothing.

        This file will be copied byte-for-byte into `<Package>/TestData/` by `ssisx apply-fills` --
        there is no provenance comment convention for a data file (unlike a code fill), so it is
        applied and reported `Applied` on file name alone, with no staleness check against a later
        schema change. If the connection manager's own schema changes, this file will need replacing
        directly, and nothing will detect that automatically -- state this limitation is understood.

        """;

    private const string EncryptedSecretResponseFormat = """

        ## Respond with

        Confirmation that steps 1-3 above were done (or an explanation of why they can't be, e.g. the
        credential could not be recovered). Do NOT include the actual secret value in your response.
        """;

    private const string TestOracleResponseFormat = """

        ## Respond with

        A single fenced `csharp` block containing the WHOLE test file (usings, namespace, class,
        one or more `[Fact]`s) -- this is a new, self-contained file, not a snippet to splice in.

        As the FIRST line of the file, include:

        ```
        // ssisx-fill: GapId=<this gap's id, from the heading above> Author=<your name or email> Date=<yyyy-mm-dd> EvidenceSha256=<the Evidence SHA-256 from the heading above>
        ```

        This is what lets `ssisx apply-fills` tell this file apart from a stale one on a later run.
        Copy the id and hash verbatim from the heading above; do not compute or guess either.
        """;

    private const string LocalFileSourceDataResponseFormat = """

        ## Respond with

        A single fenced block containing the exact file content (`csv` for a delimited/fixed-width
        file; state the file type explicitly if it is anything else, e.g. an `.xlsx` workbook cannot
        be represented as text at all -- say so and describe what you would need to produce one
        instead). No provenance comment -- see the contract above for why none is possible here.
        """;

    /// <summary>Phase 4.1 (P1): this used to say "no `using` directives (the generated file
    /// already has them)" -- true of the file the seam is SPLICED into at build time, but
    /// directly false of the FILL FILE `ssisx apply-fills` copies whole (<c>File.Copy</c>): that
    /// file has no other source of `using`s at all. The skeleton above already reproduces the
    /// real ones verbatim, so the fix is simply to ask for the whole thing back, unchanged except
    /// for the body.</summary>
    private const string CodeResponseFormat = """

        ## Respond with

        A single fenced `csharp` block containing the WHOLE skeleton shown above -- the same `using`
        lines, namespace, and class declaration, unchanged -- with the method (or class) body filled
        in. Nothing outside that block; no prose inside it. Put any caveats AFTER the block, and say
        plainly if the port is not faithful.

        The `// ssisx-fill: ...` comment shown above the class already has GapId/EvidenceSha256 filled
        in for you from this packet's own heading -- copy it verbatim, and set `Author`/`Date` yourself.
        This is what lets `ssisx apply-fills` tell this port apart from a stale one on a later run,
        after the .dtsx has changed underneath it.
        """;

    /// <summary>
    /// The SSIS semantics a ported translation has to preserve, distilled from this project's own
    /// gate-2 oracle corpus (docs/gate2-schema.md) -- every line here was MEASURED against the
    /// real SSIS evaluator, not read from documentation. An AI porting SSIS script/expression
    /// logic into C# will get several of these wrong unless told, because the naive C# equivalent
    /// looks right and behaves differently.
    /// </summary>
    private const string SsisSemanticsAppendix = """

        ## SSIS semantics you must preserve

        These were measured against the real SSIS evaluator by this project's own oracle, not
        assumed. A naive C# port gets several of them wrong:

        - **SSIS never implicitly coerces between types.** `1 + "a"`, `"1" + 1` and `LEN(123)` are
          all errors in SSIS, not silent conversions.
        - **NULL propagates with SQL-style three-valued logic.** `NULL == 1` is NULL, not `false`.
          `FALSE && NULL` is `false`; `TRUE || NULL` is `true`; `TRUE && NULL` is NULL.
        - **String `==`/`!=` are ORDINAL (case-sensitive); `<`/`>`/`<=`/`>=` are CULTURE-AWARE.**
          In C#: `string.Equals(a, b, StringComparison.Ordinal)` versus
          `string.Compare(a, b, StringComparison.InvariantCulture)`. Lowercase sorts before its
          own uppercase.
        - **`(DT_WSTR,n)`/`(DT_STR,n)` casts are a HARD ERROR on overflow**, never a silent truncation.
        - **`(DT_I4)` on a float rounds half-to-EVEN** (2.5 -> 2, 3.5 -> 4), matching .NET's own
          default `Math.Round`. Casting `TRUE` yields **-1**, not 1.
        - **`SUBSTRING` is 1-based and errors when start < 1** (including 0); an out-of-range range
          clamps to `""`.
        - **`TOKEN`/`TOKENCOUNT`'s delimiter argument is a CHARACTER SET** (strtok-style), not a
          substring, and an empty input string is exactly one token, not zero.

        If the script source uses .NET APIs directly (rather than SSIS expressions), keep its .NET
        semantics -- these rules apply to SSIS expression logic being reproduced, not to C# that was
        already C#.

        """;

    private static string BuildEvidence(PackageSpec package, GenerationGap gap) => gap.Kind switch
    {
        GapKind.ScriptTask => ScriptTaskEvidence(package, gap),
        GapKind.ScriptComponentColumn => ScriptComponentEvidence(package, gap),
        GapKind.ComponentPort => ComponentPortEvidence(package, gap),
        GapKind.LookupJoinKey => LookupEvidence(package, gap),
        GapKind.EncryptedConnectionManagerSecret => EncryptedSecretEvidence(package, gap),
        GapKind.TestOracle => TestOracleEvidence(package, gap),
        GapKind.LocalFileSourceData => LocalFileSourceDataEvidence(package, gap),
        _ => "_(no evidence builder for this gap kind)_\n",
    };

    /// <summary>
    /// Dispatches to one of five shapes by trying, in order, what <see cref="GapSpec.EvidenceRefId"/>
    /// actually resolves to -- a Script Task companion test, a Script Component column companion
    /// test, a Conditional Split router test, an Aggregate GroupBy/count source test, or a ForEach
    /// Data Flow Loop's own loop-body test (see <see cref="ResolveTestOracleShape"/>, which must
    /// stay in the exact same order as this method). The fourth (Aggregate) shape was added 2026-09-06
    /// after a real gap (<c>Package_Transforms</c>'s own <c>RegionSummary</c>, whose GroupBy key
    /// resolves through a Lookup cache rather than a plain row property) fell through to the
    /// generic "could not resolve" fallback below -- <see cref="PipelineComponentSpec.Aggregate"/>
    /// was never checked at all, not a bug in the refId lookup itself (<see cref="FindComponent"/>
    /// already resolved the component correctly). The fifth (ForEach Data Flow Loop) shape closes
    /// the identical failure class for real: its own EvidenceRefId points at the loop body's
    /// DESTINATION component, which has none of ScriptComponent/ConditionalSplit/Aggregate set
    /// either, and <see cref="FindComponent"/> alone can't tell "this is inside a loop" at all --
    /// see <see cref="FindForEachDataFlowLoop"/>'s own doc comment for why that needed a real
    /// ancestor-aware tree walk, not just another field check.
    /// </summary>
    private static string TestOracleEvidence(PackageSpec package, GenerationGap gap)
    {
        if (gap.Location.EndsWith(".ScriptTask", StringComparison.Ordinal)
            && FindExecutable(package, gap.EvidenceRefId) is { ScriptTask: not null })
        {
            return "_This is the companion test for the Script Task ported in its own SCRIPT-TASK work packet --" +
                   " the source below is that SAME script; write a test that exercises the PORTED C# once it" +
                   " exists, not the original SSIS script itself._\n\n" + ScriptTaskEvidence(package, gap);
        }

        var found = FindComponent(package, gap.EvidenceRefId);
        if (found?.Component.ScriptComponent is not null)
        {
            return "_This is the companion test for the column ported in its own SCRIPT-COLUMN work packet --" +
                   " the source below is that SAME Script Component; write a test that exercises the PORTED C#" +
                   " once it exists, not the original SSIS script itself._\n\n" + ScriptComponentEvidence(package, gap);
        }

        if (found is { } portFound && IsComponentPort(portFound.Component))
        {
            return $"Companion test for the ported component `{portFound.Component.Name}`: call the filled seam" +
                   " through the generated partial class and assert the rows it yields.\n";
        }

        if (found?.Component.ConditionalSplit is { } split)
        {
            var (taskName, component) = found.Value;
            var sb = new StringBuilder();
            sb.Append($"- **Data Flow Task:** `{taskName}`\n");
            sb.Append($"- **Component:** `{component.Name}`\n\n");
            sb.Append("### Every case, in evaluation order (the failing one is named in the reason above)\n\n");
            sb.Append("| # | Output | Condition (FriendlyExpression) |\n|---|---|---|\n");
            for (var i = 0; i < split.Cases.Count; i++)
                sb.Append($"| {i} | `{split.Cases[i].OutputName}` | `{split.Cases[i].FriendlyExpression ?? "(none)"}` |\n");
            sb.Append($"| {split.Cases.Count} (default) | `{split.DefaultOutputName}` | _(always matches if nothing above did)_ |\n");

            // Phase 4.3 (G4/d): listed from what the GENERATED ROW TYPE actually exposes -- a
            // plain `row.{Name}` property for an ordinary passthrough column, or the exact
            // `SsisFn.ToNullable*(row.{RawName})` expression for one produced by an upstream Data
            // Conversion/Copy Map -- never the split's own raw pipeline buffer name/type, which
            // may not even correspond to a real row property at all (see
            // RouterEmitter.ResolveReferences's own doc comment for the real, previously-shipped
            // bug this replaces: a Data-Conversion-produced input used to show its BUFFER name/
            // type, e.g. `CustomerID_i4 : int`, while the actual generated router reads
            // `SsisFn.ToNullableI4(row.CustomerID)` off a `string`-typed row property).
            var pipeline = FindPipeline(package, gap.EvidenceRefId!);
            var dataConversionSibling = pipeline?.Components.FirstOrDefault(c => c.DataConvert is not null);
            var copyMapSibling = pipeline?.Components.FirstOrDefault(c => c.CopyMap is not null);
            var references = RouterEmitter.ResolveReferences(component, pipeline, dataConversionSibling, copyMapSibling);

            sb.Append("\n### Inputs available on `row` (as the GENERATED router actually references them)\n\n");
            sb.Append("| SSIS name (used in the condition) | C# expression | Resolved type |\n|---|---|---|\n");
            foreach (var inputColumn in component.Inputs.SelectMany(i => i.Columns))
            {
                sb.Append(references.TryGetValue(inputColumn.CachedName, out var reference)
                    ? $"| `{inputColumn.CachedName}` | `{reference.CSharpExpression}` | `{reference.Type}{(reference.IsNullable ? "?" : "")}` |\n"
                    : $"| `{inputColumn.CachedName}` | _(no resolvable row-type reference -- unmapped buffer type `{inputColumn.CachedDataType}`)_ | - |\n");
            }
            return sb.ToString();
        }

        // Fifth shape: a ForEach-Loop-over-a-Data-Flow-Task's own loop body (see
        // PackageGenerator's own "no starter test coverage exists for this loop-body shape"
        // comment) -- EvidenceRefId points at the loop body's DESTINATION component, which has
        // none of ScriptComponent/ConditionalSplit/Aggregate set, so it fell through to the
        // generic "could not resolve" message below until this branch was added. Checked AFTER
        // Aggregate (an Aggregate can itself sit inside a loop body's own Data Flow Task in
        // principle, though not evidenced yet -- the Aggregate-specific evidence is more useful
        // when both match).
        if (FindForEachDataFlowLoop(package, gap.EvidenceRefId) is { } loopMatch)
        {
            var (loop, dataFlowExecutable, destination) = loopMatch;
            var fe = loop.ForEachLoop?.FileEnumerator;
            var lsb = new StringBuilder();
            lsb.Append($"- **ForEach Loop:** `{loop.ObjectName ?? loop.RefId}`\n");
            lsb.Append($"- **Folder:** `{fe?.Folder ?? "(unresolved)"}`\n");
            lsb.Append($"- **File spec:** `{fe?.FileSpec ?? "(unresolved)"}`\n");
            lsb.Append($"- **Data Flow Task (runs once per file):** `{dataFlowExecutable.ObjectName ?? dataFlowExecutable.RefId}`\n");
            lsb.Append($"- **Destination component:** `{destination.Name}`\n\n");
            lsb.Append("### Destination's own input columns (the row shape written each iteration)\n\n");
            lsb.Append(ColumnTable(destination.Inputs.SelectMany(i => i.Columns)
                .Select(c => (c.CachedName, c.CachedDataType, c.CachedLength))));
            lsb.Append("\n_There is no static sample file to point a source test at -- the path is computed" +
                        " per iteration from the enumerated file name, not a fixed location. Write two small" +
                        " temp files yourself (matching `harness.ForEachLoopFolder(key)`'s own convention, see" +
                        " the pinned testing API above) and assert the destination sink receives rows from" +
                        " each._\n");
            return lsb.ToString();
        }

        if (found?.Component.Aggregate is { } agg)
        {
            var (taskName, component) = found.Value;
            var pipeline = FindPipeline(package, component.RefId);

            var asb = new StringBuilder();
            asb.Append($"- **Data Flow Task:** `{taskName}`\n");
            asb.Append($"- **Component:** `{component.Name}`\n\n");
            asb.Append("### Every aggregate column, in declared order\n\n");
            asb.Append("| Output | Role | Source column |\n|---|---|---|\n");
            foreach (var col in agg.Columns)
            {
                var role = AggregationTypeName(col.AggregationTypeRaw);
                var sourceName = ResolveLineageColumnName(pipeline, col.SourceColumnLineageId);
                asb.Append($"| `{col.OutputColumnName}` | {role} | {(sourceName is null ? "_(unresolved)_" : $"`{sourceName}`")} |\n");
            }
            asb.Append("\n_A `GroupBy` column resolving through a Lookup's own reference cache" +
                        " (rather than a plain source column) needs a stand-in for that cache in" +
                        " a fakes-only test -- see this project's own `RegionSummary` precedent for" +
                        " the shape (construct the real `AggregateRowSource<TSourceRow,TKey,TRow>`" +
                        " directly with a plain dictionary standing in for the Lookup cache)._\n");
            return asb.ToString();
        }

        return $"_Could not resolve the source of this test-oracle gap (refId `{gap.EvidenceRefId}`) -- report this, it is a bug in AiPacketEmitter._\n";
    }

    private static string AggregationTypeName(int? raw) => raw switch
    {
        0 => "GroupBy",
        1 => "Count",
        2 => "CountAll",
        3 => "CountDistinct",
        4 => "Sum",
        5 => "Average",
        6 => "Minimum",
        7 => "Maximum",
        _ => $"(unrecognized AggregationType {raw?.ToString() ?? "(none)"})",
    };

    /// <summary>Finds the whole pipeline containing the component identified by <paramref name="componentRefId"/>
    /// -- <see cref="FindComponent"/> only ever hands back the one matching component, not the
    /// pipeline it lives in, but resolving an Aggregate column's own source column needs to search
    /// every OTHER component's output columns in that SAME data flow for the matching LineageId.</summary>
    private static PipelineSpec? FindPipeline(PackageSpec package, string componentRefId) =>
        PackageTree.AllExecutables(package)
            .Select(e => e.DataFlowTask?.Pipeline)
            .FirstOrDefault(p => p is not null && p.Components.Any(c => c.RefId == componentRefId));

    /// <summary>Resolves a lineageId to the NAME of the output column that produced it, searching
    /// every component's own outputs in the given pipeline -- the same join key
    /// <c>Ssis.Extract.Dtsx.LineageBuilder</c> uses globally, but scoped to one pipeline and done
    /// locally here rather than pulling in that whole machinery for a single evidence lookup.</summary>
    private static string? ResolveLineageColumnName(PipelineSpec? pipeline, string? lineageId)
    {
        if (pipeline is null || lineageId is null) return null;
        foreach (var component in pipeline.Components)
            foreach (var output in component.Outputs)
            {
                var column = output.Columns.FirstOrDefault(c => c.LineageId == lineageId);
                if (column is not null) return column.Name;
            }
        return null;
    }

    /// <summary>
    /// Resolved differently depending on which source kind reported it: a CSV/fixed-width source
    /// carries its connection manager's own RefId (<see cref="GapSpec.EvidenceRefId"/>), so the
    /// schema comes straight from <c>FlatFileFormatSpec</c>; an Excel or XML source carries none
    /// (neither has a per-package-generation connection-manager thread -- an XML Source has no
    /// connection manager reference AT ALL, see <c>XmlSourcePayload</c>'s own doc comment), so
    /// each is instead resolved by NAME: <c>PackageGenerator.BuildExcelFlowSource</c>/
    /// <c>BuildXmlFlowSource</c> both derive a Flow's own FileSourceKey directly from the
    /// component's own <c>Name</c> (<c>gap.Location</c>), so searching for a component with that
    /// exact name is enough.
    /// </summary>
    private static string LocalFileSourceDataEvidence(PackageSpec package, GenerationGap gap)
    {
        var expectedFileName = LocalFileSourceDataExpectedFileName(package, gap);
        var saveAsLine = expectedFileName is null
            ? "- **Save as:** _(no design-time default path on this connection manager to derive a name from -- name it to match whatever `appsettings.json`'s own SourceFileName ends up being)_\n"
            : $"- **Save as:** `TestData/{expectedFileName}`\n";

        if (gap.EvidenceRefId is { Length: > 0 } refId)
        {
            var cm = package.ConnectionManagers.FirstOrDefault(c => c.RefId == refId);
            if (cm?.FlatFileFormat is not { } format)
                return $"_Could not resolve the flat-file connection manager for refId `{refId}` -- report this, it is a bug in AiPacketEmitter._\n";

            var sb = new StringBuilder();
            sb.Append(saveAsLine);
            sb.Append($"- **Connection manager:** `{cm.ObjectName}`\n");
            sb.Append($"- **Format:** `{format.Format ?? "(not set)"}`\n");
            sb.Append($"- **Column delimiter:** `{format.Columns.FirstOrDefault()?.ColumnDelimiterDisplay ?? "(fixed-width -- see MaximumWidth per column)"}`\n");
            sb.Append($"- **Row delimiter:** `{(string.IsNullOrEmpty(format.RowDelimiterDisplay) ? "(not set -- see the last column's own delimiter, which usually carries it)" : format.RowDelimiterDisplay)}`\n");
            sb.Append($"- **Header row present:** `{format.ColumnNamesInFirstDataRow == true}`\n");
            // Phase 4.2 (G2): a fixed-width file with a leading control/header record this tool
            // does not treat as column names (FlatFileRuntimeShape's own doc comment -- a real
            // evidenced case skips a "CUVHDR ... HDR" line this way) is otherwise invisible here,
            // and a data file supplied without skipping it lands its very first real row shifted
            // by one, silently.
            if (format.HeaderRowsToSkip is > 0 and var skip)
                sb.Append($"- **Rows to skip before data (HeaderRowsToSkip):** {skip}\n");
            sb.Append('\n');
            sb.Append("### Columns, in file order\n\n");
            sb.Append("| Column | SSIS type | Width | Delimiter |\n|---|---|---|---|\n");
            foreach (var col in format.Columns)
                sb.Append($"| `{col.ObjectName}` | `{col.DataTypeName}` | {(col.MaximumWidth is > 0 ? col.MaximumWidth.ToString() : "-")} | `{col.ColumnDelimiterDisplay ?? "(row delimiter)"}` |\n");

            // The literal first two lines a schema-correct file looks like -- reusing the exact
            // same synthesis `svk sampledata`/the Tier-A starter test already trust, rather than
            // describing the shape in prose and leaving the reader to imagine what it produces.
            var sourceComponent = PackageTree.AllExecutables(package)
                .Select(e => e.DataFlowTask?.Pipeline)
                .Where(p => p is not null)
                .SelectMany(p => p!.Components)
                .FirstOrDefault(c => c.FlatFileSource is not null && c.FlatFileSource.ConnectionName == cm.ObjectName);
            var sample = FlatFileRuntimeShape.IsFixedWidthWithoutHeader(format)
                ? SampleDataEmitter.EmitFixedWidth(gap.Location, cm)
                : SampleDataEmitter.EmitCsv(gap.Location, cm, sourceComponent);
            if (sample is not null)
            {
                var previewLines = sample.File.Content.Replace("\r\n", "\n").Split('\n').Take(2).ToList();
                sb.Append("\n### What a schema-correct file looks like (synthesized, not real data)\n\n");
                sb.Append("```\n");
                sb.Append(string.Join('\n', previewLines));
                sb.Append("\n```\n");
            }

            return sb.ToString();
        }

        var component = PackageTree.AllExecutables(package)
            .Select(e => e.DataFlowTask?.Pipeline)
            .Where(p => p is not null)
            .SelectMany(p => p!.Components)
            .FirstOrDefault(c => c.Name == gap.Location && (c.ExcelSource is not null || c.XmlSource is not null));

        if (component?.XmlSource is { } xml)
        {
            var xsb = new StringBuilder();
            xsb.Append(saveAsLine);
            xsb.Append($"- **XML Source:** `{component.Name}`\n");
            xsb.Append($"- **Row (repeating) element:** `{component.Outputs.FirstOrDefault(o => o.IsErrorOut != true)?.Name ?? "(unknown)"}`\n");
            xsb.Append($"- **Design-time XMLData path:** `{xml.XmlDataPath ?? "(not set)"}`\n\n");
            xsb.Append("### Columns (direct children of the row element), in order\n\n");
            xsb.Append(ColumnTable(component.Outputs.Where(o => o.IsErrorOut != true).SelectMany(o => o.Columns)
                .Select(c => (c.Name, c.DataType, c.Length))));
            return xsb.ToString();
        }

        if (component?.ExcelSource is not { } excel)
            return $"_Could not resolve the Excel Source or XML Source component named '{gap.Location}' -- report this, it is a bug in AiPacketEmitter._\n";

        var esb = new StringBuilder();
        esb.Append(saveAsLine);
        esb.Append($"- **Excel Source:** `{component.Name}`\n");
        esb.Append($"- **Worksheet:** `{(excel.AccessMode is null or 0 ? excel.OpenRowset : "(see SqlCommand)") ?? "(not set)"}`\n");
        if (excel.AccessMode == 2) esb.Append($"- **SQL command:** `{excel.SqlCommand}`\n");
        esb.Append("\n### Columns, in order\n\n");
        esb.Append(ColumnTable(component.Outputs.Where(o => o.IsErrorOut != true).SelectMany(o => o.Columns)
            .Select(c => (c.Name, c.DataType, c.Length))));
        return esb.ToString();
    }

    private static string EncryptedSecretEvidence(PackageSpec package, GenerationGap gap)
    {
        var cm = package.ConnectionManagers.FirstOrDefault(c => c.RefId == gap.EvidenceRefId);
        if (cm is null)
            return $"_Could not resolve the connection manager for refId `{gap.EvidenceRefId}` -- report this, it is a bug in AiPacketEmitter._\n";

        var sb = new StringBuilder();
        sb.Append($"- **Connection manager:** `{cm.ObjectName}`\n");
        sb.Append($"- **Type:** `{cm.CreationName}`\n");
        sb.Append($"- **Encrypted properties:** {FormatList(cm.EncryptedProperties)}\n");
        if (cm.ConnectionString is not null)
            sb.Append($"- **Connection string (redacted):** `{cm.ConnectionString}`\n");
        sb.Append("\n_The ciphertext itself is never extracted -- there is nothing more to show here._\n");
        return sb.ToString();
    }

    private static string ScriptTaskEvidence(PackageSpec package, GenerationGap gap)
    {
        var executable = FindExecutable(package, gap.EvidenceRefId);
        if (executable?.ScriptTask is not { } script)
            return $"_Could not resolve the Script Task for refId `{gap.EvidenceRefId}` -- report this, it is a bug in AiPacketEmitter._\n";

        var sb = new StringBuilder();
        sb.Append($"- **Task:** `{executable.ObjectName ?? executable.RefId}`\n");
        sb.Append($"- **Language:** `{script.Language ?? "(not declared)"}`\n");
        sb.Append($"- **Reads variables:** {FormatList(script.ReadOnlyVariables)}\n");
        sb.Append($"- **Writes variables:** {FormatList(script.ReadWriteVariables)}\n\n");

        if (script.SourceStripped || script.ProjectItems.Count == 0)
        {
            sb.Append("**This task was saved with its source STRIPPED** -- only a compiled binary remains, so\n");
            sb.Append("there is nothing to port from. Say so; do not invent an implementation.\n");
            return sb.ToString();
        }

        // The VSTA entry point plus any other real source file. The .csproj/AssemblyInfo/designer
        // files carry no logic to port and would bury the code that does, so they are listed by
        // name only rather than dumped in full.
        foreach (var item in script.ProjectItems.Where(IsInterestingSource))
            sb.Append($"### `{item.Name}`\n\n```{FenceLanguage(item.Name)}\n{item.Content.TrimEnd()}\n```\n\n");

        var skipped = script.ProjectItems.Where(i => !IsInterestingSource(i)).Select(i => i.Name).ToList();
        if (skipped.Count > 0)
            sb.Append($"_Other VSTA project files, not shown: {string.Join(", ", skipped.Select(s => $"`{s}`"))}._\n");

        return sb.ToString();
    }

    /// <summary>ComponentPort: an UNRECOGNIZED source component has no source to port -- only its
    /// class id, its non-empty scalar properties, and the output columns its seam must yield.
    /// Deliberately small (token budget): no generated-file contents, no SSIS semantics appendix.</summary>
    private static string ComponentPortEvidence(PackageSpec package, GenerationGap gap)
    {
        var found = FindComponent(package, gap.EvidenceRefId);
        if (found is null)
            return $"_Could not resolve the component for refId `{gap.EvidenceRefId}` -- report this, it is a bug in AiPacketEmitter._\n";

        var component = found.Value.Component;
        var sb = new StringBuilder();
        sb.Append($"- **Component class id:** `{component.ComponentClassId}`\n");
        sb.Append($"- **Component name:** `{component.Name}`\n\n");

        var kept = component.Properties
            .Where(p => !p.IsArray && !string.IsNullOrWhiteSpace(p.Value))
            .ToList();
        var skipped = component.Properties.Count - kept.Count;
        if (kept.Count > 0)
        {
            sb.Append("### Properties\n\n");
            foreach (var p in kept)
            {
                var value = p.Value!;
                if (value.Length > 160) value = value[..160] + "…";
                sb.Append($"- `{p.Name}` = `{value}`\n");
            }
            sb.Append('\n');
        }
        if (skipped > 0) sb.Append($"_({skipped} empty/array properties omitted)_\n\n");

        sb.Append("### Output columns (the rows your seam must yield)\n\n");
        var output = component.Outputs.FirstOrDefault(o => o.IsErrorOut != true);
        var columns = output?.Columns.Select(c => (c.Name, c.DataType, c.Length))
            ?? Enumerable.Empty<(string Name, string? DataType, int? Length)>();
        sb.Append(ColumnTable(columns));

        // An IN-PLACE component (Character Map, Derived Column "replace") declares no output
        // column: it rewrites input columns marked readWrite, and THOSE are what the seam yields.
        var inPlace = component.Inputs.SelectMany(i => i.Columns)
            .Where(c => string.Equals(c.UsageType, "readWrite", StringComparison.OrdinalIgnoreCase))
            .Select(c => c.CachedName ?? "?").Distinct().ToList();
        if (inPlace.Count > 0)
            sb.Append($"\n_Rewritten in place (readWrite input columns; the seam yields these): {string.Join(", ", inPlace.Select(n => $"`{n}`"))}_\n");

        // A component's per-row BEHAVIOUR very often lives on its column-level properties, not
        // its component-level ones (Character Map's MapFlags, a vendor "JsonPath" per column).
        // Without these an AI cannot tell WHAT the component does -- found by the pilot, where
        // a Character Map packet could not say upper-case from lower-case. Compact: non-empty,
        // non-array, no lineage references, value capped.
        var colProps = new List<string>();
        void AddColumnProps(string role, string column, IEnumerable<PipelinePropertySpec>? props)
        {
            foreach (var p in props ?? [])
            {
                if (p.IsArray || string.IsNullOrWhiteSpace(p.Value) || p.Value.StartsWith("#{", StringComparison.Ordinal)) continue;
                var v = p.Value.Length > 120 ? p.Value[..120] + "…" : p.Value;
                colProps.Add($"- {role} `{column}`: `{p.Name}` = `{v}`");
            }
        }
        foreach (var c in output?.Columns ?? []) AddColumnProps("output", c.Name, c.Properties);
        foreach (var c in component.Inputs.SelectMany(i => i.Columns)) AddColumnProps("input", c.CachedName ?? "?", c.Properties);
        if (colProps.Count > 0)
        {
            sb.Append("\n### Column properties\n\n");
            foreach (var line in colProps.Take(40)) sb.Append(line).Append('\n');
            if (colProps.Count > 40) sb.Append($"_({colProps.Count - 40} more omitted)_\n");
        }
        return sb.ToString();
    }

    private static string ScriptComponentEvidence(PackageSpec package, GenerationGap gap)
    {
        var found = FindComponent(package, gap.EvidenceRefId);
        if (found is null || found.Value.Component.ScriptComponent is not { } script)
            return $"_Could not resolve the Script Component for refId `{gap.EvidenceRefId}` -- report this, it is a bug in AiPacketEmitter._\n";

        var (taskName, component) = found.Value;
        var sb = new StringBuilder();
        sb.Append($"- **Data Flow Task:** `{taskName}`\n");
        sb.Append($"- **Component:** `{component.Name}`\n");
        sb.Append($"- **Language:** `{script.Language ?? "(not declared)"}`\n");
        sb.Append($"- **Reads variables:** {FormatList(script.ReadOnlyVariables)}\n");
        sb.Append($"- **Writes variables:** {FormatList(script.ReadWriteVariables)}\n\n");

        var inputColumns = component.Inputs.SelectMany(i => i.Columns).ToList();
        sb.Append("### Input columns available on `row`\n\n");
        sb.Append(ColumnTable(inputColumns.Select(c => (c.CachedName, c.CachedDataType, c.CachedLength))));

        // Real SSIS convention, not this tool's own invention: a pipeline component's error
        // output always carries exactly two system columns named literally "ErrorCode"/
        // "ErrorColumn" -- confirmed via a real dtexec probe (see this project's own "Flat File
        // Source error output" round). A Script Component downstream of one always has these two
        // on its input, which is what distinguishes THIS shape from an ordinary Script Component.
        // The original SSIS script almost always calls `ComponentMetaData.GetErrorDescription
        // (Row.ErrorCode)` here -- a LIVE SSIS API with no equivalent in the generated runtime --
        // and an AI reviewer with no further evidence correctly refuses to guess at its mapping,
        // exactly the caution this tool wants. The fix is to SUPPLY the evidence: in generated
        // code, `row.ErrorCode` is never an arbitrary live value, because `Etl.Core.Csv.
        // CsvRowSource<TRow>` (the ONLY thing that ever produces it) hardcodes exactly these two
        // outcomes and nothing else -- so the real GetErrorDescription text for exactly these two
        // codes (measured via a real dtexec run against the real SSIS runtime, not invented) is a
        // complete, faithful substitute, not a guess.
        if (inputColumns.Any(c => c.CachedName == "ErrorCode") && inputColumns.Any(c => c.CachedName == "ErrorColumn"))
        {
            sb.Append("\n**`row.ErrorCode` is NOT an arbitrary live SSIS value.** The generated runtime's own\n");
            sb.Append("`Etl.Core.Csv.CsvRowSource<TRow>` (the only thing that produces this row at all) hardcodes\n");
            sb.Append("exactly two possible values, nothing else -- confirmed via a real dtexec run against the\n");
            sb.Append("real SSIS pipeline, not invented:\n\n");
            sb.Append("| `row.ErrorCode` | Real `ComponentMetaData.GetErrorDescription` text (measured) |\n");
            sb.Append("|---|---|\n");
            sb.Append("| `-1071607676` | \"The data value cannot be converted for reasons other than sign mismatch or data overflow.\" |\n");
            sb.Append("| `-1071607675` | \"The data was truncated.\" |\n\n");
            sb.Append("If the original script calls `ComponentMetaData.GetErrorDescription(Row.ErrorCode)`, translate it\n");
            sb.Append("as a `switch` over exactly these two values (plus a defensive fallback for any other value --\n");
            sb.Append("e.g. throw, since no third value is currently possible) -- this is a faithful port, not a guess,\n");
            sb.Append("because these two codes are the complete, closed set this generator's own runtime can ever produce.\n");
        }

        sb.Append("\n### Columns this component produces\n\n");
        sb.Append("The gap above is for this WHOLE component -- return every one of these columns together from the one combined method.\n\n");
        sb.Append(ColumnTable(component.Outputs.Where(o => o.IsErrorOut != true).SelectMany(o => o.Columns)
            .Select(c => (c.Name, c.DataType, c.Length))));

        if (script.SourceStripped || script.SourceCodeItems.Count == 0)
        {
            sb.Append("\n**This component was saved with its source STRIPPED** -- only compiled binary remains,\n");
            sb.Append("so there is nothing to port from. Say so; do not invent an implementation.\n");
            return sb.ToString();
        }

        // Prefer the PARSED files (name/encoding/content triples -- see SourceFiles' own doc
        // comment). Only the authored entry point matters for a port; the rest of the array is
        // VSTA-generated scaffolding that would bury it. Falling back to the raw array keeps a
        // misaligned/unparseable case usable rather than silently empty.
        if (script.SourceFiles.Count > 0)
        {
            foreach (var file in script.SourceFiles.Where(IsAuthoredComponentSource))
                sb.Append($"\n### `{file.Name}`\n\n```{FenceLanguage(file.Name)}\n{file.Content.TrimEnd()}\n```\n");

            var scaffolding = script.SourceFiles.Where(f => !IsAuthoredComponentSource(f)).Select(f => f.Name).ToList();
            if (scaffolding.Count > 0)
                sb.Append($"\n_VSTA-generated scaffolding, not shown: {string.Join(", ", scaffolding.Select(s => $"`{s}`"))}._\n");

            return sb.ToString();
        }

        for (var i = 0; i < script.SourceCodeItems.Count; i++)
        {
            sb.Append($"\n### Source item {i + 1} of {script.SourceCodeItems.Count}\n\n");
            sb.Append($"```{FenceLanguage(script.Language)}\n{script.SourceCodeItems[i].TrimEnd()}\n```\n");
        }

        return sb.ToString();
    }

    private static string LookupEvidence(PackageSpec package, GenerationGap gap)
    {
        var found = FindComponent(package, gap.EvidenceRefId);
        if (found is null || found.Value.Component.Lookup is not { } lookup)
            return $"_Could not resolve the Lookup for refId `{gap.EvidenceRefId}` -- report this, it is a bug in AiPacketEmitter._\n";

        var (taskName, component) = found.Value;
        var sb = new StringBuilder();
        sb.Append($"- **Data Flow Task:** `{taskName}`\n");
        sb.Append($"- **Component:** `{component.Name}`\n");
        sb.Append($"- **Reference connection:** `{lookup.ConnectionName ?? "(unresolved)"}`\n");
        sb.Append($"- **Cache type (raw):** `{lookup.CacheTypeRaw?.ToString() ?? "(not set)"}`  (0 = full cache)\n\n");

        sb.Append("### The Lookup's own INPUT columns\n\n");
        sb.Append("SSIS only keeps a column on a Lookup's input if the component actually references it, so\n");
        sb.Append("the join key is almost always in this list -- often it is the only entry.\n\n");
        sb.Append(ColumnTable(component.Inputs.SelectMany(i => i.Columns)
            .Select(c => (c.CachedName, c.CachedDataType, c.CachedLength))));

        // Phase 4.4 (P2): the join key must be an input column the Lookup ALREADY kept (above),
        // but confirming a candidate is genuinely a real, available column -- not something only
        // a Derived Column/Data Conversion computes further upstream -- needs seeing what the
        // component feeding this Lookup's own input actually produces. Resolved the same way a
        // <path> connects any two pipeline components: this Lookup's own single input's RefId is
        // the path's EndId; the matching path's StartId is the producing component's OUTPUT RefId.
        var pipeline = FindPipeline(package, component.RefId);
        var feedingInputRefId = component.Inputs.FirstOrDefault()?.RefId;
        var feedingPath = pipeline?.Paths.FirstOrDefault(p => p.EndId == feedingInputRefId);
        var upstreamComponent = feedingPath is null ? null : pipeline!.Components
            .FirstOrDefault(c => c.Outputs.Any(o => o.RefId == feedingPath.StartId));
        if (upstreamComponent is not null && feedingPath is not null)
        {
            var upstreamOutput = upstreamComponent.Outputs.First(o => o.RefId == feedingPath.StartId);
            sb.Append($"\n### Upstream columns available to join on (from `{upstreamComponent.Name}`, feeding this Lookup)\n\n");
            sb.Append(ColumnTable(upstreamOutput.Columns.Select(c => (c.Name, c.DataType, c.Length))));
        }

        sb.Append("\n### Columns the Lookup ADDS to matched rows\n\n");
        sb.Append(ColumnTable(component.Outputs.Where(o => o.IsErrorOut != true).SelectMany(o => o.Columns)
            .Select(c => (c.Name, c.DataType, c.Length))));

        if (lookup.SqlCommand is { Length: > 0 } sql)
            sb.Append($"\n### Reference query\n\n```sql\n{sql.TrimEnd()}\n```\n");

        if (lookup.ReferenceColumns.Count > 0)
        {
            sb.Append("\n### Reference table columns\n\n");
            sb.Append(ColumnTable(lookup.ReferenceColumns.Select(c => (c.Name, c.DataType, c.Length))));
        }

        return sb.ToString();
    }

    private static string ColumnTable(IEnumerable<(string Name, string? DataType, int? Length)> columns)
    {
        var rows = columns.ToList();
        if (rows.Count == 0) return "_(none)_\n";

        var sb = new StringBuilder("| Column | SSIS type | Length | C# type |\n|---|---|---|---|\n");
        foreach (var (name, dataType, length) in rows)
        {
            var clr = SsisPipelineTypeMap.Resolve(NormalizePipelineType(dataType))?.ClrTypeName ?? "(unmapped)";
            sb.Append($"| `{name}` | `{dataType ?? "?"}` | {(length is > 0 ? length.ToString() : "-")} | `{clr}` |\n");
        }
        return sb.ToString();
    }

    /// <summary>
    /// Two different spellings of the same type vocabulary reach this emitter: a pipeline
    /// buffer/output column carries the short form <c>SsisPipelineTypeMap</c> is keyed by
    /// (<c>wstr</c>, <c>i4</c>), while a Lookup's own reference columns -- parsed from its
    /// <c>ReferenceMetadataXml</c> -- carry the <c>DT_</c>-prefixed form (<c>DT_WSTR</c>,
    /// <c>DT_I4</c>). Normalized here at the call site rather than by widening the shared map's
    /// accepted vocabulary, which every other consumer relies on being exactly the buffer form.
    /// </summary>
    private static string? NormalizePipelineType(string? dataType) =>
        dataType?.StartsWith("DT_", StringComparison.OrdinalIgnoreCase) == true ? dataType[3..] : dataType;

    /// <summary>A Script Component's VSTA project is almost entirely generated plumbing --
    /// ComponentWrapper/BufferWrapper (the buffer accessors SSIS regenerates from the component's
    /// own column metadata), Properties\*, the .csproj, and an internal "Project" descriptor. The
    /// only authored file is the entry point, <c>main.cs</c>/<c>main.vb</c> -- note NOT
    /// <c>ScriptMain.*</c>, which is the Script *Task* convention.</summary>
    private static bool IsAuthoredComponentSource(ScriptComponentSourceFileSpec file) =>
        (file.Name.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || file.Name.EndsWith(".vb", StringComparison.OrdinalIgnoreCase))
        && !file.Name.Contains('\\')
        && !file.Name.Contains("ComponentWrapper", StringComparison.OrdinalIgnoreCase)
        && !file.Name.Contains("BufferWrapper", StringComparison.OrdinalIgnoreCase);

    private static bool IsInterestingSource(ScriptProjectItemSpec item) =>
        (item.Name.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || item.Name.EndsWith(".vb", StringComparison.OrdinalIgnoreCase))
        && !item.Name.Contains("AssemblyInfo", StringComparison.OrdinalIgnoreCase)
        && !item.Name.Contains(".Designer.", StringComparison.OrdinalIgnoreCase);

    private static string FenceLanguage(string? nameOrLanguage) =>
        nameOrLanguage is not null
        && (nameOrLanguage.EndsWith(".vb", StringComparison.OrdinalIgnoreCase)
            || nameOrLanguage.Contains("VisualBasic", StringComparison.OrdinalIgnoreCase))
            ? "vb"
            : "csharp";

    private static string FormatList(List<string> values) =>
        values.Count == 0 ? "_(none)_" : string.Join(", ", values.Select(v => $"`{v}`"));

    private static ExecutableSpec? FindExecutable(PackageSpec package, string? refId) =>
        refId is null ? null : PackageTree.AllExecutables(package).FirstOrDefault(e => e.RefId == refId);

    /// <summary>Resolved by refId, never by display name -- two components in different Data Flow
    /// Tasks can genuinely share a name (RBC_Demo_ETL has two Data Conversions both producing
    /// "CustomerID_i4"), which is exactly why GenerationGap carries EvidenceRefId structurally.</summary>
    private static (string TaskName, PipelineComponentSpec Component)? FindComponent(PackageSpec package, string? refId)
    {
        if (refId is null) return null;
        foreach (var executable in PackageTree.AllExecutables(package))
        {
            var pipeline = executable.DataFlowTask?.Pipeline;
            if (pipeline is null) continue;
            var component = pipeline.Components.FirstOrDefault(c => c.RefId == refId);
            if (component is not null) return (executable.ObjectName ?? executable.RefId, component);
        }
        return null;
    }

    /// <summary>Finds the nearest ForEach Loop container (if any) whose descendant Data Flow Task
    /// contains the component identified by <paramref name="componentRefId"/> -- the "ForEach
    /// Data Flow Loop" test-oracle shape's own lookup. <see cref="PackageTree.AllExecutables"/>
    /// flattens the whole tree with no parent link, which is fine for every OTHER lookup in this
    /// file (they only ever need the one matching node), but this one genuinely needs the
    /// ANCESTOR relationship, so it walks the tree itself instead, tracking the nearest
    /// ForEachLoop-payload executable seen on the way down.</summary>
    private static (ExecutableSpec Loop, ExecutableSpec DataFlowExecutable, PipelineComponentSpec Component)? FindForEachDataFlowLoop(
        PackageSpec package, string? componentRefId)
    {
        if (componentRefId is null) return null;
        return Walk(package.Executables, null);

        (ExecutableSpec, ExecutableSpec, PipelineComponentSpec)? Walk(List<ExecutableSpec> executables, ExecutableSpec? nearestLoop)
        {
            foreach (var ex in executables)
            {
                var loopHere = ex.ForEachLoop is not null ? ex : nearestLoop;
                if (loopHere is not null && ex.DataFlowTask?.Pipeline is { } pipeline)
                {
                    var component = pipeline.Components.FirstOrDefault(c => c.RefId == componentRefId);
                    if (component is not null) return (loopHere, ex, component);
                }
                var found = Walk(ex.Children, loopHere);
                if (found is not null) return found;
            }
            return null;
        }
    }
}

using System.Text.Json.Nodes;

namespace Ssis.Extract.Codegen;

/// <summary>
/// Facts a deployment artifact needs, read back from the package's own generated appsettings.json
/// (so the Dockerfile/CronJob can never disagree with the config the project actually ships).
/// </summary>
public sealed record DeploymentFacts(
    string PackageName,
    string Framework,
    IReadOnlyList<string> FileSourceKeys,
    IReadOnlyList<string> SecondaryConnectionNames,
    string TargetAuthMode,
    bool UsesGetDate,
    string? TargetUserId = null)
{
    /// <summary>Reads the facts from an appsettings.json body. Deterministic: every key list is
    /// sorted ordinally.</summary>
    public static DeploymentFacts FromAppSettings(string packageName, string framework, string appSettingsJson)
    {
        var root = JsonNode.Parse(appSettingsJson)?.AsObject() ?? new JsonObject();
        var fileKeys = root["FileSource"]?["Files"]?.AsObject().Select(kv => kv.Key).OrderBy(k => k, StringComparer.Ordinal).ToList()
            ?? [];
        var secondary = root["SecondaryConnections"]?.AsObject().Select(kv => kv.Key).OrderBy(k => k, StringComparer.Ordinal).ToList()
            ?? [];
        var authMode = root["TargetDatabase"]?["AuthMode"]?.GetValue<string>() ?? "Windows";
        var usesGetDate = root["Package"]?.AsObject().ContainsKey("TimeZoneId") == true;
        var userId = root["TargetDatabase"]?["UserId"]?.GetValue<string>();
        return new DeploymentFacts(packageName, framework, fileKeys, secondary, authMode, usesGetDate,
            string.IsNullOrWhiteSpace(userId) ? null : userId);
    }
}

/// <summary>
/// X7: emits <c>generate/&lt;Package&gt;/Dockerfile</c> and <c>generate/&lt;Package&gt;/deploy/cronjob.yaml</c>,
/// and renders the "Running on OCP4/Linux" README section that <see cref="PackageReadmeEmitter"/>
/// appends. Pure text; no timestamps, no absolute paths (rule D10a).
/// </summary>
public static class DeploymentEmitter
{
    /// <summary>The Dockerfile's build context is generate/ (Etl.Core and the Shared folder are
    /// siblings of the package folder), so COPY . . brings everything the publish needs.</summary>
    public static IReadOnlyList<GeneratedFile> Emit(DeploymentFacts facts)
    {
        var name = FileNameSafe(facts.PackageName);
        var ver = VersionFor(facts.Framework);
        return
        [
            new GeneratedFile("Dockerfile", Rendering.JoinLines(DockerfileLines(facts, name, ver))),
            new GeneratedFile("deploy/cronjob.yaml", Rendering.JoinLines(CronJobLines(facts, name))),
            // Keeps Windows build output out of the Linux image build context (BuildKit reads <Dockerfile>.dockerignore).
            new GeneratedFile("Dockerfile.dockerignore", Rendering.JoinLines(["**/bin/", "**/obj/", "**/TestResults/"])),
        ];
    }

    /// <summary>Lines of the README section, without a trailing blank line.</summary>
    public static IReadOnlyList<string> RenderReadmeSection(DeploymentFacts facts)
    {
        var name = FileNameSafe(facts.PackageName);
        var lines = new List<string>
        {
            "## Running on OCP4/Linux",
            "",
            "Build the image from the `generate/` folder (the build context must contain `Etl.Core` and `Shared`):",
            "",
            "```",
            $"docker build -f {facts.PackageName}/Dockerfile -t {name} .",
            "```",
            "",
            "The generated `Dockerfile.dockerignore` excludes `bin/`, `obj/` and `TestResults/` from the build context, so Windows build output is never sent to the image build.",
            "",
            "Override these appsettings keys for Linux (the values shown are the Windows defaults generated here):",
            "",
        };
        foreach (var key in facts.FileSourceKeys)
            lines.Add($"- `FileSource:Files:{key}:SourceFolder` -> mount a volume and point it at `/data/{key}` (env: `FileSource__Files__{key}__SourceFolder=/data/{key}`).");
        if (facts.UsesGetDate)
            lines.Add("- `Package:TimeZoneId` -- set it (e.g. `America/Toronto`): this package calls GETDATE(), which is server-local time.");
        if (facts.TargetAuthMode == "Windows")
            lines.Add("- `TargetDatabase:AuthMode` is `Windows`; Windows authentication does not work in a Linux container, so switch to `SqlServer` and supply the password via `TargetDatabase__Password`.");
        if (facts.TargetUserId is not null)
            lines.Add($"- `TargetDatabase:UserId` is `{facts.TargetUserId}` in appsettings (a development login). Set `TargetDatabase__UserId` to the login the cluster uses, and `TargetDatabase__AuthMode` as well if it differs.");
        lines.Add("- `Notification:Enabled` -- set `Notification__Enabled=false` for local runs, so a test run does not send email.");
        lines.Add("");
        lines.Add("Local test run in the container (one `-e` per key above; replace the host path and password):");
        lines.Add("");
        lines.Add("```");
        var runEnv = facts.FileSourceKeys.Select(k => $"-e FileSource__Files__{k}__SourceFolder=/data/{k} ");
        lines.Add($"docker run --rm {string.Concat(runEnv)}-e Notification__Enabled=false -e TargetDatabase__Password=<password> -v <absolute-host-path>:/data {name}");
        lines.Add("```");
        lines.Add("");
        lines.Add("Run this from PowerShell on Windows. In git-bash, put `MSYS_NO_PATHCONV=1` in front of `docker`, because git-bash rewrites `/data` in `-v` (for example to `C:/Program Files/Git/data`).");
        lines.Add("");
        lines.Add("SIGTERM: the running step is cancelled and the whole-package transaction rolls back; the pod has a 300 s grace period (`terminationGracePeriodSeconds` in `deploy/cronjob.yaml`) to do so.");
        lines.Add("");
        lines.Add("Memory sizing: see the Performance advisories table above, if this package has one; `deploy/cronjob.yaml` starts at 1Gi request / 4Gi limit.");
        lines.Add("");
        lines.Add("Do not use Alpine images: the .NET runtime and SQL client need glibc (the image here is Debian-based).");
        return lines;
    }

    private static IEnumerable<string> DockerfileLines(DeploymentFacts facts, string name, string ver)
    {
        yield return $"# Build from the generate/ folder: docker build -f {facts.PackageName}/Dockerfile -t {name} .";
        yield return $"FROM mcr.microsoft.com/dotnet/sdk:{ver} AS build";
        yield return "WORKDIR /src";
        yield return "COPY . .";
        yield return $"RUN dotnet publish {facts.PackageName}/{facts.PackageName}.csproj -c Release -o /app --nologo";
        yield return "";
        yield return $"FROM mcr.microsoft.com/dotnet/runtime:{ver}";
        yield return "ENV DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=false \\";
        yield return "    DOTNET_gcServer=0 \\";
        yield return "    DOTNET_GCHeapHardLimitPercent=0x4B \\";
        yield return "    TZ=UTC";
        yield return "WORKDIR /app";
        yield return "COPY --from=build --chown=1001:0 /app .";
        yield return "RUN chmod -R g=u /app";
        yield return "USER 1001";
        yield return $"ENTRYPOINT [\"dotnet\", \"{facts.PackageName}.dll\"]";
    }

    private static IEnumerable<string> CronJobLines(DeploymentFacts facts, string name)
    {
        yield return "apiVersion: batch/v1";
        yield return "kind: CronJob";
        yield return $"metadata: {{ name: {name} }}";
        yield return "spec:";
        yield return "  schedule: \"0 2 * * *\"";
        yield return "  concurrencyPolicy: Forbid";
        yield return "  jobTemplate:";
        yield return "    spec:";
        yield return "      backoffLimit: 0";
        yield return "      template:";
        yield return "        spec:";
        yield return "          restartPolicy: Never";
        yield return "          terminationGracePeriodSeconds: 300";
        yield return "          containers:";
        yield return $"            - name: {name}";
        yield return $"              image: <registry>/{name}:latest";
        yield return "              resources: { requests: { memory: \"1Gi\", cpu: \"500m\" }, limits: { memory: \"4Gi\" } }";
        yield return "              env:";
        yield return "                - { name: DOTNET_ENVIRONMENT, value: Production }";
        yield return "                - { name: Package__TimeZoneId, value: \"America/Toronto\" }";
        yield return "                - name: TargetDatabase__Password";
        yield return $"                  valueFrom: {{ secretKeyRef: {{ name: {name}-db, key: password }} }}";
        foreach (var cm in facts.SecondaryConnectionNames)
        {
            yield return $"                - name: SecondaryConnections__{cm}__Password";
            yield return $"                  valueFrom: {{ secretKeyRef: {{ name: {name}-db, key: password }} }}";
        }
        foreach (var key in facts.FileSourceKeys)
            yield return $"                # set FileSource__Files__{key}__SourceFolder=/data/{key}";
        if (facts.TargetUserId is not null)
            yield return $"                # set TargetDatabase__UserId to the cluster login (appsettings has the development login '{facts.TargetUserId}')";
        yield return "                # Notification__Enabled=false is for local runs only; this Job sends email when recipients are configured";
        yield return "              volumeMounts: [ { name: data, mountPath: /data } ]";
        yield return $"          volumes: [ {{ name: data, persistentVolumeClaim: {{ claimName: {name}-data }} }} ]";
    }

    private static string VersionFor(string framework) => framework switch
    {
        "net8.0" => "8.0",
        "net10.0" => "10.0",
        _ => throw new ArgumentOutOfRangeException(nameof(framework), framework, "expected net8.0 or net10.0"),
    };

    /// <summary>Lowercase, and every character outside [a-z0-9-] becomes '-', so the result is a
    /// valid Kubernetes object name and image name (e.g. "Package_Advanced" -> "package-advanced").</summary>
    private static string FileNameSafe(string packageName)
    {
        var chars = packageName.ToLowerInvariant().Select(c => (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') ? c : '-').ToArray();
        return new string(chars);
    }
}

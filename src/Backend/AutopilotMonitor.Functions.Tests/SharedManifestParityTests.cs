using System.Reflection;
using System.Text.Json;
using AutopilotMonitor.Functions.Functions.Rules;
using AutopilotMonitor.Shared;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using AutopilotMonitor.Shared.Models.Notifications;
using Xunit;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// Cross-language parity anchor: reflects the wire-relevant catalogs out of
/// AutopilotMonitor.Shared (models, enums, string vocabularies) into a canonical JSON
/// manifest committed at <c>src/Web/autopilot-monitor-web/lib/generated/shared-manifests.json</c>.
/// The web's vitest suite and compile-time checks compare their hand-written TS mirrors
/// against that manifest — so a C# change that would silently drift a TS mirror first
/// fails HERE, and the TS side fails until its mirror follows.
///
/// Regenerate after intentional changes:
///   AM_WRITE_SHARED_MANIFESTS=1 dotnet test --filter SharedManifestParityTests
/// then run the web codegen: node scripts/generate-shared-manifest-types.js
/// </summary>
public sealed class SharedManifestParityTests
{
    private const string ManifestRepoPath = "src/Web/autopilot-monitor-web/lib/generated/shared-manifests.json";
    private const string WriteEnvVar = "AM_WRITE_SHARED_MANIFESTS";

    [Fact]
    public void Committed_manifest_matches_shared_assembly()
    {
        var expected = BuildManifestJson();
        var path = Path.Combine(FindRepoRoot(), ManifestRepoPath.Replace('/', Path.DirectorySeparatorChar));

        if (Environment.GetEnvironmentVariable(WriteEnvVar) == "1")
        {
            File.WriteAllText(path, expected);
            return;
        }

        Assert.True(File.Exists(path),
            $"Manifest missing at {ManifestRepoPath}. Regenerate: {WriteEnvVar}=1 dotnet test --filter SharedManifestParityTests");

        var committed = File.ReadAllText(path).Replace("\r\n", "\n");
        Assert.True(string.Equals(expected, committed, StringComparison.Ordinal),
            $"shared-manifests.json is out of date with AutopilotMonitor.Shared. " +
            $"Regenerate: {WriteEnvVar}=1 dotnet test --filter SharedManifestParityTests " +
            $"(then: node scripts/generate-shared-manifest-types.js in the web folder).");
    }

    // ── manifest construction ───────────────────────────────────────────────

    private static string BuildManifestJson()
    {
        var manifest = new Dictionary<string, object?>
        {
            ["$comment"] = "GENERATED from AutopilotMonitor.Shared by SharedManifestParityTests — do not edit by hand. " +
                           "Regenerate: AM_WRITE_SHARED_MANIFESTS=1 dotnet test --filter SharedManifestParityTests, " +
                           "then node scripts/generate-shared-manifest-types.js.",
            // v2: adds the "types" section (full wire-type graph) and drops v1's
            // "sessionSummary" (it had no TS consumer; SessionSummary now rides in "types").
            ["schemaVersion"] = 2,
            // "defaults" = the value of every wire field on a freshly constructed instance (the C#
            // initializer): the web's "custom" highlight compares stored values against these
            // instead of a hand-copied map. Nested objects appear as null — they have their own section.
            ["adminConfiguration"] = new Dictionary<string, object?>
            {
                ["fields"] = WireFieldNames(typeof(AdminConfiguration)),
                ["defaults"] = WireDefaults(typeof(AdminConfiguration)),
            },
            ["tenantConfiguration"] = new Dictionary<string, object?>
            {
                ["fields"] = WireFieldNames(typeof(TenantConfiguration)),
                ["defaults"] = WireDefaults(typeof(TenantConfiguration)),
            },
            // What an agent receives (GET agent/config) at its class defaults — the runtime column of
            // the Tenant Config Report highlights every effective value that differs from these.
            ["agentConfig"] = new Dictionary<string, object?>
            {
                ["responseDefaults"] = WireDefaults(typeof(AgentConfigResponse)),
                ["collectorDefaults"] = WireDefaults(typeof(CollectorConfiguration)),
                ["analyzerDefaults"] = WireDefaults(typeof(AnalyzerConfiguration)),
            },
            // Enum member order is load-bearing (append-only ordinals) — declaration order kept.
            ["sessionStatuses"] = Enum.GetNames(typeof(SessionStatus)),
            ["enrollmentPhases"] = EnumMap<EnrollmentPhase>(),
            ["eventSeverities"] = EnumMap<EventSeverity>(),
            ["webhookProviderTypes"] = EnumMap<WebhookProviderType>(),
            ["annotationLanes"] = AnnotationLanes.All,
            ["annotationVerdicts"] = AnnotationVerdicts.All,
            // Install channels of the app rows (AppInstallSummary.Source and the per-app DTOs).
            ["appInstallSources"] = AppInstallSources.All,
            // A session's block record (SessionSummary.BlockAction / BlockCause).
            ["deviceBlockActions"] = DeviceBlockActions.All,
            ["sessionBlockCauses"] = SessionBlockCauses.All,
            // The tenant editor's domain list (TenantDomainItem.Sources / Entra).
            ["tenantDomainSources"] = TenantDomainSources.All,
            ["tenantDomainEntraAnswers"] = TenantDomainEntraAnswers.All,
            // Event sources whose rows never set a session's start; the portal's session duration applies them.
            ["sessionAnchorIneligibleSources"] = Constants.EventSources.SessionAnchorIneligible,
            // How an OOBE quality update ended (OsUpdateSpan.Outcome in the time attribution).
            ["osUpdateOutcomes"] = OsUpdateOutcomes.All,
            // How RealmJoin ended in a session (RealmJoinAttribution.Outcome in the time attribution).
            ["realmJoinOutcomes"] = RealmJoinOutcomes.All,
            // Comparison groups of the peer benchmark and why a group has no comparison.
            ["peerBenchmarkGroups"] = PeerBenchmarkGroups.All,
            ["peerBenchmarkNotComparedReasons"] = PeerBenchmarkNotComparedReasons.All,
            // The OOBE update page and servicing vocabulary the time attribution reads — the portal's
            // live hint (lib/osUpdateLive.ts) reads the same values.
            ["oobeUpdate"] = new Dictionary<string, object?>
            {
                ["updatePage"] = OobeUpdateVocabulary.UpdatePage,
                ["updateRestartPage"] = OobeUpdateVocabulary.UpdateRestartPage,
                ["cxhEvents"] = new Dictionary<string, object?>
                {
                    ["pageStarted"] = OobeUpdateVocabulary.PageStarted,
                    ["pageStopped"] = OobeUpdateVocabulary.PageStopped,
                    ["eventName"] = OobeUpdateVocabulary.EventName,
                    ["namesCapped"] = OobeUpdateVocabulary.NamesCapped,
                },
                ["pageResultFail"] = OobeUpdateVocabulary.PageResultFail,
                ["activityMarkers"] = OobeUpdateVocabulary.ActivityMarkers,
                ["succeededMarkers"] = OobeUpdateVocabulary.SucceededMarkers,
                ["failedMarkers"] = OobeUpdateVocabulary.FailedMarkers,
                ["skippedMarkers"] = OobeUpdateVocabulary.SkippedMarkers,
                ["servicingSteps"] = new Dictionary<string, object?>
                {
                    ["initiating"] = OobeUpdateVocabulary.StepInitiating,
                    ["stateReached"] = OobeUpdateVocabulary.StepStateReached,
                    ["rebootRequired"] = OobeUpdateVocabulary.StepRebootRequired,
                    ["failed"] = OobeUpdateVocabulary.StepFailed,
                },
                ["installedState"] = OobeUpdateVocabulary.InstalledState,
            },
            // Community rule submissions: kinds, effective statuses (incl. the derived "published"),
            // attribution modes and reviewer decisions — the MCP tool schemas enumerate these.
            ["ruleSubmissionKinds"] = RuleSubmissionKinds.All,
            ["ruleSubmissionStatuses"] = RuleSubmissionStatuses.All,
            ["ruleAttributionModes"] = RuleAttributionModes.All,
            ["ruleSubmissionDecisions"] = RuleSubmissionDecisions.All,
            // Ops vocabularies. Declaration order kept for severities — it IS the ladder
            // (Info < Warning < Error < Critical), and the MCP renders it in that order.
            ["opsEventCategories"] = ConstStrings(typeof(OpsEventCategory)),
            ["opsEventSeverities"] = ConstStrings(typeof(OpsEventSeverity)),
            // Declaration order (grouped by category) — the MCP renders this catalog verbatim.
            ["opsEventTypes"] = OpsEventTypes.All,
            // The maintenance catalog (D-460): task names in run order, their groups, and the outcomes a
            // task's run ends with. The portal's selection and the MCP's run_maintenance enumerate these.
            ["maintenanceTaskNames"] = MaintenanceTaskNames.All,
            ["maintenanceTaskGroups"] = MaintenanceTaskGroups.All,
            ["maintenanceTaskOutcomes"] = MaintenanceTaskOutcomes.All,
            // Telemetry stores behind the operator KQL proxy (query_logs(source="telemetry") argument `store`).
            ["logSources"] = LogQuerySources.All,
            // Every machine-readable `code` an error envelope (IApiErrorResponse) can carry: the
            // generic catalog first, then the domain code classes. Declaration order kept.
            ["apiErrorCodes"] = ConstStrings(typeof(Constants.ApiErrorCodes))
                .Concat(ConstStrings(typeof(Constants.DelegationCodes)))
                .Concat(ConstStrings(typeof(Constants.DelegatedSlots)))
                .Concat(ConstStrings(typeof(Constants.BackupErrorCodes)))
                .ToArray(),
            // The agent's app failure types (app_install_failed DataJson.failureType); the HRESULT constant
            // that shares the class is not one. The MCP's search_knowledge(source="error_code") explains each.
            ["appFailureTypes"] = ConstStrings(typeof(Constants.AppFailureTypes))
                .Where(v => v != Constants.AppFailureTypes.DetectionFailureHResult)
                .ToArray(),
            ["tenantRoles"] = ConstStrings(typeof(Constants.TenantRoles)),
            ["globalRoles"] = ConstStrings(typeof(Constants.GlobalRoles)),
            ["delegatedRoles"] = ConstStrings(typeof(Constants.DelegatedRoles)),
            ["analyzeRuleSources"] = DryRunAnalyzeRuleFunction.KnownSources.OrderBy(s => s, StringComparer.Ordinal).ToArray(),
            ["analyzeRuleOperators"] = DryRunAnalyzeRuleFunction.KnownOperators.OrderBy(s => s, StringComparer.Ordinal).ToArray(),
            // Evidence keys per condition source: what a {{signal.key}} token can resolve (MCP rule lint).
            ["analyzeRuleEvidenceKeys"] = RuleEvidenceKeys.BySource,
            // Tenant activity (GET global/metrics/tenant-activity): the lifecycle stages in their test order —
            // the MCP tool's stage filter enumerates them — and the edition names the portal's plan facet uses.
            ["tenantActivityStages"] = TenantActivityStages.All,
            ["tenantEditions"] = TenantEditionNames.All,
            // Which device address a build in GET health/ingest belongs to. The MCP's get_platform(view="deployment")
            // picks the device endpoint's build by this key.
            ["ingestEndpointKeys"] = ConstStrings(typeof(IngestEndpointKeys)),
            // Vocabularies of the diagnosis headline (GET sessions/{id}/diagnosis): the portal's verdict
            // texts and culprit labels key on the same values the builder writes.
            ["diagnosis"] = new Dictionary<string, object?>
            {
                ["outcomes"] = DiagnosisOutcomes.All,
                ["causes"] = DiagnosisCauses.All,
                ["culpritKinds"] = DiagnosisCulpritKinds.All,
                ["culpritEvidence"] = DiagnosisCulpritEvidence.All,
                ["waitKinds"] = DiagnosisWaitKinds.All,
                ["prerequisites"] = DiagnosisPrerequisites.All,
                ["caveats"] = DiagnosisCaveats.All,
            },
            ["eventTypes"] = ConstStrings(typeof(Constants.EventTypes)).OrderBy(s => s, StringComparer.Ordinal).ToArray(),
            // Declaration order kept: the web derives a union type from this list, order is cosmetic
            // but a stable order keeps the generated file diff-minimal.
            ["signalRMessages"] = ConstStrings(typeof(Constants.SignalRMessages)),
            // Limits of feedback and reports (text lengths, the report body cap, the daily feedback cap):
            // the portal's counters and upload budget read the same numbers the backend enforces.
            ["submissionLimits"] = ConstInts(typeof(Constants.SubmissionLimits)),
            // E-mail updates: the subscription states the portal's dialog renders, and the numbers its texts and
            // the pages behind the mail links state ("the link works for 48 hours").
            ["emailUpdates"] = new Dictionary<string, object?>
            {
                ["statuses"] = ConstStrings(typeof(Constants.EmailUpdates.Status)),
                ["limits"] = ConstInts(typeof(Constants.EmailUpdates)),
            },
            // Local Admin Analyzer allowed list: the built-in entries and the entry grammar. The portal's
            // Allowed Local Accounts card renders and checks against these; agent and backend use the class.
            ["localAdminAllowList"] = new Dictionary<string, object?>
            {
                ["roleSeparator"] = LocalAdminAllowList.RoleSeparator.ToString(),
                ["standardUserQualifier"] = LocalAdminAllowList.StandardUserQualifier,
                ["maxEntries"] = LocalAdminAllowList.MaxEntries,
                ["maxEntryLength"] = LocalAdminAllowList.MaxEntryLength,
                ["minPatternLiterals"] = LocalAdminAllowList.MinPatternLiterals,
                ["forbiddenNameCharacters"] = LocalAdminAllowList.ForbiddenNameCharacters,
                ["builtIns"] = LocalAdminAllowList.BuiltIns.Select(b => new Dictionary<string, object?>
                {
                    ["name"] = b.Name,
                    ["match"] = b.Match switch
                    {
                        LocalAdminBuiltInMatch.Rid => "rid",
                        LocalAdminBuiltInMatch.AccountName => "account",
                        LocalAdminBuiltInMatch.ProfileFolder => "folder",
                        _ => throw new InvalidOperationException($"Unmapped built-in match {b.Match}"),
                    },
                    ["role"] = b.Role == LocalAccountRole.StandardUser ? "user" : "any",
                    ["rid"] = b.Rid,
                }).ToArray(),
            },
            // Every IApiResponse + IApiRequest implementer + [WireContract] type, transitively closed —
            // the source of lib/generated/wire-types.generated.ts. See WireTypeManifestBuilder.
            ["types"] = WireTypeManifestBuilder.BuildTypesSection(),
        };

        var json = JsonSerializer.Serialize(manifest, new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });
        // Normalized to LF + trailing newline so the file is byte-stable across OSes.
        return json.Replace("\r\n", "\n") + "\n";
    }

    /// <summary>Wire (camelCase) names of the public instance properties, declaration order.</summary>
    private static string[] WireFieldNames(Type type)
        => WireProperties(type).Select(p => JsonNamingPolicy.CamelCase.ConvertName(p.Name)).ToArray();

    /// <summary>
    /// Wire name → initializer value of a fresh instance. Scalars, strings, enums (by name),
    /// DateTime (round-trip) and arrays/lists of those travel as-is; a nested object is null.
    /// </summary>
    private static Dictionary<string, object?> WireDefaults(Type type)
    {
        var instance = Activator.CreateInstance(type)!;
        return WireProperties(type).ToDictionary(
            p => JsonNamingPolicy.CamelCase.ConvertName(p.Name),
            p => DefaultValue(p.GetValue(instance)));
    }

    private static object? DefaultValue(object? value) => value switch
    {
        null => null,
        string s => s,
        bool or int or long or double or float or decimal => value,
        Enum e => e.ToString(),
        DateTime d => d.ToString("O"),
        System.Collections.IEnumerable list => list.Cast<object?>().Select(DefaultValue).ToArray(),
        _ => null,
    };

    private static IEnumerable<PropertyInfo> WireProperties(Type type)
        => type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.GetMethod != null && p.GetIndexParameters().Length == 0);

    private static Dictionary<string, int> EnumMap<TEnum>() where TEnum : struct, Enum
        => Enum.GetValues<TEnum>()
            .ToDictionary(v => v.ToString(), v => Convert.ToInt32(v));

    /// <summary>camelCase name → value of the int constants, declaration order.</summary>
    private static Dictionary<string, int> ConstInts(Type constClass)
        => constClass.GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.IsLiteral && f.FieldType == typeof(int))
            .ToDictionary(f => JsonNamingPolicy.CamelCase.ConvertName(f.Name), f => (int)f.GetRawConstantValue()!);

    private static string[] ConstStrings(Type constClass)
        => constClass.GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.IsLiteral && f.FieldType == typeof(string))
            .Select(f => (string)f.GetRawConstantValue()!)
            .ToArray();

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "AutopilotMonitor.sln")))
        {
            dir = dir.Parent;
        }
        Assert.NotNull(dir);
        return dir!.FullName;
    }
}

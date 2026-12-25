import { z } from 'zod';
import { apiFetch, jsonBody } from '../client.js';
import { defineOp, type OperationRegistry } from './operation-tool.js';
import type { CatalogContext } from './catalog.js';
import { READ_ONLY, MAX_RESULT_SIZE_CHARS, toolResultText, SessionIdSchema, boundedObject } from './shared.js';
import { validateRuleDraft } from '../rule-validation.js';
import { interpolateRuleTemplate } from '../interpolate-rule-template.js';
import { resolvePresentation, type PresentationTemplate } from '../generated/rule-presentation.generated.js';
import type {
  AnalyzeRule,
  DryRunAnalyzeRuleRequest,
  DryRunAnalyzeRuleResponse,
  TestLogPatternRequest,
  TestLogPatternResponse,
} from '../generated/wire-types.generated.js';

/** The longest rule document, the backend's RuleSubmissionService.MaxRuleJsonLength; the longest shipped rule has 9,000 characters. */
const MAX_RULE_JSON_CHARS = 32_000;

/**
 * Rule-authoring tools: validate a draft gather/analyze rule locally (every role), and
 * dry-run a draft against the backend's side-effect-free test endpoints. The dry-runs are
 * registered only when `ruleDryRun` is set — their routes are TenantAdmin / Global Admin /
 * read-only Global Reader, so any other caller would only collect a 403 (see
 * client.ts canRunRuleDryRun). The catalog text of mode="validate" names them accordingly.
 */
export function addRuleOperations(reg: OperationRegistry, ctx: CatalogContext): void {
  const { ruleDryRun } = ctx;
  // Tool: test_rule(mode="validate") (MCP-local, no backend call)
  reg.add('test_rule', 'validate', defineOp({
    annotations: READ_ONLY,
    input: {
      rule: boundedObject(MAX_RULE_JSON_CHARS).describe('The draft rule JSON object (gather or analyze — detected automatically)'),
    },
    argPolicy: { rule: 'text' },
    run: async (args) => {
      const result = validateRuleDraft(args.rule as Record<string, unknown>);
      return toolResultText(
        {
          ruleType: result.ruleType,
          valid: result.valid,
          errorCount: result.findings.filter((f) => f.level === 'error').length,
          findings: result.findings,
          nextStep: result.valid
            ? (result.ruleType === 'analyze'
              ? (ruleDryRun
                ? 'No errors. Dry-run it now: test_rule(mode="session", sessionId=<recent session>, rule=<this draft>) — once against a session where it SHOULD fire, once where it should not.'
                : 'No errors. The dry-run (test_rule(mode="session")) needs the Tenant Admin role: hand this draft to a Tenant Admin, who can dry-run it in their AI client or under Rules → Analyze Rules (Test against a session) and create it there.')
              : (args.rule as Record<string, unknown>).collectorType === 'logparser'
                ? (ruleDryRun
                  ? 'No errors. Now test the regex with the agent\'s exact .NET engine: test_rule(mode="log_pattern", pattern=<parameters.pattern>, sampleLines=<raw lines from the log file>, format=<parameters.format>) — then deploy to a test device.'
                  : 'No errors. Testing the regex with the agent\'s exact .NET engine (test_rule(mode="log_pattern")) needs the Tenant Admin role: hand this draft and sample log lines to a Tenant Admin.')
                : 'No errors. Gather rules run on-device and cannot be dry-run server-side — deploy to a test device and check the emitted events (the gather debug log setting shows per-rule detail).')
            : 'Fix the error-level findings and validate again.',
        },
        MAX_RESULT_SIZE_CHARS.small,
      );
    },
  }));

  // Tool: test_rule(mode="log_pattern") (backend .NET-regex test for logparser gather rules)
  if (ruleDryRun) reg.add('test_rule', 'log_pattern', defineOp({
    annotations: READ_ONLY,
    input: {
      pattern: z.string().min(1).max(2000).describe('The regex (named groups become event data fields), .NET syntax'),
      sampleLines: z.array(z.string().max(8192)).min(1).max(200)
        .describe('Raw lines pasted from the log file (max 200)'),
      format: z.enum(['cmtrace', 'text']).optional()
        .describe('Log format, exactly like the rule\'s parameters.format: "cmtrace" (default, IME/SCCM style) or "text" (plain lines)'),
    },
    argPolicy: { pattern: 'text', sampleLines: 'shape', format: 'plain' },
    run: async (args) => {
      const data = await apiFetch<TestLogPatternResponse>('/api/rules/gather/test-pattern', {
        method: 'POST',
        body: jsonBody<TestLogPatternRequest>({ pattern: args.pattern, format: args.format, sampleLines: args.sampleLines }),
        // Pure compute without side effects: a full per-instance gate (429) is waited out once.
        retry: true,
      });
      return toolResultText(data, MAX_RESULT_SIZE_CHARS.small);
    },
  }));

  // Tool: test_rule(mode="session") (backend dry-run, side-effect free)
  if (ruleDryRun) reg.add('test_rule', 'session', defineOp({
    annotations: READ_ONLY,
    input: {
      sessionId: SessionIdSchema.describe('Session UUID to evaluate the draft against'),
      rule: boundedObject(MAX_RULE_JSON_CHARS).describe('The draft analyze rule JSON object. Condition shapes, including the allowed condition `source` values, come from get_resource(name="rule_schemas"); run test_rule(mode="validate") first if not yet validated'),
    },
    argPolicy: { rule: 'text' },
    run: async (args) => {
      const data = await apiFetch<DryRunAnalyzeRuleResponse>('/api/rules/analyze/dryrun', {
        method: 'POST',
        // The draft arrives as a loose object; the backend validates it (ValidateDraftRule) and
        // answers 400 with the reasons. The cast names the wire document the endpoint deserialises.
        body: jsonBody<DryRunAnalyzeRuleRequest>({ sessionId: args.sessionId, rule: args.rule as unknown as AnalyzeRule }),
        // Side-effect free: a full per-instance gate (429) is waited out once.
        retry: true,
      });

      const rule = args.rule as Record<string, unknown>;
      const mc = data.result.matchedConditions;

      // Preview the explanation/remediation exactly as the portal would render them
      // for this session's evidence ({{token}} interpolation).
      const interpolatedExplanation = typeof rule.explanation === 'string'
        ? interpolateRuleTemplate(rule.explanation, mc)
        : undefined;
      const interpolatedRemediation = Array.isArray(rule.remediation)
        ? (rule.remediation as Array<{ title?: string; steps?: string[] }>).map((step) => ({
            title: interpolateRuleTemplate(step?.title, mc),
            steps: (step?.steps ?? []).map((s) => interpolateRuleTemplate(s, mc)),
          }))
        : undefined;

      // The presentation exactly as the portal resolves it; facts this session did not record
      // are named so the author can tell a wrong token from a missing value.
      const draftPresentation =
        rule.presentation && typeof rule.presentation === 'object' ? (rule.presentation as PresentationTemplate) : null;
      const presentationPreview = draftPresentation
        ? resolvePresentation(draftPresentation, mc, typeof rule.explanation === 'string' ? rule.explanation : null, interpolateRuleTemplate)
        : undefined;
      const factsNotRecorded = (draftPresentation?.facts ?? [])
        .filter((f) => f?.label && !presentationPreview?.facts.some((rf) => rf.label === f.label))
        .map((f) => f.label);

      // A {{token}} the evidence does not fill stays in the text, in the portal too. A rule that did not fire shows none.
      const placeholdersNotFilled = data.result.verdict !== 'fired' ? [] : [...new Set(
        JSON.stringify([interpolatedExplanation, interpolatedRemediation]).match(/\{\{[^{}]+\}\}/g) ?? [])];

      return toolResultText(
        {
          ...data,
          interpolatedExplanation,
          interpolatedRemediation,
          ...(placeholdersNotFilled.length > 0 ? { placeholdersNotFilled } : {}),
          ...(presentationPreview !== undefined ? { presentationPreview } : {}),
          ...(factsNotRecorded.length > 0 ? { presentationFactsNotRecorded: factsNotRecorded } : {}),
        },
        MAX_RESULT_SIZE_CHARS.small,
      );
    },
  }));
}

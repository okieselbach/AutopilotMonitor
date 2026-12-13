/**
 * get_deployment_state: the drift arithmetic and the fetch fan-out. fetch is stubbed per URL so
 * every branch is reachable without the network: in-sync, drifted (live ≠ manifest), a manifest
 * 404 (unknown + partialErrors, never a silent in-sync), the backend's `commitHash` spelling,
 * the three backend apps held against one manifest, the device app's build read through the
 * backend as the caller, the agent's not-applicable verdict and the MCP's in-process live stamp.
 */
import { describe, it, expect, vi, afterEach } from 'vitest';
import { McpServer } from '@modelcontextprotocol/server';
import { assessDrift, collectDeploymentState, toStamp, DEPLOYMENT_SOURCES, mcpLiveStamp } from '../deployment-state.js';
import type { DeploymentState } from '../deployment-state.js';
import { SERVER_VERSION } from '../build-info.js';
import { API_BASE_URL } from '../config.js';
import { ApiError, runWithCaller } from '../client.js';
import { registerTools } from '../tools.js';
import type { IngestEndpointBuild, IngestHealthCheckResponse } from '../generated/wire-types.generated.js';

type Body = object;

function stubFetch(
  bodies: Partial<Record<keyof typeof DEPLOYMENT_SOURCES, Body>>,
  otherUrls: Record<string, Body> = {},
): ReturnType<typeof vi.fn> {
  const byUrl = new Map<string, Body>(Object.entries(otherUrls));
  for (const [key, body] of Object.entries(bodies)) byUrl.set(DEPLOYMENT_SOURCES[key as keyof typeof DEPLOYMENT_SOURCES], body!);
  return vi.fn(async (url: string) => {
    const body = byUrl.get(String(url));
    if (!body) return new Response('missing stub', { status: 599 });
    if ('status' in body && Object.keys(body).length === 1) return new Response('', { status: body.status as number });
    return new Response(JSON.stringify(body), { status: 200, headers: { 'content-type': 'application/json' } });
  });
}

const BACKEND_BUILD = { status: 'healthy', version: '1.5.1200', commitHash: 'abc1234', buildUtc: '2026-09-04T10:00:00Z' };

const ALL_IN_SYNC = {
  backendAgentLive: BACKEND_BUILD,
  backendPortalLive: BACKEND_BUILD,
  backendManifest: { component: 'backend', version: '1.5.1200', commit: 'abc1234', buildUtc: '2026-09-04T10:00:00Z', deployedUtc: '2026-09-04T10:05:00Z', runId: '1' },
  webLive: { component: 'web', commit: 'def5678', buildUtc: '2026-09-04T09:00:00Z' },
  webManifest: { component: 'web', commit: 'def5678', deployedUtc: '2026-09-04T09:05:00Z', runId: '2' },
  mcpManifest: { component: 'mcp', version: SERVER_VERSION, commit: 'unknown', buildUtc: 'unknown', docsCommit: 'ddd1111', deployedUtc: '2026-09-04T11:00:00Z', runId: '3' },
  agentManifest: { version: '2.4.900', commit: '9999999', buildUtc: '2026-09-01T00:00:00Z', sha256: 'ff', bootstrapVersion: '2.1' },
};

// GET health/ingest as the backend writes it: one build per device address that sent a health
// body. The previous address is on another build here, so a build picked from the wrong entry shows.
const DEVICE_BUILD: IngestEndpointBuild = { key: 'device', endpoint: 'Device endpoint', version: '1.5.1200', commitHash: 'abc1234', buildUtc: '2026-09-04T10:00:00Z' };
const PREVIOUS_BUILD: IngestEndpointBuild = { key: 'previous', endpoint: 'Previous device endpoint', version: '1.5.1199', commitHash: 'old0000', buildUtc: '2026-09-03T10:00:00Z' };

function ingestHealth(builds: IngestEndpointBuild[]): IngestHealthCheckResponse {
  return {
    timestamp: '2026-09-04T10:06:00Z',
    check: { name: 'Telemetry Ingest', description: 'Device endpoint availability', status: 'healthy', message: 'Device endpoints reachable' },
    builds,
  };
}

const readsIngest = (builds: IngestEndpointBuild[]) => async () => ingestHealth(builds);
/** The device build is listed last here; one test lists it first. */
const BOTH_BUILDS = readsIngest([PREVIOUS_BUILD, DEVICE_BUILD]);

describe('toStamp', () => {
  it('normalizes the backend commitHash spelling and drops absent keys', () => {
    expect(toStamp({ version: '1.5.1', commitHash: 'abc1234', buildUtc: 'x' })).toEqual({ version: '1.5.1', commit: 'abc1234', buildUtc: 'x' });
    expect(toStamp({ commit: 'def5678', runId: 42 })).toEqual({ commit: 'def5678' });
    expect(toStamp(null)).toBeNull();
  });
});

describe('assessDrift', () => {
  it('compares commits when both halves are known', () => {
    expect(assessDrift({ commit: 'a' }, { commit: 'a' }, { liveApplicable: true })).toEqual({ drift: 'in-sync' });
    const d = assessDrift({ commit: 'a' }, { commit: 'b' }, { liveApplicable: true });
    expect(d.drift).toBe('drifted');
    expect(d.note).toContain('a ≠ manifest commit b');
  });

  it('is never silently in-sync when a half is missing', () => {
    expect(assessDrift(null, { commit: 'a' }, { liveApplicable: true }).drift).toBe('unknown');
    expect(assessDrift({ commit: 'a' }, null, { liveApplicable: true })).toMatchObject({ drift: 'unknown', note: expect.stringContaining('404') });
    expect(assessDrift({ commit: 'unknown' }, { commit: 'a' }, { liveApplicable: true })).toMatchObject({ drift: 'unknown', note: expect.stringContaining('local build') });
    expect(assessDrift({ commit: 'a' }, { version: '1' }, { liveApplicable: true }).drift).toBe('unknown');
  });

  it('marks the agent not-applicable', () => {
    expect(assessDrift(null, { commit: 'a' }, { liveApplicable: false }).drift).toBe('not-applicable');
  });
});

describe('collectDeploymentState', () => {
  it('fetches all seven public sources in parallel, reads the device build once and reports every component', async () => {
    const fetchMock = stubFetch(ALL_IN_SYNC);
    const readIngest = vi.fn(BOTH_BUILDS);

    const state = await collectDeploymentState(readIngest, fetchMock as never);

    expect(fetchMock).toHaveBeenCalledTimes(7);
    expect(readIngest).toHaveBeenCalledTimes(1);
    for (const app of [state.backendAgentApi, state.backendPortalApi, state.backendDeviceApi]) {
      expect(app).toMatchObject({ drift: 'in-sync', live: { version: '1.5.1200', commit: 'abc1234' }, manifest: { commit: 'abc1234', runId: '1' } });
    }
    expect(state.web).toMatchObject({ drift: 'in-sync', live: { commit: 'def5678' }, manifest: { commit: 'def5678' } });
    expect(state.agent).toMatchObject({ drift: 'not-applicable', live: null, manifest: { version: '2.4.900', sha256: 'ff', bootstrapVersion: '2.1' } });
    // The MCP's live half is this process (a test run has no BUILD_COMMIT → unknown → never in-sync).
    expect(state.mcp.live).toEqual(mcpLiveStamp());
    expect(state.mcp.manifest?.docsCommit).toBe('ddd1111');
    expect(['unknown', 'in-sync']).toContain(state.mcp.drift);
    expect(state.partialErrors).toBeUndefined();
    expect(state.checkedAt).toMatch(/^\d{4}-\d{2}-\d{2}T/);
  });

  it('reports drift when the live commit differs from the verified manifest', async () => {
    const state = await collectDeploymentState(BOTH_BUILDS, stubFetch({
      ...ALL_IN_SYNC,
      backendAgentLive: { version: '1.5.1199', commitHash: 'old0000', buildUtc: 'x' },
    }) as never);

    expect(state.backendAgentApi.drift).toBe('drifted');
    expect(state.backendAgentApi.note).toContain('old0000 ≠ manifest commit abc1234');
    expect(state.backendAgentApi.note).not.toContain('agent_only');
    // The other apps are judged on their own live build.
    expect(state.backendPortalApi.drift).toBe('in-sync');
    expect(state.backendDeviceApi.drift).toBe('in-sync');
  });

  it('each backend app reads its own host, and a portal API left behind names the deploy that skips it', async () => {
    expect(new URL(DEPLOYMENT_SOURCES.backendAgentLive).host).not.toBe(new URL(DEPLOYMENT_SOURCES.backendPortalLive).host);

    const state = await collectDeploymentState(BOTH_BUILDS, stubFetch({
      ...ALL_IN_SYNC,
      backendPortalLive: { version: '1.5.1199', commitHash: 'old0000', buildUtc: 'x' },
    }) as never);

    expect(state.backendAgentApi.drift).toBe('in-sync');
    expect(state.backendPortalApi.drift).toBe('drifted');
    expect(state.backendPortalApi.note).toContain('old0000 ≠ manifest commit abc1234');
    expect(state.backendPortalApi.note).toContain('agent_only');
  });

  it('the device app is judged on the build under its own key, wherever the list holds it', async () => {
    const state = await collectDeploymentState(readsIngest([DEVICE_BUILD, PREVIOUS_BUILD]), stubFetch(ALL_IN_SYNC) as never);

    expect(state.backendDeviceApi.live).toEqual({ version: '1.5.1200', commit: 'abc1234', buildUtc: '2026-09-04T10:00:00Z' });
    expect(state.backendDeviceApi.drift).toBe('in-sync');
  });

  it('a device app on another build is drifted, and no deploy is named that would leave it out', async () => {
    const state = await collectDeploymentState(
      readsIngest([{ ...DEVICE_BUILD, version: '1.5.1199', commitHash: 'old0000' }]),
      stubFetch(ALL_IN_SYNC) as never,
    );

    expect(state.backendDeviceApi.drift).toBe('drifted');
    expect(state.backendDeviceApi.note).toContain('old0000 ≠ manifest commit abc1234');
    expect(state.backendDeviceApi.note).not.toContain('agent_only');
    expect(state.backendAgentApi.drift).toBe('in-sync');
  });

  it('an answer without a build for the device endpoint is unknown with the gap listed', async () => {
    const state = await collectDeploymentState(readsIngest([PREVIOUS_BUILD]), stubFetch(ALL_IN_SYNC) as never);

    expect(state.backendDeviceApi).toMatchObject({ drift: 'unknown', live: null, manifest: { commit: 'abc1234' } });
    expect(state.partialErrors).toEqual({ backendDeviceLive: 'the portal API listed no build for the device endpoint' });
  });

  it('a portal API on a build older than the build list leaves the device app unknown and the rest intact', async () => {
    // What that build answers: the build of one address as top-level keys, no list.
    const older = JSON.parse('{"timestamp":"2026-12-13T10:00:00Z","check":{"name":"Telemetry Ingest","description":"d","status":"healthy","message":"m"},"version":"1.5.1372","commitHash":"975cacf","buildUtc":"2026-12-13T17:40:00Z"}') as IngestHealthCheckResponse;

    const state = await collectDeploymentState(async () => older, stubFetch(ALL_IN_SYNC) as never);

    expect(state.backendDeviceApi).toMatchObject({ drift: 'unknown', live: null });
    expect(state.partialErrors).toEqual({ backendDeviceLive: 'the portal API listed no build for the device endpoint' });
    expect(state.backendAgentApi.drift).toBe('in-sync');
  });

  it('a refused read of the device build is listed and hides no other component', async () => {
    const state = await collectDeploymentState(
      async () => { throw new ApiError(404, ''); },
      stubFetch(ALL_IN_SYNC) as never,
    );

    expect(state.backendDeviceApi).toMatchObject({ drift: 'unknown', live: null });
    expect(state.partialErrors).toEqual({ backendDeviceLive: 'API error 404: ' });
    expect(state.backendAgentApi.drift).toBe('in-sync');
    expect(state.backendPortalApi.drift).toBe('in-sync');
    expect(state.web.drift).toBe('in-sync');
  });

  it('a manifest 404 lands in partialErrors and as unknown, and never hides the other components', async () => {
    const state = await collectDeploymentState(BOTH_BUILDS, stubFetch({ ...ALL_IN_SYNC, webManifest: { status: 404 } }) as never);

    expect(state.web).toMatchObject({ drift: 'unknown', manifest: null, live: { commit: 'def5678' } });
    expect(state.web.note).toContain('404');
    expect(state.partialErrors).toEqual({ webManifest: 'HTTP 404' });
    expect(state.backendAgentApi.drift).toBe('in-sync');
  });

  it('an unreachable live endpoint is unknown with the failure listed', async () => {
    const fetchMock = stubFetch(ALL_IN_SYNC);
    fetchMock.mockRejectedValueOnce(new Error('fetch failed'));

    const state = await collectDeploymentState(BOTH_BUILDS, fetchMock as never);

    expect(state.backendAgentApi.drift).toBe('unknown');
    expect(state.backendAgentApi.live).toBeNull();
    expect(state.partialErrors?.backendAgentLive).toBe('fetch failed');
    expect(state.backendPortalApi.drift).toBe('in-sync');
  });
});

describe('get_deployment_state', () => {
  type ToolResult = { content?: Array<{ text?: string }>; isError?: boolean };
  type RegisteredTool = { handler: (args: Record<string, unknown>, extra: unknown) => Promise<ToolResult> };

  afterEach(() => vi.unstubAllGlobals());

  it('reads the device build from the backend as the caller and sends the token to no other source', async () => {
    const ingestUrl = `${API_BASE_URL}/api/health/ingest`;
    const fetchMock = stubFetch(ALL_IN_SYNC, { [ingestUrl]: ingestHealth([PREVIOUS_BUILD, DEVICE_BUILD]) });
    vi.stubGlobal('fetch', fetchMock);
    const server = new McpServer({ name: 'test', version: '0.0.0' });
    registerTools(server, undefined, undefined, undefined, true);
    const tool = (server as unknown as { _registeredTools: Record<string, RegisteredTool> })._registeredTools.get_deployment_state;

    const result = await runWithCaller({ token: 'ga', isGlobalAdmin: true }, () => tool.handler({}, { signal: new AbortController().signal }));

    expect(result.isError).toBeFalsy();
    const state = JSON.parse(result.content?.[0]?.text ?? '') as DeploymentState;
    expect(state.backendDeviceApi).toMatchObject({ drift: 'in-sync', live: { version: '1.5.1200', commit: 'abc1234' } });
    expect(state.partialErrors).toBeUndefined();
    const signedIn = fetchMock.mock.calls
      .map(([url, init]) => [String(url), new Headers((init as RequestInit | undefined)?.headers).get('authorization')])
      .filter(([, authorization]) => authorization !== null);
    expect(signedIn).toEqual([[ingestUrl, 'Bearer ga']]);
  });
});

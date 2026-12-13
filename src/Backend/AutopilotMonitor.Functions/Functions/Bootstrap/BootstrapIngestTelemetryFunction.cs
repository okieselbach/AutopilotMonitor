using AutopilotMonitor.Functions.Functions.Ingest;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Security;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;

namespace AutopilotMonitor.Functions.Functions.Bootstrap
{
    /// <summary>
    /// POST /api/bootstrap/telemetry — cert-free telemetry upload for pre-enrollment agents.
    /// Requires X-Bootstrap-Token header. Delegates to IngestTelemetryFunction.IngestAsync.
    /// </summary>
    public class BootstrapIngestTelemetryFunction
    {
        private readonly IngestTelemetryFunction _inner;

        public BootstrapIngestTelemetryFunction(IngestTelemetryFunction inner)
        {
            _inner = inner;
        }

        [Function("BootstrapIngestTelemetry")]
        public async Task<IngestEventsOutput> Run(
            [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "bootstrap/telemetry")] HttpRequestData req)
        {
            // Bootstrap-only: reject requests without a (non-empty) X-Bootstrap-Token before any
            // parsing. SecurityValidator enforces the same rule fail-closed for every
            // /api/bootstrap/* route; this is only the cheap early exit.
            if (SecurityValidator.GetBootstrapToken(req) == null)
            {
                return new IngestEventsOutput { HttpResponse = await req.UnauthorizedAsync("X-Bootstrap-Token header is required") };
            }

            return await _inner.IngestAsync(req);
        }
    }
}

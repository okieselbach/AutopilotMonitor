using AutopilotMonitor.Functions.Functions.Diagnostics;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Security;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;

namespace AutopilotMonitor.Functions.Functions.Bootstrap
{
    /// <summary>
    /// POST /api/bootstrap/upload-url — cert-free request for the diagnostics upload URL of a
    /// pre-enrollment agent. Requires X-Bootstrap-Token header. Delegates to
    /// GetDiagnosticsUploadUrlFunction.IssueUploadUrlAsync.
    /// </summary>
    public class BootstrapGetDiagnosticsUploadUrlFunction
    {
        private readonly GetDiagnosticsUploadUrlFunction _inner;

        public BootstrapGetDiagnosticsUploadUrlFunction(GetDiagnosticsUploadUrlFunction inner)
        {
            _inner = inner;
        }

        [Function("BootstrapGetDiagnosticsUploadUrl")]
        public async Task<HttpResponseData> Run(
            [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "bootstrap/upload-url")] HttpRequestData req)
        {
            // Bootstrap-only: reject requests without a (non-empty) X-Bootstrap-Token before any
            // parsing. SecurityValidator enforces the same rule fail-closed for every
            // /api/bootstrap/* route; this is only the cheap early exit.
            if (SecurityValidator.GetBootstrapToken(req) == null)
            {
                return await req.UnauthorizedAsync("X-Bootstrap-Token header is required");
            }

            return await _inner.IssueUploadUrlAsync(req);
        }
    }
}

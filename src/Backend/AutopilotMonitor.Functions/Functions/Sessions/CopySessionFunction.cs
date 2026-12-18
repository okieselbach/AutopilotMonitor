using System;
using System.Threading.Tasks;
using AutopilotMonitor.Functions.Functions.Raw;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Services.SessionCopy;
using AutopilotMonitor.Shared.Models;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging;

namespace AutopilotMonitor.Functions.Functions.Sessions
{
    /// <summary>
    /// <c>POST /api/global/sessions/{sessionId}/copy</c>: copies a finished session into a tenant under a new session
    /// id (<see cref="SessionCopyService"/>). Without <c>planToken</c> a dry run that writes nothing; with the token of
    /// a clean dry run and the same body, the copy. 200 for every planned, blocked, copied or already copied answer;
    /// 400 invalid body, 404 unknown session or target tenant, 409 open or locked session or a changed plan, 422 a
    /// source tenant that withdrew detection-improvement analysis, 500 a failed write (rolled back unless the message
    /// says otherwise). Global Admin only: catalog entry plus the in-body re-check, because a copy writes into any
    /// tenant.
    /// </summary>
    public class CopySessionFunction
    {
        private readonly ILogger<CopySessionFunction> _logger;
        private readonly SessionCopyService _copy;

        public CopySessionFunction(ILogger<CopySessionFunction> logger, SessionCopyService copy)
        {
            _logger = logger;
            _copy = copy;
        }

        [Function("CopySession")]
        public async Task<HttpResponseData> Run(
            [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "global/sessions/{sessionId}/copy")] HttpRequestData req,
            string sessionId,
            FunctionContext context)
        {
            if (await RawGlobalAdminGate.DenyUnlessGlobalAdminAsync(req, context) is { } denied)
                return denied;

            var read = await req.ReadAsync<SessionCopyRequest>();
            if (read.Error != null) return read.Error;

            try
            {
                var result = await _copy.CopyAsync(sessionId, read.Value!, TenantHelper.GetUserIdentifier(req), context.CancellationToken);
                return result.Response != null
                    ? await req.OkAsync(result.Response)
                    : await req.ErrorAsync(result.Status, result.ErrorCode!, result.Error!, result.Hint);
            }
            catch (Exception ex)
            {
                return await req.InternalServerErrorAsync(_logger, ex, $"CopySession session={sessionId}");
            }
        }
    }
}

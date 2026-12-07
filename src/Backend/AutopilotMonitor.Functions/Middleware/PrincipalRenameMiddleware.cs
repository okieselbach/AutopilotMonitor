using System.Security.Claims;
using AutopilotMonitor.Functions.Extensions;
using AutopilotMonitor.Functions.Security;
using AutopilotMonitor.Functions.Services.PrincipalRename;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Middleware;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace AutopilotMonitor.Functions.Middleware;

/// <summary>
/// Follows an Entra UPN change before roles resolve (D-456). It runs between the client-app binding and policy
/// enforcement, so the request that triggers a move already resolves its roles under the new UPN. Person tokens only,
/// and the identity is always the token's own (tid, oid), never the tenant a view-as request looks at.
/// <para>
/// The outcome per (tid, oid, UPN) and token is cached on this instance for five minutes, so an account that has nothing
/// to move, is braked or is refused costs no storage reads on its following requests (this step runs before the rate
/// limit), while its next token looks again at once: a move that waits for a newer token (D-462) or a brake it outlives
/// goes ahead on the first request that carries one. The cache only decides whether to look; the move itself always
/// reads fresh. What Microsoft Entra said about the names of a change the service remembers itself, per account and
/// name pair, so a new token never asks Entra again. A failure never fails the request: it is logged, the roles
/// resolve as stored, and the next attempt waits a minute. No answer from Entra is such a failure.
/// </para>
/// </summary>
public sealed class PrincipalRenameMiddleware : IFunctionsWorkerMiddleware
{
    internal static readonly TimeSpan OutcomeCacheDuration = TimeSpan.FromMinutes(5);
    internal static readonly TimeSpan FailureCacheDuration = TimeSpan.FromMinutes(1);

    private readonly IPrincipalRenameService _renames;
    private readonly IMemoryCache _cache;
    private readonly ILogger<PrincipalRenameMiddleware> _logger;

    public PrincipalRenameMiddleware(IPrincipalRenameService renames, IMemoryCache cache, ILogger<PrincipalRenameMiddleware> logger)
    {
        _renames = renames;
        _cache = cache;
        _logger = logger;
    }

    public async Task Invoke(FunctionContext context, FunctionExecutionDelegate next)
    {
        await FollowAsync(context.GetUser());
        await next(context);
    }

    internal async Task FollowAsync(ClaimsPrincipal? principal)
    {
        var caller = principal == null ? null : AdminIdentity.FromPrincipal(principal);
        if (caller == null || caller.IsApplication)
            return;

        var key = $"principal-rename:{caller.TenantId}:{caller.ObjectId}:{caller.Upn}:{caller.IssuedAtUtc?.Ticks}";
        if (_cache.TryGetValue(key, out _))
            return;
        try
        {
            var outcome = await _renames.FollowAsync(caller);
            _cache.Set(key, outcome, OutcomeCacheDuration);
        }
        catch (Exception ex)
        {
            _cache.Set(key, RenameOutcome.None, FailureCacheDuration);
            _logger.LogWarning(ex,
                "[PrincipalRename] Following a UPN change failed in tenant {TenantId}; the request continues with the roles as stored",
                caller.TenantId);
        }
    }
}

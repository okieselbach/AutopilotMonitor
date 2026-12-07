using AutopilotMonitor.Functions.Security;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Shared.DataAccess;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// Test stub for <see cref="AdminIdentityBindingService"/> — answers the identity-binding check with a
/// fixed verdict and records grant-time bindings in memory, without any storage dependency. Used wherever
/// a service under test consumes the binding check but the test's subject is something else (row/role
/// resolution, the entitlement gate, revoke enforcement). The binding logic itself is pinned by
/// <see cref="AdminIdentityBindingServiceTests"/>; the end-to-end authorization effect by
/// <see cref="AdminIdentityBindingAuthorizationTests"/>.
/// </summary>
internal sealed class StubAdminIdentityBindingService : AdminIdentityBindingService
{
    private readonly Func<AdminIdentity?, bool> _verdict;

    /// <summary>Every (upn, tenantId, objectId) passed to EnsureBoundAsync / RebindAsync, in call order.</summary>
    public List<(string Upn, string TenantId, string? ObjectId)> Bindings { get; } = new();

    /// <summary>The home tenant <see cref="GetAsync"/> answers per UPN: seeded by a test, or the latest bind / rebind.</summary>
    public Dictionary<string, string> BoundTenants { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The object id <see cref="GetAsync"/> answers per UPN, seeded by a test. A UPN without one is unpinned.</summary>
    public Dictionary<string, string> PinnedObjectIds { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>When set, <see cref="GetAsync"/> throws it (a storage failure on the binding read).</summary>
    public Exception? GetThrows { get; set; }

    /// <summary>How often <see cref="GetAsync"/> was called.</summary>
    public int GetCalls { get; private set; }

    public StubAdminIdentityBindingService(bool bound = true) : this(_ => bound)
    {
    }

    public StubAdminIdentityBindingService(Func<AdminIdentity?, bool> verdict)
        : base(Mock.Of<IAdminRepository>(), new MemoryCache(new MemoryCacheOptions()),
            NullLogger<AdminIdentityBindingService>.Instance)
    {
        _verdict = verdict;
    }

    /// <summary>Invoked at the start of every EnsureBoundAsync — observe call order or throw a conflict.</summary>
    public Action? OnEnsureBound { get; set; }

    /// <summary>
    /// The identities whose binding waits for a newer token (D-462): <see cref="CheckAsync"/> answers
    /// <see cref="IdentityBindingCheck.AwaitsFreshToken"/> for them and <see cref="AwaitsFreshTokenAsync"/> true. Nobody by default.
    /// </summary>
    public Func<AdminIdentity?, bool> AwaitsFreshTokenFor { get; set; } = _ => false;

    public override Task<IdentityBindingCheck> CheckAsync(AdminIdentity? identity)
        => Task.FromResult(AwaitsFreshTokenFor(identity) ? IdentityBindingCheck.AwaitsFreshToken
            : _verdict(identity) ? IdentityBindingCheck.Bound : IdentityBindingCheck.NotBound);

    public override Task<bool> AwaitsFreshTokenAsync(AdminIdentity? identity) => Task.FromResult(AwaitsFreshTokenFor(identity));

    /// <summary>The sign-in hint of every EnsureBoundAsync call, in call order.</summary>
    public List<SignInHint?> SignIns { get; } = new();

    public override Task<AdminIdentityBinding> EnsureBoundAsync(string upn, string tenantId, string? objectId, string boundBy,
        SignInHint? signIn = null)
    {
        OnEnsureBound?.Invoke();
        Bindings.Add((upn.ToLowerInvariant(), tenantId.ToLowerInvariant(), objectId?.ToLowerInvariant()));
        SignIns.Add(signIn);
        BoundTenants[upn] = tenantId.ToLowerInvariant();
        return Task.FromResult(new AdminIdentityBinding
        {
            Upn = upn.ToLowerInvariant(),
            TenantId = tenantId.ToLowerInvariant(),
            ObjectId = objectId?.ToLowerInvariant() ?? string.Empty,
            BoundBy = boundBy,
        });
    }

    /// <summary>
    /// Every UPN whose last role a removal path reported, in call order. The stub keeps its binding unless
    /// <see cref="ReleaseDeletesBinding"/> is set.
    /// </summary>
    public List<string> Released { get; } = new();

    /// <summary>A release deletes the binding, as the real service does once the UPN holds no cross-tenant row.</summary>
    public bool ReleaseDeletesBinding { get; set; }

    public override Task EnsureStillBoundAsync(string upn, string tenantId, string? objectId, string boundBy) => Task.CompletedTask;

    public override Task ReleaseIfUnusedAsync(string upn)
    {
        Released.Add(upn.ToLowerInvariant());
        if (ReleaseDeletesBinding)
            BoundTenants.Remove(upn);
        return Task.CompletedTask;
    }

    public override Task<AdminIdentityBinding> RebindAsync(string upn, string tenantId, string? objectId, string boundBy)
        => EnsureBoundAsync(upn, tenantId, objectId, boundBy);

    public override Task<AdminIdentityBinding?> GetAsync(string upn)
    {
        GetCalls++;
        if (GetThrows != null)
            throw GetThrows;
        return Task.FromResult(BoundTenants.TryGetValue(upn, out var tenantId)
            ? new AdminIdentityBinding
            {
                Upn = upn.ToLowerInvariant(),
                TenantId = tenantId,
                ObjectId = PinnedObjectIds.GetValueOrDefault(upn, string.Empty),
            }
            : null);
    }
}

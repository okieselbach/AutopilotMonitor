using System.Globalization;
using System.Security.Claims;
using AutopilotMonitor.Functions.Middleware;
using AutopilotMonitor.Functions.Security;
using AutopilotMonitor.Functions.Services.PrincipalRename;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace AutopilotMonitor.Functions.Tests.PrincipalRename;

public class PrincipalRenameMiddlewareTests
{
    private const string Tid = "11111111-0000-0000-0000-00000000000a";
    private const string Oid = "22222222-0000-0000-0000-00000000000a";
    private static readonly DateTimeOffset IssuedAt = new(2026, 12, 1, 9, 30, 0, TimeSpan.Zero);

    private sealed class RecordingRenames : IPrincipalRenameService
    {
        public List<(AdminIdentity Caller, DateTime? IssuedAt)> Calls { get; } = new();
        public Exception? Throw { get; set; }

        public Task<RenameOutcome> FollowAsync(AdminIdentity caller, DateTime? issuedAtUtc)
        {
            Calls.Add((caller, issuedAtUtc));
            return Throw != null ? Task.FromException<RenameOutcome>(Throw) : Task.FromResult(RenameOutcome.None);
        }

        public Task<int> RemoveStaleEvidenceAsync() => Task.FromResult(0);
    }

    private static ClaimsPrincipal Person(string upn = "Adm.Person@New.Example", string tid = Tid, bool withIat = true)
    {
        var claims = new List<Claim> { new("tid", tid), new("oid", Oid), new("upn", upn) };
        if (withIat)
            claims.Add(new Claim("iat", IssuedAt.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture), ClaimValueTypes.Integer64));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "Bearer"));
    }

    private static (PrincipalRenameMiddleware Sut, RecordingRenames Renames, MemoryCache Cache) Build()
    {
        var renames = new RecordingRenames();
        var cache = new MemoryCache(new MemoryCacheOptions());
        return (new PrincipalRenameMiddleware(renames, cache, NullLogger<PrincipalRenameMiddleware>.Instance), renames, cache);
    }

    [Fact]
    public async Task The_identity_is_the_token_s_own_with_its_issue_time()
    {
        // Under view-as the request context names the viewed tenant; the middleware only ever reads the token.
        var (sut, renames, _) = Build();

        await sut.FollowAsync(Person());

        var (caller, issuedAt) = Assert.Single(renames.Calls);
        Assert.Equal(new AdminIdentity("adm.person@new.example", Tid, Oid), caller);
        Assert.Equal(IssuedAt.UtcDateTime, issuedAt);
    }

    [Fact]
    public async Task The_outcome_is_cached_per_account_and_upn()
    {
        var (sut, renames, _) = Build();

        await sut.FollowAsync(Person());
        await sut.FollowAsync(Person());
        await sut.FollowAsync(Person("adm.person@other.example"));

        Assert.Equal(new[] { "adm.person@new.example", "adm.person@other.example" }, renames.Calls.Select(c => c.Caller.Upn));
    }

    [Fact]
    public async Task Application_tokens_and_requests_without_a_principal_are_left_alone()
    {
        var (sut, renames, _) = Build();
        var app = new ClaimsPrincipal(new ClaimsIdentity(new[]
        {
            new Claim("tid", Tid), new Claim("oid", Oid), new Claim("idtyp", "app"), new Claim("appid", "33333333-0000-0000-0000-000000000001"),
        }, "Bearer"));

        await sut.FollowAsync(null);
        await sut.FollowAsync(app);

        Assert.Empty(renames.Calls);
    }

    [Fact]
    public async Task A_failure_never_fails_the_request_and_is_retried_after_a_minute()
    {
        var (sut, renames, cache) = Build();
        renames.Throw = new InvalidOperationException("storage down");
        var context = new Mock<FunctionContext>();
        context.SetupGet(c => c.Items).Returns(new Dictionary<object, object> { ["ClaimsPrincipal"] = Person() });
        var nextCalled = false;

        await sut.Invoke(context.Object, _ => { nextCalled = true; return Task.CompletedTask; });
        await sut.Invoke(context.Object, _ => Task.CompletedTask);

        Assert.True(nextCalled);
        Assert.Single(renames.Calls);
        Assert.Equal(TimeSpan.FromMinutes(1), PrincipalRenameMiddleware.FailureCacheDuration);
        Assert.True(cache.TryGetValue($"principal-rename:{Tid}:{Oid}:adm.person@new.example", out _));
    }
}

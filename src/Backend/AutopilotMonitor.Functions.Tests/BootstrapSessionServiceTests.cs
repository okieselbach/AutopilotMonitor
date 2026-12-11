using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Functions.Services.Caching;
using AutopilotMonitor.Functions.Tests.Caching;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using Azure;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// What a process remembers about bootstrap tokens, and that a revocation is never outlived by a
/// remembered answer: not in the process that revoked, and not in one that hears of it through
/// the change signal (<see cref="BootstrapSessionService.RevalidateRememberedTokens"/>).
/// </summary>
public class BootstrapSessionServiceTests
{
    private const string TenantId = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";
    private const string Code = "abc234";
    private const string Token = "11111111-2222-3333-4444-555555555555";

    private static readonly CacheSignal Revoked = new(CacheSignalArea.BootstrapTokens, TenantId);

    private sealed class Rig
    {
        public Mock<IBootstrapRepository> Repo { get; } = new();
        public RecordingCacheSignals Signals { get; } = new();
        public BootstrapSessionService Service { get; }

        /// <summary>What storage answers for the token; null once it is revoked.</summary>
        public BootstrapSession? Stored { get; set; } = Valid();

        /// <summary>When set, the next storage read waits for it and answers with its result.</summary>
        public TaskCompletionSource<BootstrapSession?>? HeldRead { get; set; }

        public Exception? ReadFailure { get; set; }

        public int Reads { get; private set; }

        public Rig()
        {
            Repo.Setup(r => r.ValidateBootstrapTokenAsync(Token)).Returns(() =>
            {
                Reads++;
                if (ReadFailure != null)
                    return Task.FromException<BootstrapSession?>(ReadFailure);
                if (HeldRead is { } held)
                {
                    HeldRead = null;
                    return held.Task;
                }
                return Task.FromResult<BootstrapSession?>(Stored);
            });
            Service = new BootstrapSessionService(
                Repo.Object, NullLogger<BootstrapSessionService>.Instance, new MemoryCache(new MemoryCacheOptions()))
            {
                Signals = Signals,
            };
        }

        public Task<BootstrapSession?> ValidateAsync() => Service.ValidateTokenAsync(Token);
    }

    private static BootstrapSession Valid() => new()
    {
        TenantId = TenantId,
        ShortCode = Code,
        Token = Token,
        CreatedAt = DateTime.UtcNow.AddHours(-1),
        ExpiresAt = DateTime.UtcNow.AddHours(1),
        CreatedByUpn = "admin@contoso.com",
        Label = "",
    };

    // ── what is remembered ──────────────────────────────────────────────────

    [Fact]
    public async Task A_valid_token_is_asked_of_storage_once()
    {
        var rig = new Rig();

        Assert.NotNull(await rig.ValidateAsync());
        Assert.NotNull(await rig.ValidateAsync());

        Assert.Equal(1, rig.Reads);
    }

    [Fact]
    public async Task A_refused_token_is_asked_of_storage_once()
    {
        var rig = new Rig { Stored = null };

        Assert.Null(await rig.ValidateAsync());
        Assert.Null(await rig.ValidateAsync());

        Assert.Equal(1, rig.Reads);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task A_remembered_session_that_has_expired_or_is_revoked_is_not_served_from_memory(bool expired, bool revoked)
    {
        var rig = new Rig();
        rig.Stored!.ExpiresAt = expired ? DateTime.UtcNow.AddSeconds(-1) : rig.Stored.ExpiresAt;
        rig.Stored.IsRevoked = revoked;

        await rig.ValidateAsync();
        await rig.ValidateAsync();

        Assert.Equal(2, rig.Reads);
    }

    [Fact]
    public async Task A_storage_error_reaches_the_caller_and_is_not_remembered()
    {
        var rig = new Rig { ReadFailure = new RequestFailedException(503, "storage is away") };

        await Assert.ThrowsAsync<RequestFailedException>(rig.ValidateAsync);
        rig.ReadFailure = null;

        Assert.NotNull(await rig.ValidateAsync());
        Assert.Equal(2, rig.Reads);
    }

    // ── a revocation this process hears of ──────────────────────────────────

    [Fact]
    public async Task Without_word_of_a_revocation_the_remembered_token_is_still_served()
    {
        // The control of the next test: the window a revocation would stay unnoticed in.
        var rig = new Rig();
        await rig.ValidateAsync();
        rig.Stored = null;

        Assert.NotNull(await rig.ValidateAsync());
        Assert.Equal(1, rig.Reads);
    }

    [Fact]
    public async Task After_word_of_a_revocation_storage_decides_again_and_the_revoked_token_is_refused()
    {
        var rig = new Rig();
        await rig.ValidateAsync();
        rig.Stored = null;

        rig.Service.RevalidateRememberedTokens();

        Assert.Null(await rig.ValidateAsync());
        Assert.Equal(2, rig.Reads);
    }

    [Fact]
    public async Task After_word_of_a_revocation_a_token_that_is_still_valid_is_admitted_again()
    {
        // The signal names neither code nor token: every remembered token is asked again, and the
        // ones the revocation did not concern keep working.
        var rig = new Rig();
        await rig.ValidateAsync();

        rig.Service.RevalidateRememberedTokens();

        Assert.NotNull(await rig.ValidateAsync());
        Assert.NotNull(await rig.ValidateAsync());
        Assert.Equal(2, rig.Reads);
    }

    [Fact]
    public async Task A_read_that_was_running_when_the_revocation_was_heard_of_is_not_remembered()
    {
        var rig = new Rig();
        var held = new TaskCompletionSource<BootstrapSession?>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.HeldRead = held;

        // The read starts before the revocation is stored and sees the row as it was.
        var running = rig.ValidateAsync();
        rig.Stored = null;
        rig.Service.RevalidateRememberedTokens();
        held.SetResult(Valid());
        await running;

        Assert.Null(await rig.ValidateAsync());
        Assert.Equal(2, rig.Reads);
    }

    [Fact]
    public async Task A_storage_error_after_word_of_a_revocation_admits_nothing()
    {
        var rig = new Rig();
        await rig.ValidateAsync();
        rig.Service.RevalidateRememberedTokens();
        rig.ReadFailure = new RequestFailedException(503, "storage is away");

        // The remembered answer from before the revocation is not a fallback.
        await Assert.ThrowsAsync<RequestFailedException>(rig.ValidateAsync);
    }

    [Fact]
    public async Task Word_of_a_revocation_reports_whether_a_valid_token_was_remembered()
    {
        var rig = new Rig();
        Assert.False(rig.Service.RevalidateRememberedTokens());

        await rig.ValidateAsync();
        Assert.True(rig.Service.RevalidateRememberedTokens());

        // Nothing has been validated since.
        Assert.False(rig.Service.RevalidateRememberedTokens());

        rig.Stored = null;
        await rig.ValidateAsync();
        Assert.False(rig.Service.RevalidateRememberedTokens());
    }

    // ── a revocation this process makes ─────────────────────────────────────

    [Fact]
    public async Task A_revocation_is_stored_before_anybody_is_told()
    {
        var rig = new Rig();
        await rig.ValidateAsync();
        var stored = false;
        rig.Repo.Setup(r => r.RevokeBootstrapSessionAsync(TenantId, Code)).Returns(async () =>
        {
            // A request that arrives while the revocation is being stored.
            await rig.ValidateAsync();
            rig.Stored = null;
            stored = true;
            return true;
        });
        var storedAtTheSignal = false;
        rig.Signals.OnRaise = _ => storedAtTheSignal = stored;

        Assert.True(await rig.Service.RevokeAsync(TenantId, Code));

        // Told before it was stored, the request in between would have been remembered as valid again.
        Assert.Null(await rig.ValidateAsync());
        Assert.Equal(new[] { Revoked }, rig.Signals.Raised);
        Assert.True(storedAtTheSignal);
    }

    [Fact]
    public async Task A_revocation_that_changed_nothing_tells_nobody()
    {
        // An unknown code, or the code of another tenant.
        var rig = new Rig();
        await rig.ValidateAsync();
        rig.Repo.Setup(r => r.RevokeBootstrapSessionAsync(TenantId, Code)).ReturnsAsync(false);

        Assert.False(await rig.Service.RevokeAsync(TenantId, Code));

        Assert.Empty(rig.Signals.Raised);
        await rig.ValidateAsync();
        Assert.Equal(1, rig.Reads);
    }

    [Fact]
    public async Task A_revocation_that_throws_is_told_all_the_same()
    {
        // The repository writes two rows: the first may be stored when the second fails.
        var rig = new Rig();
        await rig.ValidateAsync();
        rig.Repo.Setup(r => r.RevokeBootstrapSessionAsync(TenantId, Code))
            .ThrowsAsync(new RequestFailedException(500, "second write failed"));
        rig.Stored = null;

        await Assert.ThrowsAsync<RequestFailedException>(() => rig.Service.RevokeAsync(TenantId, Code));

        Assert.Equal(new[] { Revoked }, rig.Signals.Raised);
        Assert.Null(await rig.ValidateAsync());
        Assert.Equal(2, rig.Reads);
    }
}

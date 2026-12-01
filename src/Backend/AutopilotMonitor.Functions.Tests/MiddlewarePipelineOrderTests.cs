using System.IO;
using AutopilotMonitor.Functions.Middleware;
using AutopilotMonitor.Functions.Services;
using Xunit;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// The catalog and <see cref="PolicyEnforcementMiddleware"/> are the authorization gate for every
/// HTTP route, and the raw table/log proxies rely on the <c>RequestContext</c> it resolves. Nothing
/// at runtime would notice if the registration in <c>Program.cs</c> were dropped or moved in front of
/// <see cref="AuthenticationMiddleware"/> (the policy step reads the principal the auth step stores) —
/// the routes would simply open up. This source scan pins the registration and its order, plus the one
/// service registration that ending delegated access depends on.
/// </summary>
public class MiddlewarePipelineOrderTests
{
    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(System.AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "AutopilotMonitor.sln")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        return dir!.FullName;
    }

    private static string ProgramSource() => File.ReadAllText(Path.Combine(
        RepoRoot(), "src", "Backend", "AutopilotMonitor.Functions", "Program.cs"));

    [Fact]
    public void Authentication_then_policy_enforcement_are_registered_in_that_order()
    {
        var src = ProgramSource();

        var auth = src.IndexOf($"UseMiddleware<{nameof(AuthenticationMiddleware)}>()", System.StringComparison.Ordinal);
        var policy = src.IndexOf($"UseMiddleware<{nameof(PolicyEnforcementMiddleware)}>()", System.StringComparison.Ordinal);
        var rateLimit = src.IndexOf($"UseMiddleware<{nameof(UserRateLimitMiddleware)}>()", System.StringComparison.Ordinal);

        Assert.True(auth >= 0, "AuthenticationMiddleware is not registered in Program.cs");
        Assert.True(policy >= 0, "PolicyEnforcementMiddleware is not registered in Program.cs");
        Assert.True(auth < policy, "PolicyEnforcementMiddleware must run AFTER AuthenticationMiddleware (it reads the stored principal)");
        Assert.True(rateLimit < 0 || policy < rateLimit, "UserRateLimitMiddleware keys off the RequestContext the policy step resolves");
    }

    [Fact]
    public void Client_app_binding_runs_between_authentication_and_policy_enforcement()
    {
        // It reads the principal the auth step stores and sets the cap marker the policy step resolves roles with.
        var src = ProgramSource();

        var auth = src.IndexOf($"UseMiddleware<{nameof(AuthenticationMiddleware)}>()", System.StringComparison.Ordinal);
        var binding = src.IndexOf($"UseMiddleware<{nameof(ClientAppBindingMiddleware)}>()", System.StringComparison.Ordinal);
        var policy = src.IndexOf($"UseMiddleware<{nameof(PolicyEnforcementMiddleware)}>()", System.StringComparison.Ordinal);

        Assert.True(binding >= 0, "ClientAppBindingMiddleware is not registered in Program.cs");
        Assert.True(auth < binding && binding < policy, "ClientAppBindingMiddleware must run after authentication and before policy enforcement");
        Assert.Equal(1, Count(src, $"UseMiddleware<{nameof(ClientAppBindingMiddleware)}>()"));
    }

    [Fact]
    public void Principal_rename_runs_after_the_client_app_binding_and_before_policy_enforcement()
    {
        // A UPN change moves the account's rows before roles resolve, so the triggering request already sees the new
        // UPN (D-456). After the binding: a foreign client the binding refuses never reaches it.
        var src = ProgramSource();

        var binding = src.IndexOf($"UseMiddleware<{nameof(ClientAppBindingMiddleware)}>()", System.StringComparison.Ordinal);
        var rename = src.IndexOf($"UseMiddleware<{nameof(PrincipalRenameMiddleware)}>()", System.StringComparison.Ordinal);
        var policy = src.IndexOf($"UseMiddleware<{nameof(PolicyEnforcementMiddleware)}>()", System.StringComparison.Ordinal);

        Assert.True(rename >= 0, "PrincipalRenameMiddleware is not registered in Program.cs");
        Assert.True(binding < rename && rename < policy, "PrincipalRenameMiddleware must run after the client-app binding and before policy enforcement");
        Assert.Equal(1, Count(src, $"UseMiddleware<{nameof(PrincipalRenameMiddleware)}>()"));
    }

    [Fact]
    public void Each_gate_middleware_is_registered_exactly_once()
    {
        var src = ProgramSource();

        Assert.Equal(1, Count(src, $"UseMiddleware<{nameof(AuthenticationMiddleware)}>()"));
        Assert.Equal(1, Count(src, $"UseMiddleware<{nameof(PolicyEnforcementMiddleware)}>()"));
    }

    [Fact]
    public void Correlation_id_is_stamped_before_every_middleware_that_can_answer_early()
    {
        // The agent treats a 401/403 as this backend's verdict only when it echoes the X-Correlation-ID
        // the agent sent (CorrelationIdMiddlewareTests). A step that answers before the stamp would
        // send an error the agent cannot attribute to this backend.
        var src = ProgramSource();

        var correlation = src.IndexOf($"UseMiddleware<{nameof(CorrelationIdMiddleware)}>()", System.StringComparison.Ordinal);
        Assert.True(correlation >= 0, "CorrelationIdMiddleware is not registered in Program.cs");
        Assert.Equal(1, Count(src, $"UseMiddleware<{nameof(CorrelationIdMiddleware)}>()"));

        foreach (var answering in new[]
                 {
                     nameof(GlobalExceptionMiddleware), nameof(AuthenticationMiddleware), nameof(ClientAppBindingMiddleware),
                     nameof(PolicyEnforcementMiddleware), nameof(UserRateLimitMiddleware), nameof(McpQuotaEnforcementMiddleware),
                 })
        {
            var at = src.IndexOf($"UseMiddleware<{answering}>()", System.StringComparison.Ordinal);
            Assert.True(at < 0 || correlation < at, $"CorrelationIdMiddleware must run before {answering}");
        }
    }

    [Fact]
    public void Self_service_assignee_rule_is_registered_as_the_delegation_service()
    {
        // Access Management (member remove/disable) and the GA group route take it by constructor; without the
        // registration every route of both classes fails to activate, and nothing checks DI before a request.
        var src = ProgramSource();

        Assert.Equal(1, Count(src,
            $"AddSingleton<{nameof(ISelfServiceAssignees)}>(sp => sp.GetRequiredService<{nameof(DelegationSelfService)}>())"));
    }

    private static int Count(string haystack, string needle)
    {
        var count = 0;
        for (var i = haystack.IndexOf(needle, System.StringComparison.Ordinal); i >= 0;
             i = haystack.IndexOf(needle, i + needle.Length, System.StringComparison.Ordinal))
            count++;
        return count;
    }
}

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AutopilotMonitor.Functions.Services.Offboarding;

namespace AutopilotMonitor.Functions.Tests.Offboarding;

/// <summary>
/// <see cref="IOffboardingReEnumerationGate"/> for tests: answers with a fixed blocker
/// (null = nothing in the way) or throws, and records every tenant it was asked for.
/// </summary>
internal sealed class StubReEnumerationGate : IOffboardingReEnumerationGate
{
    public string? Blocker { get; init; }
    public Exception? Throws { get; init; }
    public List<string> AskedFor { get; } = new();

    /// <summary>For paths that must not ask at all: asking fails the test.</summary>
    public static StubReEnumerationGate NotExpected() => new()
    {
        Throws = new InvalidOperationException("this path must not ask the re-enumeration gate"),
    };

    public Task<string?> FindBlockerAsync(string tenantId, CancellationToken ct = default)
    {
        AskedFor.Add(tenantId);
        return Throws != null ? Task.FromException<string?>(Throws) : Task.FromResult(Blocker);
    }
}

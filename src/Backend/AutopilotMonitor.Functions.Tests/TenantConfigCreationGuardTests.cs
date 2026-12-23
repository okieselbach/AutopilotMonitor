using System.Reflection;
using System.Text.RegularExpressions;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// A tenant configuration row says "this tenant is onboarded": the agent gate admits the tenant, the
/// tenant list shows it, and an offboarding stops when the row is no longer its tombstone. Reading
/// therefore never creates one. The first test covers every read of the service, also one added later;
/// the other two keep the insert and its callers to the known places.
/// </summary>
public class TenantConfigCreationGuardTests
{
    private const string TenantId = "11111111-1111-1111-1111-111111111111";

    /// <summary>The methods of the service that are meant to write; every other one is a read.</summary>
    private static readonly HashSet<string> Writers = new(StringComparer.Ordinal)
    {
        nameof(TenantConfigurationService.UpdateAsync),
        nameof(TenantConfigurationService.CreateOrUpdateAsync),
        nameof(TenantConfigurationService.TrySeedContactEmailAsync),
    };

    public static TheoryData<string> Reads()
    {
        var data = new TheoryData<string>();
        foreach (var method in ServiceMethods().Where(m => !Writers.Contains(m.Name)))
            data.Add(method.Name);
        return data;
    }

    private static IEnumerable<MethodInfo> ServiceMethods()
        => typeof(TenantConfigurationService)
            .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(m => (m.IsPublic || m.IsAssembly) && !m.IsSpecialName);

    [Theory]
    [MemberData(nameof(Reads))]
    public async Task A_read_of_a_tenant_without_a_row_writes_nothing(string name)
    {
        var repo = new Mock<IConfigRepository>();
        var store = repo.BackWithRow(null);
        repo.Setup(r => r.GetAllTenantConfigurationsAsync()).ReturnsAsync(new List<TenantConfiguration>());
        repo.Setup(r => r.GetTenantConfigurationsPageAsync(It.IsAny<int>(), It.IsAny<string?>()))
            .ReturnsAsync(new AutopilotMonitor.Shared.Pagination.RawPage<TenantConfiguration>(new List<TenantConfiguration>(), null));
        var service = new TenantConfigurationService(
            repo.Object, NullLogger<TenantConfigurationService>.Instance, new MemoryCache(new MemoryCacheOptions()));
        var method = ServiceMethods().Single(m => m.Name == name);

        var result = method.Invoke(service, method.GetParameters().Select(Argument).ToArray());
        if (result is Task task)
            await task;

        Assert.Null(store.Row);
        Assert.Empty(store.Writes);
        repo.VerifyNoTenantConfigWrite();
    }

    private static object? Argument(ParameterInfo parameter)
        => parameter.Name == "tenantId" ? TenantId
            : parameter.ParameterType == typeof(int) ? 10
            : parameter.ParameterType == typeof(string) ? null
            : throw new InvalidOperationException(
                $"{parameter.Member.Name}({parameter.Name}): give this argument a value here, or list the method as a writer.");

    [Fact]
    public void Only_the_write_path_of_the_service_inserts_a_row()
    {
        var calls = Calls(new Regex(@"\.\s*TryCreateTenantConfigurationAsync\s*\(", RegexOptions.Compiled));

        Assert.Equal(new[] { ("Services/TenantConfigurationService.cs", 1) }, calls);
    }

    /// <summary>
    /// Who may bring a tenant into being: the first login, and the offboarding with its tombstone.
    /// A new caller belongs here only when a person or a job onboards a tenant through it.
    /// </summary>
    [Fact]
    public void Only_the_first_login_and_the_offboarding_may_create_a_tenant()
    {
        var calls = Calls(new Regex(
            @"_(?:tenantConfigService|configService|tenantConfigurationService|tenantConfig)\s*\.\s*CreateOrUpdateAsync\s*\(", RegexOptions.Compiled));

        Assert.Equal(
            new[] { ("Functions/Admin/TenantOffboardFunction.cs", 1), ("Functions/Infrastructure/AuthFunction.cs", 1) }, calls);
    }

    private static (string File, int Calls)[] Calls(Regex call)
    {
        var root = TestRepository.Path("src", "Backend", "AutopilotMonitor.Functions");
        return Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
            .Select(path => (File: Path.GetRelativePath(root, path).Replace('\\', '/'), Path: path))
            .Where(f => !f.File.StartsWith("obj/", StringComparison.Ordinal) && !f.File.StartsWith("bin/", StringComparison.Ordinal))
            .Select(f => (f.File, Calls: call.Matches(File.ReadAllText(f.Path)).Count))
            .Where(f => f.Calls > 0)
            .OrderBy(f => f.File, StringComparer.Ordinal)
            .ToArray();
    }
}

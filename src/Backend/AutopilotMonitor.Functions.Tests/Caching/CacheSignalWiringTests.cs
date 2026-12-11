using System.Text.RegularExpressions;

namespace AutopilotMonitor.Functions.Tests.Caching;

/// <summary>
/// The three places the change signals are wired in outside their own classes. Each can be taken
/// out without a behaviour test failing, because every test hands a class its own signals: the
/// process would then signal into nothing, stop following the others, or keep its rows forever.
/// </summary>
public class CacheSignalWiringTests
{
    private static string Source(params string[] path)
        => File.ReadAllText(TestRepository.Path(new[] { "src", "Backend", "AutopilotMonitor.Functions" }.Concat(path).ToArray()));

    [Fact]
    public void Program_connects_the_signals_of_the_process_before_the_host_runs()
    {
        var src = Source("Program.cs");

        var built = src.IndexOf("var app = builder.Build();", StringComparison.Ordinal);
        var connected = src.IndexOf("CacheSignals.Process.Connect(", StringComparison.Ordinal);
        var runs = src.IndexOf("app.Run();", StringComparison.Ordinal);

        Assert.True(built >= 0, "builder.Build() not found in Program.cs");
        Assert.True(connected > built && connected < runs, "CacheSignals.Process.Connect is not between builder.Build() and app.Run()");
        // With the store of this process and the role of this app: the role is what a reader tells the apps apart by.
        Assert.Matches(
            new Regex(@"CacheSignals\.Process\.Connect\(\s*app\.Services\.GetRequiredService<[\w.]*\bICacheSignalStore>\(\),\s*backendRole,"),
            src);
    }

    [Fact]
    public void Both_roles_store_the_signals_and_follow_them()
    {
        var src = Source("Program.cs");

        // A top-level statement starts in the first column; a registration under a role condition does not.
        Assert.Matches(
            new Regex(@"^builder\.Services\.AddSingleton<\s*[\w.]*\bICacheSignalStore,\s*[\w.]*\bCacheSignalStore>\(\);", RegexOptions.Multiline), src);
        Assert.Matches(
            new Regex(@"^builder\.Services\.AddSingleton<[\w.]*\bCacheSignalHandlers>\(\);", RegexOptions.Multiline), src);
        Assert.Matches(
            new Regex(@"^builder\.Services\.AddHostedService<[\w.]*\bCacheSignalListener>\(\);", RegexOptions.Multiline), src);
        Assert.Single(Regex.Matches(src, @"AddHostedService<[^>]*\bCacheSignalListener\s*>"));
    }

    [Fact]
    public void The_maintenance_run_deletes_the_signals_that_have_outlived_their_day()
    {
        var src = Source("Services", "MaintenanceService.Aggregation.cs");

        Assert.Contains("_cacheSignalStore.DeleteOlderThanAsync(now - Caching.CacheSignalStore.RowLifetime)", src, StringComparison.Ordinal);
    }
}

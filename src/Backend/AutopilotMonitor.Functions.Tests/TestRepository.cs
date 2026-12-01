namespace AutopilotMonitor.Functions.Tests;

/// <summary>The repository checkout the tests run from; the source-text guards read files in it.</summary>
internal static class TestRepository
{
    /// <summary>The directory holding <c>AutopilotMonitor.sln</c>, found upwards from the test binaries.</summary>
    public static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(System.IO.Path.Combine(dir.FullName, "AutopilotMonitor.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("repository root (AutopilotMonitor.sln) not found");
    }

    /// <summary>A path in the repository, from the root.</summary>
    public static string Path(params string[] segments) => System.IO.Path.Combine(new[] { Root() }.Concat(segments).ToArray());
}

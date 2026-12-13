using System;
using System.IO;

namespace AutopilotMonitor.Agent.V2.Core.Tests.Harness
{
    /// <summary>
    /// Disposable per-test temp directory. Deleted on <see cref="Dispose"/> even if
    /// sub-files are still open (best-effort).
    /// </summary>
    public sealed class TempDirectory : IDisposable
    {
        public TempDirectory()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "apmon-v2-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public string File(string name) => System.IO.Path.Combine(Path, name);

        /// <summary>The text of every log file beneath this directory, also while a logger still writes to it.</summary>
        public string ReadLogs()
        {
            var text = new System.Text.StringBuilder();
            foreach (var file in Directory.EnumerateFiles(Path, "*.log", SearchOption.AllDirectories))
            {
                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var reader = new StreamReader(stream);
                text.AppendLine(reader.ReadToEnd());
            }
            return text.ToString();
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Path))
                {
                    Directory.Delete(Path, recursive: true);
                }
            }
            catch
            {
                // Best-effort cleanup — test-host may hold a handle on a file we tried to
                // write to. Not worth failing a test on cleanup.
            }
        }
    }
}

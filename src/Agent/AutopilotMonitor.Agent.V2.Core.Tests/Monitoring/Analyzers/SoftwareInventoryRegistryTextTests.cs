#nullable enable
using AutopilotMonitor.Agent.V2.Core.Monitoring.Telemetry.Analyzers;
using Xunit;

namespace AutopilotMonitor.Agent.V2.Core.Tests.Monitoring.Analyzers
{
    /// <summary>
    /// Uninstall-key strings are read the way Windows shows them: up to the first NUL. Installers
    /// that pad REG_SZ data with NULs otherwise leak them into the normalized vendor/name, which
    /// the backend turns into a table key. That name carries no remnant of an architecture note.
    /// </summary>
    public sealed class SoftwareInventoryRegistryTextTests
    {
        [Theory]
        [InlineData("Contoso Widget", "Contoso Widget")]
        [InlineData("Contoso Widget\0\0\0\0\0", "Contoso Widget")]
        [InlineData("Contoso\0stale buffer", "Contoso")]
        [InlineData("\0\0\0", "")]
        [InlineData("", "")]
        public void CutAtNul_KeepsTheTextBeforeTheFirstNul(string raw, string expected)
        {
            Assert.Equal(expected, SoftwareInventoryAnalyzer.CutAtNul(raw));
        }

        [Fact]
        public void CutAtNul_Null_StaysNull()
        {
            Assert.Null(SoftwareInventoryAnalyzer.CutAtNul(null!));
        }

        [Theory]
        [InlineData("7-Zip 24.08 (x64)", "7-zip")]
        [InlineData("7-Zip 24.08 (x64 edition)", "7-zip")]
        [InlineData("Notepad++ (64-bit x64)", "notepad++")]
        [InlineData("Mozilla Firefox (x64 en-US)", "mozilla firefox")]
        [InlineData("Contoso Reader - x64", "contoso reader")]
        [InlineData("Contoso Reader (x64 Beta)", "contoso reader (x64 beta)")] // names more than the architecture: kept whole
        [InlineData("Contoso Reader (de)", "contoso reader (de)")]
        [InlineData("Contoso Storage(server)", "contoso storage(server)")]
        public void NormalizeName_drops_an_architecture_parenthesis_whole_or_not_at_all(string displayName, string expected)
        {
            Assert.Equal(expected, SoftwareInventoryAnalyzer.NormalizeName(displayName));
        }
    }
}

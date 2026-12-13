using System;
using System.Collections.Generic;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using AutopilotMonitor.Agent.V2.Core.Logging;
using AutopilotMonitor.Agent.V2.Core.Security;
using AutopilotMonitor.Agent.V2.Core.Tests.Harness;
using AutopilotMonitor.Agent.V2.Core.Tests.Transport;
using Xunit;

namespace AutopilotMonitor.Agent.V2.Core.Tests.Security
{
    /// <summary>
    /// <see cref="CertificateHandoffWatcher"/>: beside a run with a bootstrap token it waits for
    /// the MDM certificate and asks the backend. Only a yes of the backend takes the token off
    /// the disk, and only a token that is gone restarts the agent.
    /// </summary>
    public sealed class CertificateHandoffWatcherTests : IDisposable
    {
        // Written out: a device whose network gives no verdict asks the backend at this rate
        // for the rest of its run.
        private static readonly TimeSpan OneMinute = TimeSpan.FromMinutes(1);

        private readonly TempDirectory _tmp = new TempDirectory();
        private readonly X509Certificate2 _certificate = ServerCertificateObserverTests.SelfSigned("CN=Example Device");
        private readonly CancellationTokenSource _runEnded = new CancellationTokenSource();
        private readonly List<string> _steps = new List<string>();
        private readonly List<TimeSpan> _pauses = new List<TimeSpan>();
        private readonly Queue<CertificateHandoffVerdict> _verdicts = new Queue<CertificateHandoffVerdict>();
        private readonly AgentLogger _logger;
        private bool _tokenComesOff = true;

        public CertificateHandoffWatcherTests()
        {
            _logger = new AgentLogger(_tmp.Path, AgentLogLevel.Info);
        }

        public void Dispose()
        {
            _runEnded.Dispose();
            _certificate.Dispose();
            _tmp.Dispose();
        }

        private CertificateHandoffWatcher Watcher(
            Func<CancellationToken, Task<X509Certificate2?>>? waitForCertificate = null,
            Func<X509Certificate2, Task<CertificateHandoffVerdict>>? askBackend = null,
            Func<TimeSpan, CancellationToken, Task>? pause = null) =>
            new CertificateHandoffWatcher(
                waitForCertificate ?? (_ =>
                {
                    _steps.Add("wait");
                    return Task.FromResult<X509Certificate2?>(_certificate);
                }),
                askBackend ?? (certificate =>
                {
                    _steps.Add("ask");
                    Assert.Same(_certificate, certificate);
                    return Task.FromResult(_verdicts.Dequeue());
                }),
                removeToken: () =>
                {
                    _steps.Add("remove");
                    return _tokenComesOff;
                },
                restart: () => _steps.Add("restart"),
                logger: _logger,
                pause: pause ?? ((time, _) =>
                {
                    _steps.Add("pause");
                    _pauses.Add(time);
                    return Task.CompletedTask;
                }));

        [Fact]
        public async Task A_yes_of_the_backend_takes_the_token_off_the_disk_and_then_restarts()
        {
            _verdicts.Enqueue(CertificateHandoffVerdict.Accepted);

            await Watcher().RunAsync(askedAtStart: false, _runEnded.Token);

            Assert.Equal(new[] { "wait", "ask", "remove", "restart" }, _steps);
            Assert.Contains(
                "[INFO] Certificate handoff: bootstrap token removed. Restarting the agent to go on with the certificate.",
                _tmp.ReadLogs());
        }

        [Fact]
        public async Task A_token_that_stays_on_the_disk_keeps_the_run_from_restarting()
        {
            _verdicts.Enqueue(CertificateHandoffVerdict.Accepted);
            _tokenComesOff = false;

            await Watcher().RunAsync(askedAtStart: false, _runEnded.Token);

            Assert.Equal(new[] { "wait", "ask", "remove" }, _steps);
            Assert.Contains(
                "[WARN] Certificate handoff: the bootstrap token is still on the disk. This run keeps it; the next start asks again.",
                _tmp.ReadLogs());
        }

        [Fact]
        public async Task A_no_of_the_backend_ends_the_watch_and_changes_nothing()
        {
            _verdicts.Enqueue(CertificateHandoffVerdict.Refused);

            await Watcher().RunAsync(askedAtStart: false, _runEnded.Token);

            Assert.Equal(new[] { "wait", "ask" }, _steps);
            Assert.Contains("[INFO] Certificate handoff: this run keeps the bootstrap token.", _tmp.ReadLogs());
        }

        [Fact]
        public async Task Without_a_verdict_the_watcher_pauses_and_asks_again()
        {
            _verdicts.Enqueue(CertificateHandoffVerdict.NoVerdict);
            _verdicts.Enqueue(CertificateHandoffVerdict.NoVerdict);
            _verdicts.Enqueue(CertificateHandoffVerdict.Accepted);

            await Watcher().RunAsync(askedAtStart: false, _runEnded.Token);

            Assert.Equal(new[] { "wait", "ask", "pause", "ask", "pause", "ask", "remove", "restart" }, _steps);
            Assert.Equal(new[] { OneMinute, OneMinute }, _pauses);
        }

        [Fact]
        public async Task A_start_that_asked_already_makes_the_first_question_wait()
        {
            _verdicts.Enqueue(CertificateHandoffVerdict.Accepted);

            await Watcher().RunAsync(askedAtStart: true, _runEnded.Token);

            Assert.Equal(new[] { "wait", "pause", "ask", "remove", "restart" }, _steps);
            Assert.Equal(new[] { OneMinute }, _pauses);
        }

        [Fact]
        public async Task A_run_that_ends_before_the_certificate_arrives_asks_nothing()
        {
            var watcher = Watcher(waitForCertificate: _ =>
            {
                _steps.Add("wait");
                return Task.FromResult<X509Certificate2?>(null);
            });

            await watcher.RunAsync(askedAtStart: true, _runEnded.Token);

            Assert.Equal(new[] { "wait" }, _steps);
        }

        [Theory]
        [InlineData(CertificateHandoffVerdict.Accepted)]
        [InlineData(CertificateHandoffVerdict.Refused)]
        [InlineData(CertificateHandoffVerdict.NoVerdict)]
        public async Task A_run_that_ends_during_the_question_changes_nothing(CertificateHandoffVerdict verdict)
        {
            var watcher = Watcher(askBackend: _ =>
            {
                _steps.Add("ask");
                _runEnded.Cancel();
                return Task.FromResult(verdict);
            });

            await watcher.RunAsync(askedAtStart: false, _runEnded.Token);

            Assert.Equal(new[] { "wait", "ask" }, _steps);
            Assert.DoesNotContain("Certificate handoff:", _tmp.ReadLogs());
        }

        [Fact]
        public async Task A_run_that_ends_during_the_pause_ends_the_watch_quietly()
        {
            _verdicts.Enqueue(CertificateHandoffVerdict.NoVerdict);
            var watcher = Watcher(pause: (_, runEnded) =>
            {
                _steps.Add("pause");
                _runEnded.Cancel();
                return Task.FromCanceled(runEnded);
            });

            await watcher.RunAsync(askedAtStart: false, _runEnded.Token);

            Assert.Equal(new[] { "wait", "ask", "pause" }, _steps);
            Assert.DoesNotContain("[WARN]", _tmp.ReadLogs());
        }

        [Fact]
        public async Task The_pause_between_two_questions_ends_with_the_run()
        {
            // The watcher's own pause, not the seam: a pause that ignored the end of the run
            // would hold this test for the whole retry pause.
            var watcher = new CertificateHandoffWatcher(
                waitForCertificate: _ => Task.FromResult<X509Certificate2?>(_certificate),
                askBackend: _ =>
                {
                    _steps.Add("ask");
                    _runEnded.CancelAfter(TimeSpan.FromMilliseconds(50));
                    return Task.FromResult(CertificateHandoffVerdict.NoVerdict);
                },
                removeToken: () => true,
                restart: () => _steps.Add("restart"),
                logger: _logger);

            var run = watcher.RunAsync(askedAtStart: false, _runEnded.Token);
            var first = await Task.WhenAny(run, Task.Delay(HostAnswers.SafetyNet));

            Assert.Same(run, first);
            Assert.Equal(new[] { "ask" }, _steps);
        }

        [Fact]
        public async Task A_question_that_throws_ends_the_watch_with_a_warning()
        {
            var watcher = Watcher(askBackend: _ => throw new InvalidOperationException("no answer today"));

            await watcher.RunAsync(askedAtStart: false, _runEnded.Token);

            Assert.Equal(new[] { "wait" }, _steps);
            Assert.Contains(
                "[WARN] Certificate handoff: stopped (InvalidOperationException: no answer today). This run goes on with the bootstrap token.",
                _tmp.ReadLogs());
        }
    }
}

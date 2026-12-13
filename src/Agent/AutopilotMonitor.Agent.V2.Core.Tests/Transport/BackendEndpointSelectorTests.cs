#nullable enable
using System;
using System.Collections.Generic;
using System.Net.Security;
using AutopilotMonitor.Agent.V2.Core.Tests.Harness;
using AutopilotMonitor.Agent.V2.Core.Transport;
using Xunit;

namespace AutopilotMonitor.Agent.V2.Core.Tests.Transport
{
    /// <summary>
    /// <see cref="BackendEndpointSelector"/>: one address per process, chosen once at start and
    /// moved at most once afterwards, from the preferred to the fallback address and never back.
    /// </summary>
    public sealed class BackendEndpointSelectorTests
    {
        private const string Preferred = "https://device.example";
        private const string Fallback = "https://legacy.example";
        private static readonly DateTime Start = new DateTime(2026, 1, 1, 8, 0, 0, DateTimeKind.Utc);

        private static BackendEndpointSelector TwoAddresses(VirtualClock? clock = null) =>
            new BackendEndpointSelector(Preferred, Fallback, clock ?? new VirtualClock(Start));

        /// <summary>Two addresses, the choice made for the preferred one: the state of a running agent.</summary>
        private static BackendEndpointSelector Running(VirtualClock clock)
        {
            var selector = TwoAddresses(clock);
            selector.SettleOnPreferred();
            return selector;
        }

        // ------------------------------------------------------------ construction

        [Fact]
        public void A_single_address_is_settled_from_the_start()
        {
            var selector = new BackendEndpointSelector(Preferred);

            Assert.Equal(Preferred, selector.Current);
            Assert.Null(selector.FallbackBaseUrl);
            Assert.False(selector.AwaitsStartDecision);
            Assert.Null(selector.Fallback);
        }

        [Fact]
        public void Two_addresses_start_on_the_preferred_one_and_await_the_decision()
        {
            var selector = TwoAddresses();

            Assert.Equal(Preferred, selector.Current);
            Assert.Equal(Preferred, selector.Preferred);
            Assert.Equal(Fallback, selector.FallbackBaseUrl);
            Assert.True(selector.AwaitsStartDecision);
            Assert.Null(selector.Fallback);
        }

        [Theory]
        [InlineData("https://device.example")]
        [InlineData("https://DEVICE.example/")]
        [InlineData("")]
        [InlineData(null)]
        public void A_fallback_that_adds_no_second_address_leaves_a_single_address(string? fallback)
        {
            var selector = new BackendEndpointSelector(Preferred, fallback);

            Assert.Null(selector.FallbackBaseUrl);
            Assert.False(selector.AwaitsStartDecision);
        }

        [Fact]
        public void Addresses_lose_their_trailing_slash()
        {
            var selector = new BackendEndpointSelector("https://device.example/", "https://legacy.example//");

            Assert.Equal("https://device.example", selector.Current);
            Assert.Equal("https://legacy.example", selector.FallbackBaseUrl);
        }

        [Theory]
        [InlineData("")]
        [InlineData(null)]
        public void A_missing_preferred_address_is_refused(string? preferred)
        {
            Assert.Throws<ArgumentException>(() => new BackendEndpointSelector(preferred!, Fallback));
        }

        // ------------------------------------------------------------ the choice at start

        [Fact]
        public void Settling_on_the_preferred_address_records_no_fallback()
        {
            var selector = TwoAddresses();

            selector.SettleOnPreferred();

            Assert.Equal(Preferred, selector.Current);
            Assert.False(selector.AwaitsStartDecision);
            Assert.Null(selector.Fallback);
        }

        [Fact]
        public void Settling_on_the_fallback_address_records_why_and_when()
        {
            var clock = new VirtualClock(Start);
            var selector = TwoAddresses(clock);
            clock.Advance(TimeSpan.FromSeconds(7));

            var settled = selector.SettleOnFallback("dns", "name not resolved");

            Assert.True(settled);
            Assert.Equal(Fallback, selector.Current);
            Assert.False(selector.AwaitsStartDecision);
            var fallback = selector.Fallback!;
            Assert.Equal("dns", fallback.Reason);
            Assert.Equal("startup", fallback.Phase);
            Assert.Equal("name not resolved", fallback.Detail);
            Assert.Equal(Start.AddSeconds(7), fallback.AtUtc);
        }

        [Fact]
        public void The_choice_at_start_is_made_once()
        {
            var selector = TwoAddresses();
            selector.SettleOnPreferred();

            Assert.False(selector.SettleOnFallback("dns", null));
            Assert.False(selector.SettleUnreachable());

            Assert.Equal(Preferred, selector.Current);
            Assert.Null(selector.Fallback);
        }

        [Fact]
        public void A_later_settle_on_the_preferred_address_does_not_undo_the_fallback()
        {
            var selector = TwoAddresses();
            selector.SettleOnFallback("tls", null);

            selector.SettleOnPreferred();

            Assert.Equal(Fallback, selector.Current);
            Assert.Equal("tls", selector.Fallback!.Reason);
        }

        [Fact]
        public void Unreachable_settles_on_the_fallback_address_and_names_the_last_failed_round()
        {
            var selector = TwoAddresses();
            selector.RememberFailedStartRound("timeout", "connect");
            selector.RememberFailedStartRound("dns", "dns");

            var settled = selector.SettleUnreachable();

            Assert.True(settled);
            Assert.Equal(Fallback, selector.Current);
            var fallback = selector.Fallback!;
            Assert.Equal("unreachable", fallback.Reason);
            Assert.Equal("startup", fallback.Phase);
            Assert.Equal("preferred: dns; fallback: dns", fallback.Detail);
        }

        [Fact]
        public void Unreachable_without_a_recorded_round_has_no_detail()
        {
            var selector = TwoAddresses();

            Assert.True(selector.SettleUnreachable());
            Assert.Null(selector.Fallback!.Detail);
        }

        [Fact]
        public void Unreachable_changes_nothing_for_a_single_address()
        {
            var selector = new BackendEndpointSelector(Preferred);

            Assert.False(selector.SettleUnreachable());
            Assert.Equal(Preferred, selector.Current);
            Assert.Null(selector.Fallback);
        }

        // ------------------------------------------------------------ a running agent

        [Fact]
        public void Before_the_choice_at_start_no_failure_offers_the_fallback()
        {
            var clock = new VirtualClock(Start);
            var selector = TwoAddresses(clock);

            Assert.False(selector.CanFallBackFrom(Preferred));
            Assert.Null(selector.NoteNoBackendAnswer(Preferred));
            clock.Advance(TimeSpan.FromMinutes(5));
            Assert.Null(selector.NoteNoBackendAnswer(Preferred));
            Assert.Equal(Preferred, selector.Current);
        }

        [Fact]
        public void The_fallback_is_offered_after_two_failures_that_span_twenty_seconds()
        {
            var clock = new VirtualClock(Start);
            var selector = Running(clock);

            Assert.True(selector.CanFallBackFrom(Preferred));
            Assert.Null(selector.NoteNoBackendAnswer(Preferred));          // 1st, t = 0
            clock.Advance(TimeSpan.FromSeconds(19));
            Assert.Null(selector.NoteNoBackendAnswer(Preferred));          // 2nd, t = 19 s: too young
            clock.Advance(TimeSpan.FromSeconds(1));
            Assert.Equal(Fallback, selector.NoteNoBackendAnswer(Preferred)); // 3rd, t = 20 s

            // Offering is not switching: the caller has to prove the fallback address first.
            Assert.Equal(Preferred, selector.Current);
            Assert.Null(selector.Fallback);
        }

        [Fact]
        public void A_first_failure_does_not_offer_the_fallback_however_long_the_run_has_lasted()
        {
            var clock = new VirtualClock(Start);
            var selector = Running(clock);
            clock.Advance(TimeSpan.FromHours(1));

            Assert.Null(selector.NoteNoBackendAnswer(Preferred));
        }

        [Fact]
        public void Many_failures_within_twenty_seconds_do_not_offer_the_fallback()
        {
            var clock = new VirtualClock(Start);
            var selector = Running(clock);

            for (var i = 0; i < 10; i++)
            {
                Assert.Null(selector.NoteNoBackendAnswer(Preferred));
                clock.Advance(TimeSpan.FromSeconds(1.9));
            }
        }

        [Fact]
        public void An_answer_of_the_backend_ends_the_streak()
        {
            var clock = new VirtualClock(Start);
            var selector = Running(clock);
            selector.NoteNoBackendAnswer(Preferred);
            clock.Advance(TimeSpan.FromSeconds(30));

            selector.NoteBackendAnswer(Preferred);

            Assert.Null(selector.NoteNoBackendAnswer(Preferred));   // first of a new streak
            clock.Advance(TimeSpan.FromSeconds(19));
            Assert.Null(selector.NoteNoBackendAnswer(Preferred));   // the new streak is 19 s old
        }

        [Fact]
        public void An_answer_at_another_address_does_not_end_the_streak()
        {
            var clock = new VirtualClock(Start);
            var selector = Running(clock);
            selector.NoteNoBackendAnswer(Preferred);
            clock.Advance(TimeSpan.FromSeconds(20));

            selector.NoteBackendAnswer(Fallback);

            Assert.Equal(Fallback, selector.NoteNoBackendAnswer(Preferred));
        }

        [Fact]
        public void After_a_try_the_next_one_is_offered_twenty_seconds_later()
        {
            var clock = new VirtualClock(Start);
            var selector = Running(clock);
            selector.NoteNoBackendAnswer(Preferred);                             // t = 0
            clock.Advance(TimeSpan.FromSeconds(20));
            Assert.Equal(Fallback, selector.NoteNoBackendAnswer(Preferred));     // t = 20 s: the try, which fails

            clock.Advance(TimeSpan.FromSeconds(19));
            Assert.Null(selector.NoteNoBackendAnswer(Preferred));                // t = 39 s
            clock.Advance(TimeSpan.FromSeconds(1));
            Assert.Equal(Fallback, selector.NoteNoBackendAnswer(Preferred));     // t = 40 s
            Assert.Equal(Preferred, selector.Current);
        }

        [Fact]
        public void An_answer_of_the_backend_after_a_failed_try_ends_the_outage()
        {
            var clock = new VirtualClock(Start);
            var selector = Running(clock);
            selector.NoteNoBackendAnswer(Preferred);
            clock.Advance(TimeSpan.FromSeconds(20));
            Assert.Equal(Fallback, selector.NoteNoBackendAnswer(Preferred));     // the try, which fails

            clock.Advance(TimeSpan.FromSeconds(30));
            selector.NoteBackendAnswer(Preferred);

            Assert.Null(selector.NoteNoBackendAnswer(Preferred));                // first call of a new outage
            clock.Advance(TimeSpan.FromSeconds(19));
            Assert.Null(selector.NoteNoBackendAnswer(Preferred));
            clock.Advance(TimeSpan.FromSeconds(1));
            Assert.Equal(Fallback, selector.NoteNoBackendAnswer(Preferred));
        }

        [Fact]
        public void The_move_happens_once_and_is_announced_once()
        {
            var clock = new VirtualClock(Start);
            var selector = Running(clock);
            var announced = new List<EndpointFallback>();
            selector.SwitchedMidRun += announced.Add;
            clock.Advance(TimeSpan.FromMinutes(3));

            Assert.True(selector.SwitchToFallbackMidRun("connect", "connection reset"));
            Assert.True(selector.SwitchToFallbackMidRun("timeout", "second caller"));

            Assert.Equal(Fallback, selector.Current);
            var fallback = Assert.Single(announced);
            Assert.Same(fallback, selector.Fallback);
            Assert.Equal("connect", fallback.Reason);
            Assert.Equal("mid_run", fallback.Phase);
            Assert.Equal("connection reset", fallback.Detail);
            Assert.Equal(Start.AddMinutes(3), fallback.AtUtc);
        }

        [Fact]
        public void After_the_move_nothing_leads_back()
        {
            var clock = new VirtualClock(Start);
            var selector = Running(clock);
            selector.SwitchToFallbackMidRun("connect", null);

            Assert.False(selector.CanFallBackFrom(Preferred));
            Assert.False(selector.CanFallBackFrom(Fallback));
            for (var i = 0; i < 5; i++)
            {
                Assert.Null(selector.NoteNoBackendAnswer(Fallback));
                Assert.Null(selector.NoteNoBackendAnswer(Preferred));
                clock.Advance(TimeSpan.FromSeconds(30));
            }
            Assert.Equal(Fallback, selector.Current);
        }

        [Fact]
        public void A_listener_that_throws_does_not_undo_the_move()
        {
            var selector = Running(new VirtualClock(Start));
            selector.SwitchedMidRun += _ => throw new InvalidOperationException("listener");

            Assert.True(selector.SwitchToFallbackMidRun("connect", null));
            Assert.Equal(Fallback, selector.Current);
        }

        [Fact]
        public void A_single_address_never_moves()
        {
            var clock = new VirtualClock(Start);
            var selector = new BackendEndpointSelector(Preferred, null, clock);

            Assert.False(selector.CanFallBackFrom(Preferred));
            selector.NoteNoBackendAnswer(Preferred);
            clock.Advance(TimeSpan.FromMinutes(1));
            Assert.Null(selector.NoteNoBackendAnswer(Preferred));
            Assert.False(selector.SwitchToFallbackMidRun("connect", null));
            Assert.Equal(Preferred, selector.Current);
        }

        // ------------------------------------------------------------ an address named by the config

        [Fact]
        public void A_target_replaces_the_address_and_ends_the_fallback_rules()
        {
            var clock = new VirtualClock(Start);
            var selector = TwoAddresses(clock);
            selector.SettleOnFallback("dns", null);

            selector.UseTarget("https://target.example/");

            Assert.Equal("https://target.example", selector.Current);
            Assert.False(selector.AwaitsStartDecision);
            Assert.Null(selector.Fallback);
            Assert.False(selector.CanFallBackFrom("https://target.example"));
            selector.NoteNoBackendAnswer("https://target.example");
            clock.Advance(TimeSpan.FromMinutes(1));
            Assert.Null(selector.NoteNoBackendAnswer("https://target.example"));
            Assert.False(selector.SwitchToFallbackMidRun("connect", null));
            Assert.Equal("https://target.example", selector.Current);
        }

        [Fact]
        public void A_target_that_is_the_fallback_address_the_run_stands_on_keeps_the_record()
        {
            var selector = TwoAddresses();
            selector.SettleOnFallback("dns", "name not resolved");

            selector.UseTarget(Fallback + "/");

            Assert.Equal(Fallback, selector.Current);
            Assert.Equal("dns", selector.Fallback!.Reason);
        }

        [Fact]
        public void A_target_sends_a_run_on_the_preferred_address_away_without_a_fallback_record()
        {
            var selector = TwoAddresses();
            selector.SettleOnPreferred();

            selector.UseTarget(Fallback);

            Assert.Equal(Fallback, selector.Current);
            Assert.Null(selector.Fallback);
        }

        [Fact]
        public void A_target_that_is_the_preferred_address_ends_an_outage_there()
        {
            var clock = new VirtualClock(Start);
            var selector = Running(clock);
            selector.NoteNoBackendAnswer(Preferred);
            clock.Advance(TimeSpan.FromSeconds(30));

            selector.UseTarget(Preferred);   // it answered, or it would not have become the target

            Assert.Null(selector.NoteNoBackendAnswer(Preferred));
        }

        // ------------------------------------------------------------ hearing about the fallback

        [Fact]
        public void A_listener_hears_at_once_about_a_fallback_at_start()
        {
            var selector = TwoAddresses();
            selector.SettleOnFallback("dns", "no such host");
            var heard = new List<EndpointFallback>();

            selector.NotifyFallback(heard.Add);

            Assert.Same(selector.Fallback, Assert.Single(heard));
        }

        [Fact]
        public void A_listener_hears_at_once_about_a_move_that_already_happened()
        {
            var selector = Running(new VirtualClock(Start));
            selector.SwitchToFallbackMidRun("connect", null);
            var heard = new List<EndpointFallback>();

            selector.NotifyFallback(heard.Add);

            Assert.Same(selector.Fallback, Assert.Single(heard));
        }

        [Fact]
        public void A_listener_on_the_preferred_address_hears_nothing_until_the_run_moves_and_then_once()
        {
            var selector = Running(new VirtualClock(Start));
            var heard = new List<EndpointFallback>();

            selector.NotifyFallback(heard.Add);
            Assert.Empty(heard);

            selector.SwitchToFallbackMidRun("timeout", null);
            selector.SwitchToFallbackMidRun("timeout", "second caller");

            Assert.Same(selector.Fallback, Assert.Single(heard));
        }

        // ------------------------------------------------------------ the fallback of an address

        [Fact]
        public void The_fallback_of_the_preferred_address_is_known_before_and_after_the_choice()
        {
            var selector = TwoAddresses();

            Assert.Equal(Fallback, selector.FallbackFor(Preferred));
            Assert.Equal(Fallback, selector.FallbackFor("https://DEVICE.example/"));
            selector.SettleOnPreferred();
            Assert.Equal(Fallback, selector.FallbackFor(Preferred));
        }

        [Fact]
        public void No_address_but_the_preferred_one_has_a_fallback()
        {
            var selector = TwoAddresses();

            Assert.Null(selector.FallbackFor(Fallback));
            Assert.Null(selector.FallbackFor("https://other.example"));
            Assert.Null(new BackendEndpointSelector(Preferred).FallbackFor(Preferred));
        }

        // ------------------------------------------------------------ the issuer the preferred address presented

        /// <summary>Two addresses and an observer that saw a certificate at each of them.</summary>
        private static (BackendEndpointSelector Selector, ServerCertificateObserver Observer) TwoAddressesSeen()
        {
            var observer = new ServerCertificateObserver();
            using (var inspecting = ServerCertificateObserverTests.SelfSigned("CN=Example Inspection CA"))
            using (var backend = ServerCertificateObserverTests.SelfSigned("CN=Example Backend CA"))
            {
                observer.Validate("device.example", inspecting, null, SslPolicyErrors.RemoteCertificateChainErrors);
                observer.Validate("legacy.example", backend, null, SslPolicyErrors.None);
            }
            return (new BackendEndpointSelector(Preferred, Fallback, new VirtualClock(Start), observer), observer);
        }

        [Fact]
        public void A_fallback_at_start_names_the_issuer_the_preferred_address_presented()
        {
            var (selector, _) = TwoAddressesSeen();

            selector.SettleOnFallback("server_certificate", "TLS trust failure");

            Assert.Equal("CN=Example Inspection CA", selector.Fallback!.ServerCertIssuer);
        }

        [Fact]
        public void A_move_names_the_issuer_the_preferred_address_presented_last()
        {
            var (selector, observer) = TwoAddressesSeen();
            selector.SettleOnPreferred();
            using (var later = ServerCertificateObserverTests.SelfSigned("CN=Example Later CA"))
                observer.Validate("device.example", later, null, SslPolicyErrors.None);

            selector.SwitchToFallbackMidRun("client_certificate_not_received", "http 403");

            Assert.Equal("CN=Example Later CA", selector.Fallback!.ServerCertIssuer);
        }

        [Fact]
        public void A_fallback_names_no_issuer_when_only_the_fallback_address_presented_a_certificate()
        {
            var observer = new ServerCertificateObserver();
            using (var backend = ServerCertificateObserverTests.SelfSigned("CN=Example Backend CA"))
                observer.Validate("legacy.example", backend, null, SslPolicyErrors.None);
            var selector = new BackendEndpointSelector(Preferred, Fallback, new VirtualClock(Start), observer);

            selector.SettleUnreachable();

            Assert.Null(selector.Fallback!.ServerCertIssuer);
        }
    }
}

using AutopilotMonitor.Functions.Services.SessionCopy;

namespace AutopilotMonitor.Functions.Tests.SessionCopy;

/// <summary>
/// The replacement and the leak search of a session copy, and its time shift. The cases come from earlier demo imports:
/// a short brand word inside a longer word, a value right after a JSON-escaped quote or newline, a UPN that contains
/// its own domain.
/// </summary>
public class SessionCopyTextTests
{
    private static SessionCopyReplacer Replacer(params (string From, string To)[] pairs)
        => new(pairs.Select(p => new KeyValuePair<string, string>(p.From, p.To)));

    [Fact]
    public void The_longest_value_wins_at_a_position()
    {
        var replacer = Replacer(("contoso.com", "tatooine.example"), ("jdoe@contoso.com", "leia.organa@tatooine.example"));

        Assert.Equal("user leia.organa@tatooine.example on tatooine.example",
            replacer.Replace("user jdoe@contoso.com on contoso.com"));
    }

    [Fact]
    public void A_word_value_matches_only_as_a_whole_word()
    {
        var replacer = Replacer(("NATS", "Tatooine"));

        Assert.Equal("formats stay, Tatooine goes", replacer.Replace("formats stay, NATS goes"));
        Assert.Equal("NATSImage.png", replacer.Replace("NATSImage.png"));
    }

    [Fact]
    public void A_word_value_right_after_a_json_escape_is_still_a_word()
    {
        var replacer = Replacer(("NATS", "Tatooine"));

        Assert.Equal(@"line\nTatooine \u0022Tatooine\u0022 \tTatooine",
            replacer.Replace(@"line\nNATS \u0022NATS\u0022 \tNATS"));
    }

    [Fact]
    public void Replacement_ignores_case_and_never_rewrites_its_own_output()
    {
        var replacer = Replacer(("alpha", "beta"), ("beta", "gamma"));

        Assert.Equal("beta gamma beta", replacer.Replace("ALPHA beta Alpha"));
    }

    [Fact]
    public void A_value_with_punctuation_matches_inside_text()
    {
        var replacer = Replacer(("aa:bb:cc:dd:ee:ff", "02:00:00:00:00:01"));

        Assert.Equal("mac=02:00:00:00:00:01;", replacer.Replace("mac=AA:BB:CC:DD:EE:FF;"));
    }

    [Fact]
    public void The_leak_search_finds_a_value_glued_into_a_word_that_the_replacer_leaves()
    {
        var replacer = Replacer(("NATS", "Tatooine"));
        var scanner = new SessionCopyLeakScanner(new[] { "NATS" });

        var text = replacer.Replace("NATS shared drive NATSImage.png");

        var hit = Assert.Single(scanner.Find(text));
        Assert.Equal("NATS", hit.Value);
        Assert.Contains("NATSImage.png", SessionCopyLeakScanner.Context(text, hit));
    }

    [Fact]
    public void The_leak_search_with_no_values_finds_nothing()
    {
        Assert.Empty(new SessionCopyLeakScanner(Array.Empty<string>()).Find("anything"));
    }

    // ---- time shift ----

    [Theory]
    [InlineData("at 2026-08-31T02:49:14.869Z done", 3, "at 2026-09-03T02:49:14.869Z done")]
    [InlineData("2026-08-31 02:49:14 log line", -31, "2026-07-31 02:49:14 log line")]
    [InlineData("08/31/2026 02:49:52 check", 1, "09/01/2026 02:49:52 check")]
    [InlineData(@"\u00222026-02-28T23:00:00Z\u0022", 1, @"\u00222026-03-01T23:00:00Z\u0022")]
    [InlineData("/Date(1756608554000)/", 2, "/Date(1756781354000)/")]
    public void A_date_with_a_time_of_day_moves(string text, int days, string expected)
    {
        Assert.Equal(expected, SessionCopyTimeShift.ShiftText(text, days));
    }

    [Theory]
    [InlineData("InstallDate 2026-08-31 only")]
    [InlineData("CVE-2026-1234 and build 22631.4317")]
    [InlineData("2026-02-30T10:00:00Z is no date")]
    [InlineData("12026-08-31T10:00:00Z has a digit in front")]
    public void Everything_else_stays_byte_identical(string text)
    {
        Assert.Equal(text, SessionCopyTimeShift.ShiftText(text, 5));
    }

    [Fact]
    public void An_event_row_key_moves_its_date()
    {
        Assert.Equal("20260903024914869_0000000001", SessionCopyTimeShift.ShiftEventRowKey("20260831024914869_0000000001", 3));
        Assert.Equal("not-an-event-key", SessionCopyTimeShift.ShiftEventRowKey("not-an-event-key", 3));
    }

    [Fact]
    public void An_inverted_ticks_row_key_moves_to_the_same_instant_a_day_shift_gives()
    {
        var at = new DateTime(2026, 8, 31, 2, 49, 14, DateTimeKind.Utc);
        var key = (DateTime.MaxValue.Ticks - at.Ticks).ToString("D19") + "_session";

        var shifted = SessionCopyTimeShift.ShiftInvertedTicksRowKey(key, 3);

        Assert.Equal((DateTime.MaxValue.Ticks - at.AddDays(3).Ticks).ToString("D19") + "_session", shifted);
    }

    [Fact]
    public void A_time_value_moves_and_one_that_would_leave_the_storable_range_stays()
    {
        var at = new DateTime(2026, 8, 31, 2, 49, 14, DateTimeKind.Utc);
        Assert.Equal(at.AddDays(-10), SessionCopyTimeShift.ShiftDateTime(at, -10));

        var floor = new DateTime(1601, 1, 2, 0, 0, 0, DateTimeKind.Utc);
        Assert.Equal(floor, SessionCopyTimeShift.ShiftDateTime(floor, -5));
    }
}

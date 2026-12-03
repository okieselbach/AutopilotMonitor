using AutopilotMonitor.Functions.Helpers;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// The UPN check every grant path runs before a typed name becomes a role row (D-461). A refused value would otherwise
/// be stored, bound and audited under a key nobody signs in with.
/// </summary>
public class UpnInputTests
{
    [Theory]
    [InlineData("jane.doe@contoso.com", "jane.doe@contoso.com")]
    [InlineData("Jane.Doe@Contoso.COM", "jane.doe@contoso.com")]
    [InlineData("  jane@contoso.com\t", "jane@contoso.com")]   // pasted from mail or chat
    [InlineData(" jane@contoso.com ", "jane@contoso.com")] // no-break spaces around the name
    [InlineData("o'neil-smith_2@sub.contoso.co.uk", "o'neil-smith_2@sub.contoso.co.uk")]
    [InlineData("jane@contoso.onmicrosoft.com", "jane@contoso.onmicrosoft.com")]
    public void A_upn_comes_back_trimmed_and_lower_cased(string raw, string stored)
    {
        Assert.Null(UpnInput.Normalize(raw, out var upn));
        Assert.Equal(stored, upn);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void A_missing_upn_is_required(string? raw)
        => Assert.Equal(UpnInput.Required, UpnInput.Normalize(raw, out _));

    [Theory]
    [InlineData("adm.jane@contoso.onmicrosoft.com r")] // a stray word after the domain
    [InlineData("jane doe@contoso.com")]
    [InlineData("jane@contoso\t.com")]
    [InlineData("jane@contoso .com")]
    public void A_space_inside_the_name_is_refused(string raw)
        => Assert.Contains("space", UpnInput.Normalize(raw, out _));

    [Theory]
    [InlineData("jane@contoso.com​")] // zero-width space
    [InlineData("﻿jane@contoso.com")] // byte order mark
    [InlineData("jane@con‎toso.com")] // left-to-right mark
    [InlineData("jane@contoso.com\u0007")]
    public void An_invisible_character_is_refused(string raw)
        => Assert.Contains("invisible", UpnInput.Normalize(raw, out _));

    [Theory]
    [InlineData("jane_contoso.com#EXT#@fabrikam.onmicrosoft.com")] // a guest's name in the resource tenant
    [InlineData("jane/x@contoso.com")]
    [InlineData("jane\\x@contoso.com")]
    [InlineData("jane?@contoso.com")]
    public void A_character_table_storage_cannot_key_is_refused(string raw)
        => Assert.Contains("cannot contain", UpnInput.Normalize(raw, out _));

    [Fact]
    public void A_service_principal_key_is_not_a_upn()
        => Assert.Contains("reserved", UpnInput.Normalize("app:11111111-1111-1111-1111-111111111111", out _));

    [Theory]
    [InlineData("jane")]
    [InlineData("a@b")]
    [InlineData("a@@b.com")]
    [InlineData("a@b@c.com")]
    [InlineData("@b.com")]
    [InlineData("a@")]
    [InlineData("a@.b.com")]
    [InlineData("a@b..com")]
    [InlineData("a@b.com.")]
    public void A_name_that_is_not_name_at_domain_is_refused(string raw)
        => Assert.Contains("name@domain", UpnInput.Normalize(raw, out _));

    [Fact]
    public void A_name_longer_than_the_cap_is_refused()
    {
        var atCap = new string('a', UpnInput.MaxLength - "@contoso.com".Length) + "@contoso.com";

        Assert.Null(UpnInput.Normalize(atCap, out _));
        Assert.Contains("longer", UpnInput.Normalize("a" + atCap, out _));
    }

    [Theory]
    [InlineData("app:11111111-1111-1111-1111-111111111111", "app:11111111-1111-1111-1111-111111111111")]
    [InlineData(" APP:AAAAAAAA-1111-1111-1111-111111111111 ", "app:aaaaaaaa-1111-1111-1111-111111111111")]
    [InlineData(" Jane@Contoso.com ", "jane@contoso.com")]
    public void A_principal_key_field_takes_a_service_principal_or_a_upn(string raw, string stored)
    {
        Assert.Null(UpnInput.NormalizePrincipalKey(raw, out var key));
        Assert.Equal(stored, key);
    }

    [Theory]
    [InlineData("app:not-a-guid")]
    [InlineData("app:")]
    public void A_service_principal_key_needs_its_client_id(string raw)
        => Assert.Contains("application (client) id", UpnInput.NormalizePrincipalKey(raw, out _));

    [Fact]
    public void A_principal_key_field_runs_the_upn_check_on_everything_else()
        => Assert.Contains("space", UpnInput.NormalizePrincipalKey("jane@contoso.com r", out _));
}

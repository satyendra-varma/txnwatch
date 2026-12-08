using System.Security.Claims;
using TxnWatch.Api.Security;

namespace TxnWatch.UnitTests.Api;

/// <summary>Who closed the alert, as the validated token says: <c>oid</c> is required, <c>name</c> is a bounded snapshot.</summary>
public class ReviewerTests
{
    private const string OidText = "f0000000-0000-4000-8000-0000000000a1";

    private static ClaimsPrincipal Principal(params (string Type, string Value)[] claims) =>
        new(new ClaimsIdentity(claims.Select(c => new Claim(c.Type, c.Value)), "test"));

    [Fact]
    public void FromPrincipal_ReadsTheOidAndTheName()
    {
        var reviewer = Reviewer.FromPrincipal(Principal(("oid", OidText), ("name", "Alice Fake")));

        Assert.Equal(new Reviewer(Guid.Parse(OidText), "Alice Fake"), reviewer);
    }

    [Fact]
    public void FromPrincipal_IgnoresPreferredUsernameAndEmail()
    {
        // Neither is a name, and neither is stored or logged.
        var reviewer = Reviewer.FromPrincipal(Principal(("oid", OidText), ("preferred_username", "alice@example.test"), ("email", "alice@example.test")));

        Assert.Equal(new Reviewer(Guid.Parse(OidText), null), reviewer);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not-a-guid")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    [InlineData("f0000000-0000-4000-8000")]
    public void FromPrincipal_WithAnInvalidOid_IsNull(string oid) =>
        Assert.Null(Reviewer.FromPrincipal(Principal(("oid", oid), ("name", "Alice Fake"))));

    [Fact]
    public void FromPrincipal_WithoutAnOid_IsNull() =>
        Assert.Null(Reviewer.FromPrincipal(Principal(("name", "Alice Fake"))));

    [Fact]
    public void FromPrincipal_WithOnlyTheLongWsFederationOidUri_IsNull()
    {
        // MapInboundClaims = false: the token's names are kept, and the long URI form isn't looked at.
        Assert.Null(Reviewer.FromPrincipal(Principal(("http://schemas.microsoft.com/identity/claims/objectidentifier", OidText))));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\t\r\n")]
    public void FromPrincipal_WithABlankName_HasANullName(string name) =>
        Assert.Null(Reviewer.FromPrincipal(Principal(("oid", OidText), ("name", name)))!.Name);

    [Fact]
    public void FromPrincipal_WithoutAName_HasANullName() =>
        Assert.Null(Reviewer.FromPrincipal(Principal(("oid", OidText)))!.Name);

    [Fact]
    public void FromPrincipal_TrimsTheName() =>
        Assert.Equal("Alice Fake", Reviewer.FromPrincipal(Principal(("oid", OidText), ("name", "  Alice Fake \t")))!.Name);

    [Theory]
    [InlineData(199, 199)]
    [InlineData(200, 200)]
    [InlineData(201, 200)]
    [InlineData(250, 200)]
    public void FromPrincipal_CutsALongNameTo200Characters(int length, int expected) =>
        Assert.Equal(expected, Reviewer.FromPrincipal(Principal(("oid", OidText), ("name", new string('n', length))))!.Name!.Length);

    [Fact]
    public void FromPrincipal_NeverSplitsASurrogatePairAtTheCut()
    {
        // 199 letters, then an emoji (two UTF-16 chars): the cut at 200 would fall between its halves.
        var name = new string('n', 199) + "\U0001F600" + "tail";

        var cut = Reviewer.FromPrincipal(Principal(("oid", OidText), ("name", name)))!.Name!;

        Assert.Equal(199, cut.Length);
        Assert.False(char.IsHighSurrogate(cut[^1]));
    }

    [Fact]
    public void FromPrincipal_KeepsAWholeSurrogatePairThatEndsAtTheCut()
    {
        var name = new string('n', 198) + "\U0001F600" + "tail";

        var cut = Reviewer.FromPrincipal(Principal(("oid", OidText), ("name", name)))!.Name!;

        Assert.Equal(200, cut.Length);
        Assert.True(char.IsLowSurrogate(cut[^1]));
    }

    [Fact]
    public void FromPrincipal_OfAnAnonymousUser_IsNull() =>
        Assert.Null(Reviewer.FromPrincipal(new ClaimsPrincipal(new ClaimsIdentity())));

    [Fact]
    public void MaxNameLength_IsTheColumnLength() =>
        Assert.Equal(200, Reviewer.MaxNameLength);
}

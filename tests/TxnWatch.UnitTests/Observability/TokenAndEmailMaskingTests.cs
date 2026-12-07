using TxnWatch.Observability;

namespace TxnWatch.UnitTests.Observability;

/// <summary>
/// M4's additions to the free-text safety net: a bearer token or an email address that reaches a log line (an exception
/// message, a header someone logged) is replaced before any sink sees it. Fake values only: these are not real tokens.
/// </summary>
public class TokenAndEmailMaskingTests
{
    // Three base64url parts, header and payload starting "eyJ" ({"), as every JWT does. Signed with nothing real.
    private const string FakeJwt = "eyJhbGciOiJSUzI1NiJ9.eyJzdWIiOiJ0ZXN0In0.c2lnbmF0dXJl";

    [Fact]
    public void AJwt_IsRedacted()
    {
        Assert.Equal($"Authorization: Bearer {AccountIdMasking.JwtRedacted}", AccountIdMasking.MaskText($"Authorization: Bearer {FakeJwt}"));
    }

    [Fact]
    public void AnUnsignedJwt_IsRedactedToo()
    {
        // alg: none has an empty signature, and is exactly what an attacker would try.
        Assert.Equal($"token={AccountIdMasking.JwtRedacted} end", AccountIdMasking.MaskText("token=eyJhbGciOiJub25lIn0.eyJzdWIiOiJ4In0. end"));
    }

    [Theory]
    [InlineData("txnwatch-reader@contoso.onmicrosoft.com")]
    [InlineData("first.last+tag@sub.example.co.uk")]
    public void AnEmail_IsRedacted(string email)
    {
        Assert.Equal($"user {AccountIdMasking.EmailRedacted} signed in", AccountIdMasking.MaskText($"user {email} signed in"));
    }

    [Fact]
    public void AllThreeKinds_InOneText()
    {
        var masked = AccountIdMasking.MaskText($"{FakeJwt} from a@b.io for ACC-000042");

        Assert.Equal($"{AccountIdMasking.JwtRedacted} from {AccountIdMasking.EmailRedacted} for ****0042", masked);
    }

    [Theory]
    [InlineData("HTTP GET /alerts responded 200 in 12.3 ms")]
    [InlineData("Consumed {@Transaction} at offset 42")]
    [InlineData("eyJ alone is not a token")]
    [InlineData("a@b is not an address")]
    public void OrdinaryText_IsUntouched(string text)
    {
        Assert.Same(text, AccountIdMasking.MaskText(text));
    }

    [Fact]
    public void AnObjectId_StaysReadable()
    {
        // The API logs the user's oid: a GUID is the audit key, not personal data to hide.
        const string text = "UserOid 6f1c2b4e-58a7-4c55-9d2e-0b1a7c3e9f10";

        Assert.Equal(text, AccountIdMasking.MaskText(text));
    }
}

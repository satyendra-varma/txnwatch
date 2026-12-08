using System.Security.Claims;
using TxnWatch.Persistence;

namespace TxnWatch.Api.Security;

/// <summary>
/// The signed-in person closing an alert, taken from the validated token, never from the request body.
/// <list type="bullet">
/// <item><c>Oid</c>: the user's object id in the tenant. Stable for the life of the account and unique: the audit key
/// (a name or an email can change, or be reused by a later employee).</item>
/// <item><c>Name</c>: the display name at the time, a readable snapshot. Present only when the client asked for the
/// <c>profile</c> scope (gate G3: it is, through the docs page). Stored in the database, never logged.</item>
/// </list>
/// </summary>
public sealed record Reviewer(Guid Oid, string? Name)
{
    /// <summary>The <c>closed_by_name</c> column's length. Entra allows longer display names (256): the rest is cut off.</summary>
    public const int MaxNameLength = TxnWatchDbContext.ClosedByNameMaxLength;

    /// <summary>
    /// The reviewer in a validated token, or null when it has no usable <c>oid</c> (the close endpoint then refuses: it
    /// can't record who). A blank <c>name</c> becomes null.
    /// </summary>
    public static Reviewer? FromPrincipal(ClaimsPrincipal user)
    {
        ArgumentNullException.ThrowIfNull(user);

        if (!Guid.TryParse(user.FindFirst(Entra.Claims.ObjectId)?.Value, out var oid) || oid == Guid.Empty)
        {
            return null;
        }

        var name = user.FindFirst(Entra.Claims.Name)?.Value?.Trim();
        if (string.IsNullOrEmpty(name))
        {
            name = null;
        }
        else if (name.Length > MaxNameLength)
        {
            // Never cut between the two halves of a surrogate pair (an emoji, say): that would store a broken character.
            var length = char.IsHighSurrogate(name[MaxNameLength - 1]) ? MaxNameLength - 1 : MaxNameLength;
            name = name[..length];
        }

        return new Reviewer(oid, name);
    }
}

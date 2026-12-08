using System.Text.RegularExpressions;
using Serilog.Core;
using Serilog.Events;

namespace TxnWatch.Observability;

/// <summary>
/// Account ids never leave the process in clear text through logging. Only the last 4 characters are kept
/// (<c>ACC-000042</c> → <c>****0042</c>), enough for a human to tell two accounts apart in a log, not enough to
/// identify one. The Kafka key, the DLQ record and the database keep the real id: they are the system of record.
/// </summary>
public static partial class AccountIdMasking
{
    /// <summary>The property name the apps use for an account id, at any depth of a structured value.</summary>
    public const string PropertyName = "AccountId";

    public const string Mask = "****";

    /// <summary>
    /// Every account-id format the generator issues: <c>ACC-</c> + 6 or more digits (normal traffic), <c>DEMO-</c> or
    /// <c>INJ-</c> + 10 upper-case hex characters (demo and injected scenarios). A unit test generates ids with the
    /// generator's own code and checks this pattern matches them, so a new format can't slip past unmasked.
    /// </summary>
    public const string Pattern = @"ACC-\d{6,}|DEMO-[0-9A-F]{10}|INJ-[0-9A-F]{10}";

    /// <summary><c>****</c> + the last 4 characters, or just <c>****</c> for 4 characters or fewer.</summary>
    public static string MaskValue(string accountId)
    {
        ArgumentNullException.ThrowIfNull(accountId);
        return accountId.Length <= 4 ? Mask : Mask + accountId[^4..];
    }

    /// <summary>What a JWT-shaped substring becomes. A bearer token in a log is a credential anyone with log access can use.</summary>
    public const string JwtRedacted = "[jwt redacted]";

    /// <summary>What an email-shaped substring becomes: an email address identifies a person.</summary>
    public const string EmailRedacted = "[email redacted]";

    /// <summary>
    /// A JWT: base64url header and payload that both start <c>eyJ</c> (<c>{"</c>), then a signature that may be empty
    /// (<c>alg: none</c>).
    /// </summary>
    public const string JwtPattern = @"eyJ[A-Za-z0-9_-]+\.eyJ[A-Za-z0-9_-]+\.[A-Za-z0-9_-]*";

    public const string EmailPattern = @"[A-Za-z0-9._%+-]+@[A-Za-z0-9-]+(?:\.[A-Za-z0-9-]+)*\.[A-Za-z]{2,}";

    /// <summary>
    /// The safety net for free text, in every app: JWT-shaped substrings → <see cref="JwtRedacted"/>, email-shaped ones →
    /// <see cref="EmailRedacted"/>, account-id-shaped ones → <c>****</c> + the last 4. Returns the same instance when
    /// nothing matched. Names can't be pattern-matched; the API keeps them out of logs by design instead.
    /// </summary>
    public static string MaskText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        // Cheap checks first: almost no log text holds a token or an address.
        if (text.Contains("eyJ", StringComparison.Ordinal))
        {
            text = JwtRegex().Replace(text, JwtRedacted);
        }

        if (text.Contains('@', StringComparison.Ordinal))
        {
            text = EmailRegex().Replace(text, EmailRedacted);
        }

        return AccountIdRegex().Replace(text, static match => MaskValue(match.Value));
    }

    /// <summary>A property value with account ids masked, or the same instance when nothing changed.</summary>
    internal static LogEventPropertyValue MaskProperty(string? name, LogEventPropertyValue value)
    {
        // Any casing: a {accountId} or {ACCOUNTID} template hole is an account id too.
        var isAccountId = string.Equals(name, PropertyName, StringComparison.OrdinalIgnoreCase);
        switch (value)
        {
            case ScalarValue { Value: null }:
                return value;

            case ScalarValue scalar when isAccountId:
                var text = scalar.Value is string s ? s : Convert.ToString(scalar.Value, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
                return new ScalarValue(MaskValue(text));

            case ScalarValue { Value: string s2 }:
                var masked = MaskText(s2);
                return ReferenceEquals(masked, s2) || masked == s2 ? value : new ScalarValue(masked);

            case StructureValue structure:
            {
                var changed = false;
                var properties = new LogEventProperty[structure.Properties.Count];
                for (var i = 0; i < properties.Length; i++)
                {
                    var p = structure.Properties[i];
                    var v = MaskProperty(p.Name, p.Value);
                    changed |= !ReferenceEquals(v, p.Value);
                    properties[i] = ReferenceEquals(v, p.Value) ? p : new LogEventProperty(p.Name, v);
                }

                return changed ? new StructureValue(properties, structure.TypeTag) : value;
            }

            case SequenceValue sequence:
            {
                // Elements of a sequence named AccountId (a list of account ids) are account ids too.
                var changed = false;
                var elements = new LogEventPropertyValue[sequence.Elements.Count];
                for (var i = 0; i < elements.Length; i++)
                {
                    elements[i] = MaskProperty(isAccountId ? PropertyName : null, sequence.Elements[i]);
                    changed |= !ReferenceEquals(elements[i], sequence.Elements[i]);
                }

                return changed ? new SequenceValue(elements) : value;
            }

            case DictionaryValue dictionary:
            {
                var changed = false;
                var entries = new List<KeyValuePair<ScalarValue, LogEventPropertyValue>>(dictionary.Elements.Count);
                foreach (var (key, element) in dictionary.Elements)
                {
                    var maskedKey = (ScalarValue)MaskProperty(null, key);
                    var maskedValue = MaskProperty(key.Value as string, element);
                    changed |= !ReferenceEquals(maskedKey, key) || !ReferenceEquals(maskedValue, element);
                    entries.Add(new(maskedKey, maskedValue));
                }

                return changed ? new DictionaryValue(entries) : value;
            }

            default:
                return value;
        }
    }

    [GeneratedRegex(Pattern, RegexOptions.CultureInvariant)]
    private static partial Regex AccountIdRegex();

    [GeneratedRegex(JwtPattern, RegexOptions.CultureInvariant)]
    private static partial Regex JwtRegex();

    // NonBacktracking: linear time whatever the input, so a long exception text can't make masking slow.
    [GeneratedRegex(EmailPattern, RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex EmailRegex();
}

/// <summary>
/// The one central place masking happens: added to the root logger, so it runs before any sink sees the event
/// (console and Splunk alike), and after the MEL provider has added the scope's properties (a unit test proves
/// that order). The Splunk sink carries its own as well (see <c>SplunkLogging.TxnWatchSplunk</c>), so a host that
/// forgets the root one still sends nothing unmasked to Splunk. By name, any property called AccountId at any depth; as a safety net, any account-id-shaped
/// substring in any string property, such as the parser's "Key 'X' differs from accountId 'Y'" inside {Error}, or
/// the monitor's console-only MessageContext suffix.
/// </summary>
public sealed class AccountIdMaskingEnricher : ILogEventEnricher
{
    public void Enrich(LogEvent logEvent, ILogEventPropertyFactory propertyFactory)
    {
        ArgumentNullException.ThrowIfNull(logEvent);

        List<LogEventProperty>? updates = null;
        foreach (var (name, value) in logEvent.Properties)
        {
            var masked = AccountIdMasking.MaskProperty(name, value);
            if (!ReferenceEquals(masked, value))
            {
                (updates ??= []).Add(new LogEventProperty(name, masked));
            }
        }

        if (updates is null)
        {
            return;
        }

        foreach (var property in updates)
        {
            logEvent.AddOrUpdateProperty(property);
        }
    }
}

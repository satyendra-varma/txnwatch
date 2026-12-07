using Microsoft.Extensions.Options;

namespace TxnWatch.Api.Alerts;

/// <summary>Section <c>Alerts</c>.</summary>
public sealed class AlertsOptions
{
    public const string SectionName = "Alerts";

    /// <summary>The hard ceiling for <see cref="MaxPageSize"/>: a page is one query and one response held in memory.</summary>
    public const int PageSizeCeiling = 1000;

    public int DefaultPageSize { get; set; } = 25;

    public int MaxPageSize { get; set; } = 100;

    /// <summary>
    /// Splunk Web's base address (Development: <c>http://127.0.0.1:8000</c>). Unset: alerts carry no Splunk link. Base
    /// appsettings.json leaves it unset, because every environment has its own Splunk.
    /// </summary>
    public string? SplunkWebUrl { get; set; }
}

public sealed class AlertsOptionsValidator : IValidateOptions<AlertsOptions>
{
    public ValidateOptionsResult Validate(string? name, AlertsOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var failures = new List<string>();
        if (options.MaxPageSize < 1 || options.MaxPageSize > AlertsOptions.PageSizeCeiling)
        {
            failures.Add($"Alerts:MaxPageSize must be between 1 and {AlertsOptions.PageSizeCeiling}.");
        }

        if (options.DefaultPageSize < 1 || options.DefaultPageSize > options.MaxPageSize)
        {
            failures.Add("Alerts:DefaultPageSize must be between 1 and Alerts:MaxPageSize.");
        }

        if (!string.IsNullOrWhiteSpace(options.SplunkWebUrl)
            && (!Uri.TryCreate(options.SplunkWebUrl, UriKind.Absolute, out var url) || (url.Scheme != Uri.UriSchemeHttp && url.Scheme != Uri.UriSchemeHttps)))
        {
            failures.Add("Alerts:SplunkWebUrl must be an absolute http or https URL.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}

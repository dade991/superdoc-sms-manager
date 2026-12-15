using Microsoft.Extensions.Logging;

namespace SuperDoc.Sms.Services;

/// <summary>What the carrier said when asked about the account, or why it could not be asked.</summary>
public readonly record struct CarrierBalanceResult(bool Succeeded, string Text, string? Error)
{
    public static CarrierBalanceResult Ok(string text) => new(true, text, null);
    public static CarrierBalanceResult Failed(string error) => new(false, string.Empty, error);
}

/// <summary>Carrier-specific balance enquiry built on the shared USSD session service.</summary>
public sealed class CarrierBalance(ILogger? logger = null)
{
    public const string UssdCodeSetting = "carrier.balanceUssd";

    /// <summary>
    /// Only includes a code known to be a read-only balance enquiry across the country's networks.
    /// Other carriers must be configured by the user.
    /// </summary>
    public static string DefaultCodeForCountry(string? countryCallingCode) => countryCallingCode switch
    {
        "84" => "*101#",
        _ => string.Empty
    };

    /// <summary>True when the value has the basic shape of a USSD string.</summary>
    public static bool IsPlausibleCode(string? code)
    {
        var trimmed = code?.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length > 24 ||
            (!trimmed.StartsWith('*') && !trimmed.StartsWith('#')))
        {
            return false;
        }

        return trimmed.EndsWith('#') &&
               trimmed.All(c => c is >= '0' and <= '9' or '*' or '#');
    }

    /// <summary>Runs a balance enquiry. Interactive carrier menus belong in the USSD dialler.</summary>
    public async Task<CarrierBalanceResult> QueryAsync(string code)
    {
        var result = await CarrierUssd.ExecuteAsync(code, logger: logger);
        return result.Succeeded
            ? CarrierBalanceResult.Ok(result.Text)
            : CarrierBalanceResult.Failed(
                result.Text.Length > 0 && result.Error is not null
                    ? $"{result.Error} Network response: {result.Text}"
                    : result.Error ?? "USSD request failed.");
    }
}

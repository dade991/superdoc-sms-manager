using Microsoft.Extensions.Logging;
using Windows.Networking.NetworkOperators;

namespace SuperDoc.Sms.Services;

/// <summary>Result of a complete USSD exchange, including any interactive network prompts.</summary>
public readonly record struct UssdOperationResult(bool Succeeded, string Text, string? Error)
{
    public static UssdOperationResult Ok(string text) => new(true, text, null);
    public static UssdOperationResult Failed(string error, string text = "") => new(false, text, error);
}

/// <summary>
/// Owns the single USSD channel exposed by Windows. Balance checks and interactive dialling share
/// the same gate so they cannot race each other for the modem's one active USSD session.
/// </summary>
public static class CarrierUssd
{
    private static readonly SemaphoreSlim SessionGate = new(1, 1);
    private static readonly TimeSpan SessionTimeout = TimeSpan.FromSeconds(90);
    private const int MaxNetworkPrompts = 8;

    public static async Task<UssdOperationResult> ExecuteAsync(
        string code,
        Func<string, CancellationToken, Task<string?>>? answerPrompt = null,
        ILogger? logger = null,
        CancellationToken cancellationToken = default)
    {
        if (!CarrierBalance.IsPlausibleCode(code))
        {
            return UssdOperationResult.Failed($"'{code}' is not a valid USSD code, e.g. *101#.");
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(SessionTimeout);

        try
        {
            await SessionGate.WaitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            return UssdOperationResult.Failed("Timed out while waiting for another USSD session to finish.");
        }

        UssdSession? session = null;
        var sessionOpen = false;
        try
        {
            var accounts = MobileBroadbandAccount.AvailableNetworkAccountIds;
            if (accounts.Count == 0)
            {
                return UssdOperationResult.Failed("No mobile broadband account is available.");
            }

            var activeSession = UssdSession.CreateFromNetworkAccountId(accounts[0]);
            session = activeSession;
            sessionOpen = true;

            var outgoing = code.Trim();
            for (var promptNumber = 0; promptNumber <= MaxNetworkPrompts; promptNumber++)
            {
                // Task.Run gives the WinRT operation a Task wrapper so the overall exchange can
                // enforce a timeout even if the modem driver never completes its callback.
                var pending = Task.Run(async () =>
                    await activeSession.SendMessageAndGetReplyAsync(new UssdMessage(outgoing)));
                var reply = await pending.WaitAsync(timeout.Token);
                var text = reply.Message?.PayloadAsText?.Trim() ?? string.Empty;

                switch (reply.ResultCode)
                {
                    case UssdResultCode.NoActionRequired:
                        sessionOpen = false; // The network has already closed this session.
                        if (text.Length == 0)
                        {
                            return UssdOperationResult.Failed("The network replied with no text.", text);
                        }

                        logger?.LogInformation(
                            "USSD {Code} completed with {Length} response characters.",
                            code, text.Length);
                        return UssdOperationResult.Ok(text);

                    case UssdResultCode.ActionRequired:
                        if (text.Length == 0)
                        {
                            return UssdOperationResult.Failed(
                                "The network requested more information but supplied no prompt text.");
                        }

                        if (answerPrompt is null)
                        {
                            return UssdOperationResult.Failed(
                                "The network requires another response. Use the USSD dialler for this code.",
                                text);
                        }

                        if (promptNumber == MaxNetworkPrompts)
                        {
                            return UssdOperationResult.Failed(
                                $"The network requested more than {MaxNetworkPrompts} responses.", text);
                        }

                        var response = await answerPrompt(text, timeout.Token);
                        if (response is null)
                        {
                            return UssdOperationResult.Failed("USSD session cancelled.", text);
                        }

                        outgoing = response;
                        break;

                    case UssdResultCode.OtherLocalClient:
                        sessionOpen = false;
                        return UssdOperationResult.Failed(
                            "Another app or Windows component is already using the modem's USSD session.");

                    case UssdResultCode.Terminated:
                        sessionOpen = false;
                        return UssdOperationResult.Failed("The network terminated the USSD session.", text);

                    case UssdResultCode.NetworkTimeout:
                        sessionOpen = false;
                        return UssdOperationResult.Failed("The mobile network did not respond in time.", text);

                    case UssdResultCode.OperationNotSupported:
                        // Unlike NetworkTimeout and Terminated, the contract does not promise
                        // that this failure has already closed the session. Close our handle
                        // in finally so it cannot block another app's USSD request.
                        return UssdOperationResult.Failed(
                            "The modem or mobile network does not support this USSD request.", text);

                    default:
                        return UssdOperationResult.Failed(
                            $"The modem returned an unrecognised USSD result ({reply.ResultCode}).", text);
                }
            }

            return UssdOperationResult.Failed("The USSD session ended unexpectedly.");
        }
        catch (OperationCanceledException)
        {
            logger?.LogWarning("USSD {Code} timed out or was cancelled.", code);
            return UssdOperationResult.Failed(
                cancellationToken.IsCancellationRequested
                    ? "USSD session cancelled."
                    : "The USSD session timed out. The modem may need a moment before another request.");
        }
        catch (Exception ex)
        {
            logger?.LogWarning(
                ex, "USSD {Code} failed (HRESULT=0x{HResult:X8}).", code, ex.HResult);
            return UssdOperationResult.Failed(
                $"{ex.Message} (0x{ex.HResult:X8})");
        }
        finally
        {
            if (sessionOpen)
            {
                try
                {
                    session?.Close();
                }
                catch (Exception ex)
                {
                    logger?.LogDebug(
                        ex, "Could not close the USSD session (HRESULT=0x{HResult:X8}).", ex.HResult);
                }
            }

            SessionGate.Release();
        }
    }
}

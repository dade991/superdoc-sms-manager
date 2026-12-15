using Microsoft.Extensions.Logging;
using Windows.Foundation;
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
    private const int MaxTextPayloadLength = 182;

    /// <summary>
    /// The default WinRT USSD text data-coding scheme supports printable ASCII and at most
    /// 182 characters. Validate menu replies before passing them to the modem.
    /// </summary>
    public static bool IsSupportedResponse(string? response)
        => !string.IsNullOrWhiteSpace(response) &&
           response.Length <= MaxTextPayloadLength &&
           response.All(c => c is >= ' ' and <= '~');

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
            return UssdOperationResult.Failed(
                cancellationToken.IsCancellationRequested
                    ? "USSD session cancelled while waiting for another request."
                    : "Timed out while waiting for another USSD session to finish.");
        }

        UssdSession? session = null;
        var sessionOpen = false;
        Task<UssdReply>? pendingOperation = null;
        IAsyncOperation<UssdReply>? pendingWinRtOperation = null;
        try
        {
            timeout.Token.ThrowIfCancellationRequested();

            var accounts = MobileBroadbandAccount.AvailableNetworkAccountIds;
            if (accounts.Count == 0)
            {
                return UssdOperationResult.Failed("No mobile broadband account is available.");
            }

            // WinRT activates this MTA class in its required apartment; keep activation
            // synchronous so cancellation cannot abandon a late-created session handle.
            var activeSession = UssdSession.CreateFromNetworkAccountId(accounts[0]);
            session = activeSession;
            sessionOpen = true;

            var outgoing = code.Trim();
            for (var promptNumber = 0; promptNumber <= MaxNetworkPrompts; promptNumber++)
            {
                timeout.Token.ThrowIfCancellationRequested();

                // Keep the native IAsyncOperation as well as its Task wrapper: unlike Task.WaitAsync,
                // IAsyncOperation.Cancel() asks the modem operation itself to stop.
                var nativeOperation = activeSession.SendMessageAndGetReplyAsync(new UssdMessage(outgoing));
                pendingWinRtOperation = nativeOperation;
                pendingOperation = Task.Run(async () => await nativeOperation, timeout.Token);

                var reply = await pendingOperation.WaitAsync(timeout.Token);
                pendingOperation = null;
                pendingWinRtOperation = null;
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

                        if (!IsSupportedResponse(response))
                        {
                            return UssdOperationResult.Failed(
                                $"Enter a response containing 1 to {MaxTextPayloadLength} printable ASCII characters.",
                                text);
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
            // Cancel the actual WinRT operation before closing its session. Task.WaitAsync only
            // cancels this caller's wait; it does not cancel the underlying modem operation.
            try
            {
                pendingWinRtOperation?.Cancel();
            }
            catch (Exception cancelException)
            {
                logger?.LogDebug(cancelException, "Could not cancel the native USSD operation.");
            }

            // Close first: Microsoft documents that an unused USSD session can block every
            // other local client until it times out. Closing the session also asks the modem to
            // stop any outstanding request before the process-wide gate is released.
            if (sessionOpen)
            {
                try
                {
                    session?.Close();
                    sessionOpen = false;
                }
                catch (Exception closeException)
                {
                    logger?.LogWarning(
                        closeException, "Could not close the cancelled USSD session (HRESULT=0x{HResult:X8}).",
                        closeException.HResult);
                }
            }

            // Observe the in-flight operation after Close. Most drivers complete it immediately;
            // the grace period avoids releasing our in-process gate while it is still unwinding.
            if (pendingOperation is not null)
            {
                try
                {
                    await pendingOperation.WaitAsync(TimeSpan.FromSeconds(5));
                }
                catch (TimeoutException)
                {
                    logger?.LogWarning(
                        "USSD operation for {Code} did not finish within five seconds after session close.", code);
                }
                catch (Exception drainException)
                {
                    logger?.LogDebug(drainException, "Cancelled USSD operation finished with an error.");
                }
            }

            logger?.LogWarning("USSD {Code} timed out or was cancelled.", code);
            return UssdOperationResult.Failed(
                cancellationToken.IsCancellationRequested
                    ? "USSD session cancelled."
                    : "The USSD session timed out. The modem may need a moment before another request.");
        }
        catch (Exception ex)
        {
            try
            {
                pendingWinRtOperation?.Cancel();
            }
            catch (Exception cancelException)
            {
                logger?.LogDebug(cancelException, "Could not cancel the failed native USSD operation.");
            }

            if (sessionOpen)
            {
                try
                {
                    session?.Close();
                    sessionOpen = false;
                }
                catch (Exception closeException)
                {
                    logger?.LogDebug(closeException, "Could not close the failed USSD session.");
                }
            }

            if (pendingOperation is not null)
            {
                try
                {
                    await pendingOperation.WaitAsync(TimeSpan.FromSeconds(5));
                }
                catch (TimeoutException)
                {
                    logger?.LogWarning(
                        "Failed USSD operation for {Code} did not finish within five seconds after close.", code);
                }
                catch (Exception drainException)
                {
                    logger?.LogDebug(drainException, "Failed USSD operation completed with an error.");
                }
            }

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

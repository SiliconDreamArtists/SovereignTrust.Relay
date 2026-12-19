using System.Globalization;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SovereignTrust.Relay.Azure;
namespace SovereignTrust.Relay.Azure.Azure.Discord;

/// <summary>Handles the Discord HTTP interaction endpoint and dispatches validated interactions.</summary>
/// <remarks>Hosting and downstream settings remain environment-specific.</remarks>
[Controller]
public sealed class DiscordRelay(ILogger<DiscordRelay> logger, RelaySettings settings,
    IInteractionDispatcher dispatcher, TimeProvider clock) : ControllerBase
{
    [HttpPost("/api/discordrelay")]
    public Task<IActionResult> HttpRun() => RunDiscordRelayAsync(Request);

    [NonAction]
    public async Task<IActionResult> RunDiscordRelayAsync(
        HttpRequest req)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(req.HttpContext.RequestAborted);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            using var reader = new StreamReader(req.Body, new UTF8Encoding(false, true),
                detectEncodingFromByteOrderMarks: false, leaveOpen: true);
            var buffer = new char[65537];
            var length = 0;
            while (length < buffer.Length)
            {
                var read = await reader.ReadAsync(buffer.AsMemory(length), deadline.Token);
                if (read == 0) break;
                length += read;
            }
            if (length == buffer.Length) return new StatusCodeResult(StatusCodes.Status413PayloadTooLarge);
            var body = new string(buffer, 0, length);
            if (!DiscordVerifier.IsValidRequest(req, body, settings.PublicKey, logger, clock))
                return new UnauthorizedResult();
            JObject payload;
            try { payload = JObject.Parse(body); }
            catch (JsonException) { return new BadRequestObjectResult("Invalid JSON."); }
            if (payload["type"]?.Type != JTokenType.Integer)
                return new BadRequestObjectResult("Invalid interaction type.");
            var type = payload.Value<long>("type");
            if (type == 1) return new JsonResult(new { type = 1 });
            if (type is not (2 or 3 or 5)) return new BadRequestObjectResult("Unsupported interaction type.");
            if (payload["id"]?.Type is not (JTokenType.String or JTokenType.Integer))
                return new BadRequestObjectResult("Missing or invalid interaction ID.");
            var id = payload.Value<string>("id");
            if (!ulong.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var interactionId) || interactionId == 0)
                return new BadRequestObjectResult("Missing or invalid interaction ID.");

            // Preserve Result.id as the downstream consumer's idempotency key.
            var signal = SignalGraph.Signal.Start<JObject>(payload);
            signal.LogInformation("Received packet from Discord.");
            var json = signal.ToJson();
            if (Encoding.UTF8.GetByteCount(json) > 48 * 1024)
                return new StatusCodeResult(StatusCodes.Status413PayloadTooLarge);
            try
            {
                var result = await dispatcher.DispatchAsync(interactionId.ToString(CultureInfo.InvariantCulture), json, deadline.Token);
                return result switch
                {
                    DispatchResult.Accepted => Message("Your request was queued for processing."),
                    DispatchResult.Duplicate => Message("Your request was already queued for processing."),
                    _ => Message("This request is already being handled; queue submission is not yet confirmed.", true)
                };
            }
            catch (DispatchException ex)
            {
                logger.LogError(ex, "Discord interaction dispatch failed with queue disposition {Disposition}.", ex.Disposition);
                return ex.Disposition switch
                {
                    QueueDisposition.Queued => Message("Your request was queued for processing."),
                    QueueDisposition.NotQueued => Message("I could not queue this attempt. Please try again.", true),
                    _ => UnknownOutcome()
                };
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Discord interaction queue submission could not be confirmed.");
                return UnknownOutcome();
            }
        }
        catch (DecoderFallbackException) { return new BadRequestObjectResult("Invalid UTF-8."); }
        catch (OperationCanceledException)
        {
            logger.LogWarning("Discord request exceeded its deadline or was canceled.");
            return new StatusCodeResult(StatusCodes.Status503ServiceUnavailable);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Discord relay could not durably enqueue the interaction.");
            return new StatusCodeResult(StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static JsonResult UnknownOutcome() => Message(
        "I could not confirm whether this request was queued. Please check before trying again.", true);

    private static JsonResult Message(string content, bool ephemeral = false) => new(new
    {
        type = 4,
        data = new { content, flags = ephemeral ? 64 : 0, allowed_mentions = new { parse = Array.Empty<string>() } }
    });
}

using Microsoft.Extensions.Options;
using StarWarsData.ApiService.Features.InternalAuth;
using StarWarsData.Models;
using StarWarsData.Services.AI.RequestContext;

namespace StarWarsData.ApiService.Features.Chat;

public sealed class SubmissionMiddleware(RequestDelegate next, IOptions<SettingsOptions> options, ILogger<SubmissionMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext context)
    {
        if (options.Value.SubmissionAuditEnabled && AguiEnvelopeParserMiddleware.IsAguiPost(context))
        {
            // The parser has already read the entire body. Fail closed on incomplete uploads
            // or older clients without a precise boundary rather than persisting page context.
            var caller = context.RequestServices.GetRequiredService<IInternalCaller>();
            var turn = context.Features.Get<SubmittedTurn>();
            if (turn is null || (!caller.IsAuthenticated && caller.GuestProof is null))
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }
            if (turn.Text is { } text)
            {
                if (!Guid.TryParseExact(context.Request.Headers[ChatSubmission.SubmissionHeader], "N", out var id))
                {
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    return;
                }

                // Finish the admitted write even if the browser disconnects. Do not start an
                // unrecorded model call if storage, key protection or retention is unavailable.
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try
                {
                    var audit = context.RequestServices.GetRequiredService<SubmissionAudit>();
                    await audit.RecordAsync(id, context.Request.Path.StartsWithSegments("/kernel/stream") ? "ask" : "copilot", text, timeout.Token);
                }
                catch (Exception ex)
                {
                    logger.LogError("Chat submission unavailable ({ErrorType})", ex.GetType().Name);
                    context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                    return;
                }
            }
        }
        await next(context);
    }
}

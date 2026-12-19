using System.Globalization;

namespace StarWarsData.Models;

/// <summary>Trusted Frontend → ApiService only (ADR-017). No prompt, cookie or account id in these headers.</summary>
public static class ChatSubmission
{
    public const string GuestHeader = "X-Chat-Guest";
    public const string LengthHeader = "X-Chat-Prompt-Length";
    public const string SubmissionHeader = "X-Chat-Submission";

    // A fresh client per submit. Automatic page-tool continuations reuse the same headers.
    public static void Mark(HttpClient client, int promptLength, bool auditEnabled)
    {
        // Preserve the prompt boundary for metadata parsing even when the notice is off.
        if (auditEnabled)
            client.DefaultRequestHeaders.Add(SubmissionHeader, Guid.NewGuid().ToString("N"));
        client.DefaultRequestHeaders.Add(LengthHeader, promptLength.ToString(CultureInfo.InvariantCulture));
    }

    // UTF-16 length from the Blazor composer, before adding the page/selection envelope.
    // Parsing tags cannot distinguish literal bracketed questions from generated context.
    public static int? Length(string? header) => int.TryParse(header, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0 ? n : null;
}

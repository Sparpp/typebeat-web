using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Typebeat.Web.Email;

/// <summary>
/// Delivers mail via the Resend HTTP API (https://resend.com). Active when
/// TYPEBEAT_RESEND_API_KEY is configured. The HttpClient comes from IHttpClientFactory (pooled,
/// no socket exhaustion). On any non-2xx the response body is logged (without addresses) and a
/// generic exception is thrown. The caller turns that into a "couldn't send email, try again" for the user; the
/// upstream body (which may name the address/domain) is never surfaced to the browser.
///
/// This external JSON payload uses System.Text.Json deliberately: WireJson/Newtonsoft is reserved
/// for the osu-web API surface the game client consumes, not for our own outbound integrations.
/// </summary>
public sealed class ResendEmailSender(IHttpClientFactory httpClientFactory, IConfiguration config, ILogger<ResendEmailSender> logger)
    : IEmailSender
{
    private static readonly Regex any_address = new(@"[^\s""'<>()\[\],;:\\]+@[^\s""'<>()\[\],;:\\]+", RegexOptions.CultureInvariant);

    private const string default_endpoint = "https://api.resend.com/emails";

    // Below the ten seconds the game waits for GET /me, which sends an unverified player their code.
    private static readonly TimeSpan timeout = TimeSpan.FromSeconds(8);

    /// <summary>Where sends are posted: TYPEBEAT_RESEND_URL, for a Resend-compatible endpoint, else Resend itself.</summary>
    public static string Endpoint(IConfiguration config)
        => config["TYPEBEAT_RESEND_URL"] is { Length: > 0 } url ? url : default_endpoint;

    public static string FromAddress(IConfiguration config)
        => config["TYPEBEAT_EMAIL_FROM"] is { Length: > 0 } from ? from : "type!beat <noreply@mingda.sh>";

    public async Task SendAsync(string toEmail, string subject, string htmlBody, string textBody, CancellationToken ct = default)
    {
        string? apiKey = config["TYPEBEAT_RESEND_API_KEY"];
        if (string.IsNullOrEmpty(apiKey))
            throw new InvalidOperationException("ResendEmailSender selected without TYPEBEAT_RESEND_API_KEY");

        var payload = new
        {
            from = FromAddress(config),
            to = new[] { toEmail },
            subject,
            html = htmlBody,
            text = textBody,
        };

        using var client = httpClientFactory.CreateClient(nameof(ResendEmailSender));
        client.Timeout = timeout;

        using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint(config))
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

        using var response = await sendAsync(client, request, ct);

        if (!response.IsSuccessStatusCode)
        {
            string body = await response.Content.ReadAsStringAsync(ct);

            // Without the address, which the answer may repeat: an error is also sent to the error tracker, and
            // that gets no personal data (Pages/Legal/Privacy.cshtml). The callers log the account's id.
            body = any_address.Replace(body.Replace(toEmail, "(address)", StringComparison.OrdinalIgnoreCase), "(address)");
            logger.LogError("[email:resend] send failed ({Status}): {Body}", (int)response.StatusCode, body);
            throw new InvalidOperationException($"Resend returned {(int)response.StatusCode}");
        }
    }

    // HttpClient reports its timeout as a cancellation, which callers take for a visitor who left.
    private static async Task<HttpResponseMessage> sendAsync(HttpClient client, HttpRequestMessage request, CancellationToken ct)
    {
        try
        {
            return await client.SendAsync(request, ct);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("Resend did not answer in time", ex);
        }
    }
}

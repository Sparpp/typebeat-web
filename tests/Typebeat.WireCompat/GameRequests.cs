using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using Newtonsoft.Json;
using osu.Framework.IO.Network;
using WebRequest = osu.Framework.IO.Network.WebRequest;
using typebeat.Game.Online.API;
using typebeat.Game.Online.API.Requests.Responses;

namespace Typebeat.WireCompat;

/// <summary>
/// Sends one of the GAME's own API requests to the in-process server as the game puts it on the wire:
/// the <see cref="WebRequest"/> that request's own <c>CreateWebRequest</c> builds, so its URL (the
/// request's <c>Target</c> under <c>/api/v2/</c>, or a submission's under <c>/bss/</c>), its method, its query and form parameters, its raw
/// body and its content type are all the game's, plus the bearer the game adds; and the answer is read
/// through the request's own response type with the deserialiser the game's <c>OsuJsonWebRequest</c>
/// uses (<see cref="JsonConvert"/>, default settings).
///
/// <para>The framework's WebRequest sends through a private HttpClient of its own, which cannot reach the
/// in-process host, so this replays what it would send, the way <c>WebRequest.internalPerform</c> builds
/// it, rather than calling <c>Perform</c>: query parameters after a '?', a raw body alone, form parameters
/// as multipart form data under the framework's own boundary, and its headers. Every combination the
/// framework refuses (a raw body with form parameters, a custom content type on a form, files) fails the
/// test here too, so the harness is never more lenient than the game.</para>
/// </summary>
internal static class GameRequests
{
    /// <summary>Only its endpoint roots are read, while the request builds its URL.</summary>
    private static readonly DummyAPIAccess api = new DummyAPIAccess();

    // As the game's TypebeatEndpointConfiguration derives it from the root of any server but production.
    static GameRequests() => api.Endpoints.BeatmapSubmissionServiceUrl = $"{api.Endpoints.APIUrl}/bss";

    private const BindingFlags instance = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

    /// <summary>Performs the request and reads its answer as the game does; anything but a success fails the test.</summary>
    public static async Task<T> PerformAsync<T>(APIRequest<T> request, string? bearer, APIUser? localUser = null) where T : class
    {
        var (status, body, description) = await SendAsync(request, bearer, localUser);

        Assert.That((int)status, Is.InRange(200, 299), $"{description}: {(int)status} {body}");

        var response = JsonConvert.DeserializeObject<T>(body);
        Assert.That(response, Is.Not.Null, $"{description} answered nothing the game's {typeof(T).Name} reads");

        return response!;
    }

    /// <summary>
    /// Sends the request as the game would, and returns the raw answer. <paramref name="localUser"/> is the
    /// signed-in user the request reads while it builds itself (the game's <c>Perform</c> sets it from the
    /// API's local user), which a target such as the chat's <c>channels/{id}/users/{user}</c> names.
    /// </summary>
    public static async Task<(HttpStatusCode Status, string Body, string Description)> SendAsync(APIRequest request, string? bearer, APIUser? localUser = null)
    {
        request.AttachAPI(api);

        if (localUser != null)
            typeof(APIRequest).GetProperty("User", instance)!.SetValue(request, localUser);

        var web = (WebRequest)typeof(APIRequest).GetMethod("CreateWebRequest", instance)!.Invoke(request, null)!;

        var query = field<List<(string, string)>>(web, "queryParameters");
        var form = field<List<(string, string)>>(web, "formParameters");
        var raw = field<MemoryStream?>(web, "rawContent");
        var headers = field<IDictionary<string, string>>(web, "headers");

        string root = api.Endpoints.APIUrl;
        Assert.That(web.Url, Does.StartWith(root + "/api/v2/").Or.StartWith(api.Endpoints.BeatmapSubmissionServiceUrl + "/"), "the request builds its URL on the API root");

        string url = web.Url[root.Length..];

        // Exactly as osu-framework's WebRequest builds it, so the harness is never more lenient than the
        // game: the query always follows a '?' (even after one the target already has), a GET carries no
        // body, a raw body goes alone (the framework throws on form parameters beside it), and multipart is
        // sent only when there are form fields (a POST or PUT with neither sends no content at all), under
        // the framework's content type (it throws on any other).
        if (query.Count > 0)
            url += "?" + string.Join("&", query.Select(p => $"{p.Item1}={Uri.EscapeDataString(p.Item2)}"));

        Assert.That(field<System.Collections.ICollection>(web, "files"), Is.Empty, "this harness sends no files");

        using var message = new HttpRequestMessage(web.Method, url);

        if (web.Method == HttpMethod.Get)
        {
        }
        else if (raw != null)
        {
            Assert.That(form, Is.Empty, "the framework throws on a raw body with form parameters");

            message.Content = new ByteArrayContent(raw.ToArray());

            if (!string.IsNullOrEmpty(web.ContentType))
                message.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(web.ContentType);
        }
        else if (form.Count > 0)
        {
            string formContentType = frameworkConstant("form_content_type");

            Assert.That(string.IsNullOrEmpty(web.ContentType) || web.ContentType == formContentType, Is.True,
                $"the framework throws on a custom content type ({web.ContentType}) with form parameters");

            var multipart = new MultipartFormDataContent(frameworkConstant("form_boundary"));

            foreach (var (name, value) in form)
                multipart.Add(new StringContent(value), name);

            message.Content = multipart;
        }

        if (typeof(WebRequest).GetProperty("Accept", instance)!.GetValue(web) is string { Length: > 0 } accept)
            message.Headers.Accept.TryParseAdd(accept);

        foreach (var (name, value) in headers)
            message.Headers.Add(name, value);

        if (bearer != null)
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);

        using var response = await ServerFixture.Client.SendAsync(message);
        string body = await response.Content.ReadAsStringAsync();

        return (response.StatusCode, body, $"{request.GetType().Name} ({web.Method} {url})");
    }

    private static string frameworkConstant(string name)
        => (string)typeof(WebRequest).GetField(name, BindingFlags.NonPublic | BindingFlags.Static)!.GetRawConstantValue()!;

    private static T field<T>(WebRequest web, string name)
        => (T)typeof(WebRequest).GetField(name, instance)!.GetValue(web)!;
}

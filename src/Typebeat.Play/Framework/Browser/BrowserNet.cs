using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices.JavaScript;

namespace osu.Framework.Platform.Browser
{
    /// <summary>
    /// <see cref="WebException"/> on the browser runtime: the type exists (so code can catch it) but its
    /// assembly is a stub whose constructors and properties throw. The framework and the game use it to
    /// report failed requests, so the browser build makes instances without the constructor and keeps the
    /// status alongside them.
    /// </summary>
    public static partial class BrowserNet
    {
        [JSImport("requestSync", "host")]
        [return: JSMarshalAs<JSType.Object>]
        private static partial JSObject requestSync(string method, string url, [JSMarshalAs<JSType.Array<JSType.String>>] string[] headers, [JSMarshalAs<JSType.Array<JSType.Number>>] byte[]? body);

        // Headers the browser sets itself and refuses from a page.
        private static readonly HashSet<string> browser_headers = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "User-Agent", "Content-Length", "Host", "Connection", "Accept-Encoding" };

        /// <summary>
        /// Sends a request and waits for the whole response. On one thread nothing can wait for fetch, so this is a
        /// synchronous XMLHttpRequest: the page stops until it answers. Only requests the game makes synchronously come
        /// here (a few lookups); everything else goes through fetch.
        /// </summary>
        public static HttpResponseMessage Send(HttpRequestMessage request)
        {
            var headers = new List<string>();

            void addHeaders(System.Net.Http.Headers.HttpHeaders source)
            {
                foreach (var header in source)
                {
                    if (browser_headers.Contains(header.Key))
                    {
                        // The browser sends its own User-Agent; the game's goes along under another name.
                        if (header.Key.Equals("User-Agent", StringComparison.OrdinalIgnoreCase))
                        {
                            headers.Add("X-Typebeat-User-Agent");
                            headers.Add(string.Join(" ", header.Value));
                        }

                        continue;
                    }

                    headers.Add(header.Key);
                    headers.Add(string.Join(", ", header.Value));
                }
            }

            addHeaders(request.Headers);

            byte[]? body = null;

            if (request.Content != null)
            {
                addHeaders(request.Content.Headers);

                using (var content = request.Content.ReadAsStream())
                using (var buffer = new MemoryStream())
                {
                    content.CopyTo(buffer);
                    body = buffer.ToArray();
                }
            }

            JSObject result;

            try
            {
                result = requestSync(request.Method.Method, request.RequestUri!.ToString(), headers.ToArray(), body);
            }
            catch (JSException e)
            {
                throw new HttpRequestException(e.Message, e);
            }

            using (result)
            {
                int status = result.GetPropertyAsInt32("status");
                if (status == 0)
                    throw new HttpRequestException(result.GetPropertyAsString("error") ?? $"Could not reach {request.RequestUri}");

                var response = new HttpResponseMessage((HttpStatusCode)status)
                {
                    RequestMessage = request,
                    Content = new ByteArrayContent(result.GetPropertyAsByteArray("body") ?? Array.Empty<byte>()),
                };

                foreach (string line in (result.GetPropertyAsString("headers") ?? string.Empty).Split("\r\n", StringSplitOptions.RemoveEmptyEntries))
                {
                    int colon = line.IndexOf(':');
                    if (colon <= 0)
                        continue;

                    string name = line[..colon].Trim();
                    string value = line[(colon + 1)..].Trim();

                    if (!response.Headers.TryAddWithoutValidation(name, value))
                        response.Content.Headers.TryAddWithoutValidation(name, value);
                }

                return response;
            }
        }

        private static readonly ConditionalWeakTable<WebException, StrongBox<WebExceptionStatus>> statuses = new ConditionalWeakTable<WebException, StrongBox<WebExceptionStatus>>();

        private static readonly FieldInfo? message_field = typeof(Exception).GetField("_message", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo? hresult_field = typeof(Exception).GetField("_HResult", BindingFlags.Instance | BindingFlags.NonPublic);

        public static WebException WebException(string message) => WebException(message, WebExceptionStatus.UnknownError);

        public static WebException WebException(string message, WebExceptionStatus status)
        {
            if (!OperatingSystem.IsBrowser())
                return new WebException(message, status);

            var exception = (WebException)RuntimeHelpers.GetUninitializedObject(typeof(WebException));
            message_field?.SetValue(exception, message);
            hresult_field?.SetValue(exception, unchecked((int)0x80131509));
            statuses.AddOrUpdate(exception, new StrongBox<WebExceptionStatus>(status));
            return exception;
        }

        public static WebExceptionStatus Status(WebException exception)
        {
            if (!OperatingSystem.IsBrowser())
                return exception.Status;

            return statuses.TryGetValue(exception, out var status) ? status.Value : WebExceptionStatus.UnknownError;
        }

        public static WebResponse? Response(WebException exception) => OperatingSystem.IsBrowser() ? null : exception.Response;
    }
}

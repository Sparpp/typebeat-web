using System;
using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace osu.Framework.Platform.Browser
{
    /// <summary>
    /// <see cref="WebException"/> on the browser runtime: the type exists (so code can catch it) but its
    /// assembly is a stub whose constructors and properties throw. The framework and the game use it to
    /// report failed requests, so the browser build makes instances without the constructor and keeps the
    /// status alongside them.
    /// </summary>
    public static class BrowserNet
    {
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

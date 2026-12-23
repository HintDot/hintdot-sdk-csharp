using System;

namespace HintDotSdk.Core
{
    /// <summary>
    /// Sends one HTTP request. The Unity layer implements it with <c>UnityWebRequest</c>. Tests with
    /// a fake.
    /// </summary>
    public interface ITransport
    {
        /// <summary>
        /// POSTs <paramref name="json"/> as <c>application/json</c> to <paramref name="url"/> and
        /// calls <paramref name="done"/> exactly once, from any thread and possibly before returning.
        /// </summary>
        void Post(string url, string json, Action<HttpResult> done);

        /// <summary>
        /// POSTs <paramref name="jpeg"/> as <c>image/jpeg</c> to <paramref name="url"/> with the app's key in the
        /// <c>X-Api-Key</c> header, and calls <paramref name="done"/> exactly once, from any thread and possibly before
        /// returning. Used for a feedback message's screenshot.
        /// </summary>
        void PostJpeg(string url, string apiKey, byte[] jpeg, Action<HttpResult> done);
    }

    /// <summary>What a request ended with.</summary>
    public readonly struct HttpResult
    {
        /// <summary>The HTTP status. 0 when no answer came (no network, DNS, timeout, refused).</summary>
        public readonly int Status;

        /// <summary>The server's <c>Retry-After</c>, when it sent one in seconds.</summary>
        public readonly TimeSpan? RetryAfter;

        /// <summary>
        /// The answer's body as text, or <c>null</c> when there was none or the transport did not
        /// read it. Only the events the server refused are read from it.
        /// </summary>
        public readonly string Body;

        /// <summary>A result with <paramref name="status"/>, an optional <c>Retry-After</c> and body.</summary>
        public HttpResult(int status, TimeSpan? retryAfter = null, string body = null)
        {
            Status = status;
            RetryAfter = retryAfter;
            Body = body;
        }
    }
}

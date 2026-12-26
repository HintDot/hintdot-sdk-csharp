using System;
using System.Collections.Generic;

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
        /// POSTs a file to <paramref name="url"/> with the app's key in the <c>X-Api-Key</c> header and its
        /// <c>Content-Length</c>, and calls <paramref name="done"/> exactly once, from any thread and possibly before
        /// returning. Used for a feedback message's screenshot and save file. A file that cannot be read ends with
        /// status 0.
        /// </summary>
        /// <param name="url">where to send it</param>
        /// <param name="apiKey">the app's key</param>
        /// <param name="contentType">the body's type, as <c>image/jpeg</c></param>
        /// <param name="headers">further headers, may be <c>null</c>. Their values are ASCII</param>
        /// <param name="body">the bytes to send, or <c>null</c> to send the file at <paramref name="path"/></param>
        /// <param name="path">a file to send, read from disk as it goes, when <paramref name="body"/> is <c>null</c></param>
        /// <param name="done">called with the result</param>
        void PostFile(string url, string apiKey, string contentType, IDictionary<string, string> headers, byte[] body,
            string path, Action<HttpResult> done);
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
        /// read it. The events the server refused are read from it, and why it refused a feedback file.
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

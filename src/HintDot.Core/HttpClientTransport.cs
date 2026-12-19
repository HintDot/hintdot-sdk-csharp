using System;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;

namespace HintDotSdk.Core
{
    /// <summary>
    /// Sends with <c>System.Net.Http.HttpClient</c> on the thread pool, so it answers while the calling thread waits.
    /// Made for <see cref="HintDotHost.QuitTransport"/>: Unity's <c>UnityWebRequest</c> answers in the player loop,
    /// which a quit that waits blocks. Thread-safe. Never throws from <see cref="Post"/>.
    /// </summary>
    public sealed class HttpClientTransport : ITransport
    {
        private readonly HttpClient client;

        /// <param name="timeout">how long a request may take before it counts as no answer (status 0)</param>
        public HttpClientTransport(TimeSpan timeout)
        {
            client = new HttpClient { Timeout = timeout };
        }

        /// <inheritdoc />
        public void Post(string url, string json, Action<HttpResult> done)
        {
            Task<HttpResult> request;
            try
            {
                var content = new StringContent(json, Encoding.UTF8, "application/json");
                /* Off the calling thread from the start: the caller may block on the answer. */
                request = Task.Run(() => Send(url, content));
            }
            catch (Exception)
            {
                done(new HttpResult(0));
                return;
            }

            request.ContinueWith(t => done(t.Status == TaskStatus.RanToCompletion ? t.Result : new HttpResult(0)),
                TaskScheduler.Default);
        }

        private async Task<HttpResult> Send(string url, HttpContent content)
        {
            try
            {
                using (content)
                using (HttpResponseMessage response = await client.PostAsync(url, content).ConfigureAwait(false))
                {
                    string body = response.Content == null
                        ? null
                        : await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                    return new HttpResult((int)response.StatusCode, response.Headers.RetryAfter?.Delta, body);
                }
            }
            catch (Exception)
            {
                /* No server, DNS, TLS or the timeout: no answer. */
                return new HttpResult(0);
            }
        }
    }
}

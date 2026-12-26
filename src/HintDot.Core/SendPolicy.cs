using System;

namespace HintDotSdk.Core
{
    /// <summary>What to do with a batch after a send attempt.</summary>
    public enum SendAction
    {
        /// <summary>Stored or a known repeat: delete the file, send the next one.</summary>
        Delete,

        /// <summary>Rejected for good: delete the file without retrying, and say why.</summary>
        Drop,

        /// <summary>Too large: split the file in two and send the halves.</summary>
        Split,

        /// <summary>The key is unknown or was replaced: keep the queue, send nothing until the next launch.</summary>
        Stop,

        /// <summary>Not received: keep the file and try it again after <see cref="SendDecision.Delay"/>.</summary>
        Retry,
    }

    /// <summary>A <see cref="SendAction"/> and, for <see cref="SendAction.Retry"/>, how long to wait.</summary>
    public readonly struct SendDecision
    {
        /// <summary>What to do.</summary>
        public readonly SendAction Action;

        /// <summary>The wait before the next attempt. Zero for every action but <see cref="SendAction.Retry"/>.</summary>
        public readonly TimeSpan Delay;

        /// <summary>A decision to <paramref name="action"/>, waiting <paramref name="delay"/> first.</summary>
        public SendDecision(SendAction action, TimeSpan delay)
        {
            Action = action;
            Delay = delay;
        }
    }

    /// <summary>
    /// The answer to a send attempt, by status code (modelled on
    /// PostHog's Unity SDK, with Mixpanel-like minute-scale backoff because an offline PC game stays
    /// offline for hours).
    /// </summary>
    /// <remarks>Pure: the random source is passed in. Thread-safe when <c>random</c> is not shared.</remarks>
    public static class SendPolicy
    {
        /// <summary>The wait after the first failure.</summary>
        public static readonly TimeSpan FirstBackoff = TimeSpan.FromSeconds(30);

        /// <summary>The longest wait between attempts.</summary>
        public static readonly TimeSpan MaxBackoff = TimeSpan.FromMinutes(15);

        /*
         * Why a send failed, for the log: the HTTP status, or the server that gave no answer. The address shows the
         * usual mistake, a forgotten port. Without the path, and without a user and password an address may hold.
         */
        internal static string Failure(int status, string url)
        {
            if (status != 0)
            {
                return "HTTP " + status;
            }

            return Uri.TryCreate(url, UriKind.Absolute, out Uri at)
                ? "no answer from " + at.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped)
                : "no answer from " + url;
        }

        /// <summary>
        /// Decides by <paramref name="result"/>: 2xx delete. 401 stop. 413 split. 0, 408, 429 and 5xx
        /// retry. Any other status drop.
        /// </summary>
        /// <param name="result">the attempt's outcome</param>
        /// <param name="failures">failed attempts in a row, this one included, from 1</param>
        /// <param name="random">the jitter source</param>
        public static SendDecision Decide(HttpResult result, int failures, Random random)
        {
            int status = result.Status;
            if (status >= 200 && status < 300)
            {
                return new SendDecision(SendAction.Delete, TimeSpan.Zero);
            }

            if (status == 401)
            {
                return new SendDecision(SendAction.Stop, TimeSpan.Zero);
            }

            if (status == 413)
            {
                return new SendDecision(SendAction.Split, TimeSpan.Zero);
            }

            if (status == 0 || status == 408 || status == 429 || status >= 500)
            {
                TimeSpan delay = Backoff(failures, random);
                if (result.RetryAfter.HasValue && result.RetryAfter.Value > delay)
                {
                    delay = result.RetryAfter.Value;
                }

                return new SendDecision(SendAction.Retry, delay);
            }

            return new SendDecision(SendAction.Drop, TimeSpan.Zero);
        }

        /// <summary>
        /// 30 s after the first failure, doubling to at most 15 minutes, then spread by ±20 % so that
        /// players who lost the connection together do not come back together. Never above the cap.
        /// </summary>
        public static TimeSpan Backoff(int failures, Random random)
        {
            double seconds = FirstBackoff.TotalSeconds * Math.Pow(2, Math.Max(0, Math.Min(failures, 20) - 1));
            seconds = Math.Min(seconds, MaxBackoff.TotalSeconds);
            seconds *= 0.8 + 0.4 * random.NextDouble();
            return TimeSpan.FromSeconds(Math.Min(seconds, MaxBackoff.TotalSeconds));
        }
    }
}

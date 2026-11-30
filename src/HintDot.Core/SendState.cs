using System;

namespace HintDotSdk.Core
{
    /// <summary>Where a <see cref="Dispatcher"/> stands: its last answer, a running backoff, a stop.</summary>
    public readonly struct SendState
    {
        /// <summary>
        /// The HTTP status of the last answer in this run, 0 when no answer came. <c>null</c> before the first
        /// attempt ended.
        /// </summary>
        public readonly int? LastStatus;

        /// <summary>When the last attempt ended, device time in UTC. <c>null</c> before the first.</summary>
        public readonly DateTime? LastAnswerAt;

        /// <summary>The next attempt's earliest time during a backoff, device time in UTC. <c>null</c> without one.</summary>
        public readonly DateTime? RetryAt;

        /// <summary>True once the server answered 401: nothing is sent until the next launch.</summary>
        public readonly bool Stopped;

        /// <summary>A state with these values.</summary>
        public SendState(int? lastStatus, DateTime? lastAnswerAt, DateTime? retryAt, bool stopped)
        {
            LastStatus = lastStatus;
            LastAnswerAt = lastAnswerAt;
            RetryAt = retryAt;
            Stopped = stopped;
        }
    }
}

using System;

namespace HintDotSdk.Core
{
    /// <summary>
    /// What the SDK holds and how sending goes, for a developer's debug overlay. A snapshot: it does not change
    /// after it was taken. The default value is an SDK that has not started.
    /// </summary>
    public readonly struct HintDotStatus
    {
        /// <summary>Events on disk or buffered, waiting to be sent.</summary>
        public readonly int Queued;

        /// <summary>The last send attempt, a running backoff and a stop.</summary>
        public readonly SendState Sending;

        /// <summary>A status with these values.</summary>
        public HintDotStatus(int queued, SendState sending)
        {
            Queued = queued;
            Sending = sending;
        }
    }
}

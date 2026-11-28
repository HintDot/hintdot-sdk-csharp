using System;

namespace HintDotSdk.Core
{
    /// <summary>
    /// The device clock. Injected so that sessions, backoff and queue ages can be tested without
    /// waiting.
    /// </summary>
    public interface IClock
    {
        /// <summary>The current device time, UTC. May be wrong or jump: the server corrects it.</summary>
        DateTime UtcNow { get; }
    }

    /// <summary>The real device clock.</summary>
    public sealed class SystemClock : IClock
    {
        /// <summary>The single instance. The class has no state.</summary>
        public static readonly SystemClock Instance = new SystemClock();

        private SystemClock()
        {
        }

        /// <inheritdoc />
        public DateTime UtcNow => DateTime.UtcNow;
    }
}

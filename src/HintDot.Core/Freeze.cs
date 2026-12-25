using System;

namespace HintDotSdk.Core
{
    /// <summary>A freeze the game came back from: how long the main thread did not tick while the game was in front.</summary>
    public readonly struct Freeze
    {
        /// <param name="since">the last tick before the freeze, UTC</param>
        /// <param name="duration">from that tick to the next one</param>
        public Freeze(DateTime since, TimeSpan duration)
        {
            Since = since;
            Duration = duration;
        }

        /// <summary>The last tick before the freeze, UTC.</summary>
        public DateTime Since { get; }

        /// <summary>From <see cref="Since"/> to the tick that ended the freeze.</summary>
        public TimeSpan Duration { get; }
    }
}

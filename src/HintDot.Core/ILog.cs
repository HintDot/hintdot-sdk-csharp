namespace HintDotSdk.Core
{
    /// <summary>
    /// Where the SDK reports what it drops or refuses and, with <see cref="HintDotConfig.VerboseLog"/>, what it
    /// does. The Unity layer routes it to the console. Implementations must accept calls from any thread.
    /// </summary>
    public interface ILog
    {
        /// <summary>Something the developer should fix: an invalid event, a rejected key.</summary>
        void Warn(string message);

        /// <summary>
        /// What the SDK did: an event queued, a batch sent. Called only while
        /// <see cref="HintDotConfig.VerboseLog"/> is on.
        /// </summary>
        void Info(string message);
    }

    /// <summary>Discards everything.</summary>
    public sealed class NullLog : ILog
    {
        /// <summary>The single instance. The class has no state.</summary>
        public static readonly NullLog Instance = new NullLog();

        private NullLog()
        {
        }

        /// <inheritdoc />
        public void Warn(string message)
        {
        }

        /// <inheritdoc />
        public void Info(string message)
        {
        }
    }
}

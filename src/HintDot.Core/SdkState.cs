using System;
using System.Collections.Generic;

namespace HintDotSdk.Core
{
    /// <summary>The player's answer to the developer's consent dialog.</summary>
    public enum HintDotConsent
    {
        /// <summary>Not asked yet, or not answered: full mode holds the events in memory until the answer.</summary>
        Unknown,

        /// <summary>The player agreed.</summary>
        Granted,

        /// <summary>The player refused or withdrew: full mode collects nothing, anonymous mode goes on as before.</summary>
        Denied,
    }

    /// <summary>A session as last saved: what recovery needs when the game was killed.</summary>
    public sealed class SessionSnapshot
    {
        /// <summary>The session id (UUID v7).</summary>
        public string Id;

        /// <summary>When it started, device time UTC.</summary>
        public DateTime StartedAt;

        /// <summary>The last moment the game was in the foreground, device time UTC.</summary>
        public DateTime LastActivity;

        /// <summary>Milliseconds the game was active (focused and not paused) so far.</summary>
        public long EngagedMs;

        /// <summary>The <c>seq</c> of the session's next event.</summary>
        public long NextSeq;

        /// <summary>
        /// Set while the main thread is frozen (<see cref="HangWatch"/>): the last tick before the freeze,
        /// device time UTC. <c>null</c> otherwise.
        /// </summary>
        public DateTime? StalledSince;

        /// <summary>
        /// The process the session was last saved in (<see cref="HintDotHost.ProcessId"/>), to find the system's
        /// record of its end. 0 when not known.
        /// </summary>
        public int ProcessId;

        /// <summary>
        /// The seconds of play by frames counted in each (<see cref="FrameStats.Histogram"/>), so a recovered
        /// session sends its frame rate. <c>null</c> when none were counted.
        /// </summary>
        public long[] FrameSeconds;

        /// <summary>The game's quality level as last handed in (<see cref="HintDotClient.SetQuality"/>). <c>null</c> when none was.</summary>
        public string Quality;

        /// <summary>The memory the game took, so a recovered session sends it. <c>null</c> when none was read.</summary>
        public MemorySnapshot Memory;

        /// <summary>How the game started. <c>null</c> for a session that did not begin with its process.</summary>
        public GameStart Start;
    }

    /// <summary>What the SDK keeps between launches in <c>state.json</c>.</summary>
    public sealed class SdkState
    {
        /// <summary>The player's consent answer. Stored even when it is "no", so the next launch keeps it.</summary>
        public HintDotConsent Consent;

        /// <summary>The install id, full mode after consent only. Otherwise <c>null</c>.</summary>
        public string InstallId;

        /// <summary>
        /// The random id anonymous events carry instead of an install id (<c>anon_id</c>), so the server tells
        /// devices apart without their IP. Replaced at the start of each UTC week, deleted by a "yes" in full
        /// mode, a withdrawal and an opt-out. <c>null</c> until the first anonymous event.
        /// </summary>
        public string AnonId;

        /// <summary>The Monday (UTC, <c>yyyy-MM-dd</c>) of the week <see cref="AnonId"/> was made for. <c>null</c> with it.</summary>
        public string AnonWeek;

        /// <summary>True once <c>first_launch</c> was queued for this install.</summary>
        public bool FirstLaunchSent;

        /// <summary>The game version of the last session. <c>null</c> before the first one.</summary>
        public string Version;

        /// <summary>The build id of the last session. <c>null</c> before the first one.</summary>
        public string Build;

        /// <summary>Sessions of this install id, counting the one consent was given in. 0 without an id.</summary>
        public long SessionCount;

        /// <summary>
        /// True while the player has opted out of all collection, the anonymous kind included. Stored, so
        /// later launches stay silent.
        /// </summary>
        public bool OptedOut;

        /// <summary>The open session, or <c>null</c> when the last one ended properly.</summary>
        public SessionSnapshot Session;

        /// <summary>
        /// The install's counts per level, by the <c>level</c> property as text: what <c>attempt</c> and
        /// <c>passes</c> on the level events are made of. At most <see cref="HintDotClient.MaxCountedLevels"/>.
        /// Never <c>null</c>.
        /// </summary>
        public Dictionary<string, LevelCount> Levels = new Dictionary<string, LevelCount>();

        /// <summary>
        /// The app's data epoch as the server last named it (<c>data_epoch</c> in its answer, epoch milliseconds):
        /// the data <see cref="Levels"/> were counted for. <c>null</c> before the first answer that names one.
        /// </summary>
        public long? DataEpoch;
    }

    /// <summary>One level's counts on this install.</summary>
    public sealed class LevelCount
    {
        /// <summary>The <c>level_start</c> events sent for the level.</summary>
        public long Starts;

        /// <summary>The <c>level_complete</c> events sent for the level.</summary>
        public long Passes;
    }
}

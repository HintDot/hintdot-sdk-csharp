using System;
using System.Collections.Generic;

namespace HintDotSdk.Core
{
    /// <summary>How the SDK identifies the player.</summary>
    public enum HintDotMode
    {
        /// <summary>
        /// Waits for the player's answer: nothing is stored or sent before it. An install id once the player
        /// agrees (retention and returning players). Nothing at all after a refusal or a withdrawal.
        /// </summary>
        Full,

        /// <summary>
        /// Never an identifier on the device, whatever the player answers: the server counts players
        /// by a salted hash. No retention. Every player from the start: the developer's choice for the whole
        /// game, which needs a consent-free legal basis, never a fallback after a player's refusal.
        /// </summary>
        Anonymous,
    }

    /// <summary>
    /// What the client reports of the game's faults and log. Each level sends what the ones before it send.
    /// </summary>
    public enum HintDotReportLevel
    {
        /// <summary>Nothing: no exception and no log line.</summary>
        None,

        /// <summary>Unhandled exceptions only, no log lines.</summary>
        Exceptions,

        /// <summary>Adds logged errors and failed assertions, as <c>error</c> events.</summary>
        Errors,

        /// <summary>Adds warnings, as <c>warning</c> events.</summary>
        Warnings,

        /// <summary>Adds every other log line, as <c>log</c> events.</summary>
        Logs,
    }

    /// <summary>The kind of a line of the game's log, as the engine names it.</summary>
    public enum HintDotLogType
    {
        /// <summary>A logged error: an <c>error</c> event of type <c>LogError</c>.</summary>
        Error,

        /// <summary>A failed assertion: an <c>error</c> event of type <c>LogAssert</c>.</summary>
        Assert,

        /// <summary>A warning: a <c>warning</c> event.</summary>
        Warning,

        /// <summary>Any other line: a <c>log</c> event.</summary>
        Log,
    }

    /// <summary>What the developer configures and what the game reports about itself.</summary>
    public sealed class HintDotConfig
    {
        /// <summary>The app's ingestion key from the dashboard.</summary>
        public string ApiKey;

        /// <summary>The service's base URL, <c>https://api.hintdot.com</c>.</summary>
        public string Endpoint;

        /// <summary>The identification mode.</summary>
        public HintDotMode Mode = HintDotMode.Full;

        /// <summary>The game's version (<c>Application.version</c>).</summary>
        public string AppVersion = string.Empty;

        /// <summary>
        /// The build id (<c>Application.buildGUID</c>). A change with the same version is an update too.
        /// Empty when unknown (the Editor): then only the version decides, and the last known build is kept.
        /// </summary>
        public string Build = string.Empty;

        /// <summary>The platform tag: <c>windows</c>, <c>macos</c> or <c>linux</c>.</summary>
        public string Platform = string.Empty;

        /// <summary>The SDK and its version, <c>unity/0.1.0</c>.</summary>
        public string Sdk = string.Empty;

        /// <summary>The game engine's name in lower case (<c>unity</c>), sent on every event. Empty when unknown.</summary>
        public string Engine = string.Empty;

        /// <summary>The engine's version as it reports it (<c>Application.unityVersion</c>), sent on every event.</summary>
        public string EngineVersion = string.Empty;

        /// <summary>True in the Editor and development builds: queued events are sent every 2 seconds. Stays on the device.</summary>
        public bool Debug;

        /// <summary>
        /// What <see cref="HintDotClient.ReportError"/> and <see cref="HintDotClient.ReportLog"/> send.
        /// <see cref="HintDotReportLevel.None"/> sends nothing, <see cref="HintDotReportLevel.Exceptions"/> only
        /// exceptions. Default <see cref="HintDotReportLevel.Warnings"/>: exceptions, errors, failed assertions and
        /// warnings, no other lines.
        /// </summary>
        public HintDotReportLevel ReportLevel = HintDotReportLevel.Warnings;

        /// <summary>
        /// True to tell <see cref="ILog.Info"/> about every event queued or dropped and every send's
        /// outcome, in any build. Off by default: warnings only.
        /// </summary>
        public bool VerboseLog;

        /// <summary>
        /// Whether <see cref="HintDotClient.Frame"/> counts frames, so <c>session_end</c> carries the session's
        /// frame rate. On by default: one counter per frame on the main thread.
        /// </summary>
        public bool CollectFps = true;

        /// <summary>
        /// Whether <see cref="HintDotClient.Memory"/> counts readings, so <c>session_end</c> carries the memory the
        /// game took. On by default: one reading a second.
        /// </summary>
        public bool CollectMemory = true;

        /// <summary>
        /// Whether the first session of a process carries how the game started
        /// (<see cref="HintDotClient.FirstFrame"/>, <see cref="HintDotClient.GameReady"/>). On by default.
        /// </summary>
        public bool CollectStartup = true;

        /// <summary>
        /// Whether a feedback message's save file waits for an unmetered connection (Wi-Fi, Ethernet) before it is
        /// uploaded, so a player's mobile data is not spent on a large file. On by default. The message and its
        /// screenshot never wait. See <see cref="HintDotHost.IsUnmetered"/>.
        /// </summary>
        public bool SaveFilesOnWifiOnly = true;

        /// <summary>
        /// The most space, in megabytes, that the pictures and saves of feedback messages take on the player's disk while
        /// they wait to be sent. Default 200. Past it the oldest file is dropped with a warning, and its message still
        /// goes. The files of the newest message are kept whatever their size. Without consent files wait in memory
        /// instead, at most 25 MB of them. How large one file may be is the server's to say.
        /// </summary>
        public int MaxFeedbackFilesMb = 200;

        /// <summary>
        /// How long <see cref="HintDotClient.Quit"/> may wait in all for the answers to what it sends through
        /// <see cref="HintDotHost.QuitTransport"/>. Default 2 seconds. Zero or less starts the send and does not
        /// wait. The wait ends at the last answer, so a quit on a good network is delayed by its request only.
        /// </summary>
        public TimeSpan QuitSendWait = DefaultQuitSendWait;

        /// <summary>The default of <see cref="QuitSendWait"/>, 2 seconds.</summary>
        public static readonly TimeSpan DefaultQuitSendWait = TimeSpan.FromSeconds(2);
    }

    /// <summary>
    /// What the SDK needs from its surroundings. The Unity layer passes Unity's. Tests pass fakes.
    /// </summary>
    public sealed class HintDotHost
    {
        /// <summary>The device clock.</summary>
        public IClock Clock = SystemClock.Instance;

        /// <summary>Sends requests.</summary>
        public ITransport Transport;

        /// <summary>
        /// Sends what is queued when the game quits (<see cref="HintDotClient.Quit"/>), while the quitting thread
        /// waits: it must answer off that thread (<see cref="HttpClientTransport"/>). <c>null</c> sends nothing on a
        /// quit, and the next launch sends it.
        /// </summary>
        public ITransport QuitTransport;

        /// <summary>False while the device has no network at all (<c>internetReachability</c>).</summary>
        public Func<bool> IsOnline = () => true;

        /// <summary>
        /// False while the connection is metered (mobile data): a save file then waits when
        /// <see cref="HintDotConfig.SaveFilesOnWifiOnly"/> is on. True by default, for a desktop.
        /// </summary>
        public Func<bool> IsUnmetered = () => true;

        /// <summary>
        /// The root for the SDK's files (<c>Application.persistentDataPath</c>). The SDK uses
        /// <c>hintdot/&lt;key hash&gt;/</c> inside it.
        /// </summary>
        public string DataDirectory;

        /// <summary>Where warnings go.</summary>
        public ILog Log = NullLog.Instance;

        /// <summary>
        /// The hardware and OS properties for <c>session_start</c> (<c>os_version</c>, <c>cpu</c>,
        /// <c>gpu</c> …). Called once per session, on the thread that starts it.
        /// </summary>
        public Func<IDictionary<string, object>> DeviceProps = () => new Dictionary<string, object>();

        /// <summary>The backoff jitter.</summary>
        public Random Random = new Random();

        /// <summary>
        /// True to write queued events to disk on a background thread. False writes them at each
        /// <see cref="HintDotClient.Tick"/>, which tests rely on.
        /// </summary>
        public bool BackgroundWrites = true;

        /// <summary>
        /// The folder Unity's crash handler writes this run's report to
        /// (<c>UnityEngine.Windows.CrashReporting.crashReportFolder</c>), read when a session was left open
        /// to tell a crash from a kill. <c>null</c> where there is none (other platforms, the Editor).
        /// </summary>
        public string CrashFolder;

        /// <summary>This run's process id where <see cref="RecentExits"/> tells of ended runs, else 0.</summary>
        public int ProcessId;

        /// <summary>
        /// The system's records of how recent runs of the game ended (<c>getHistoricalProcessExitReasons</c> on
        /// Android 11 and later), read once when a session was left open, on the thread that calls
        /// <see cref="HintDotClient.Start"/>. <c>null</c> where the system keeps none. When it throws, the
        /// session ends as without records.
        /// </summary>
        public Func<IReadOnlyList<ProcessExit>> RecentExits;

        /// <summary>
        /// True to watch for freezes (<see cref="HangWatch"/>). False in the Editor, where breakpoints and
        /// domain reloads stop the main thread on purpose. The watch runs on its own thread only when
        /// <see cref="BackgroundWrites"/> is on. Tests call <see cref="HangWatch.Check"/> by hand.
        /// </summary>
        public bool WatchHangs;
    }
}

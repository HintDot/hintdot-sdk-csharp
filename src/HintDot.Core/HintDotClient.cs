using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace HintDotSdk.Core
{
    /// <summary>
    /// The engine-free SDK: consent, sessions, automatic events, the disk queue and sending.
    /// The Unity layer owns one instance and forwards the
    /// application's lifecycle to it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Call <see cref="Start"/> once, then <see cref="Tick"/> every frame or so from the main thread,
    /// and <see cref="OnFocus"/>, <see cref="OnPause"/> and <see cref="Quit"/> as Unity reports them.
    /// <see cref="Frame"/> once per rendered frame counts the frame rate, <see cref="Memory"/> beside it the memory.
    /// <see cref="FirstFrame"/> and <see cref="GameReady"/> time the start of the game.
    /// <see cref="Track"/>, <see cref="ReportError"/>, <see cref="SendFeedback"/> and <see cref="AddLogLine"/> may be
    /// called from any thread. Calls before
    /// <see cref="Start"/> or after <see cref="Quit"/> are ignored.
    /// </para>
    /// <para>
    /// Full mode collects nothing until the player answers <see cref="SetConsent"/>: events before the answer are
    /// dropped, nothing is kept in memory, written to disk or sent. <c>true</c> makes a new install id and starts a
    /// session with it. <c>false</c> deletes the id and its queue after an earlier <c>true</c>, and stops
    /// collecting. Anonymous mode collects from <see cref="Start"/> without an identifier, whatever the answer.
    /// <see cref="SetOptOut"/> with <c>true</c> stops all collection in either mode.
    /// </para>
    /// <para>Never throws for bad input or I/O: problems go to <see cref="HintDotHost.Log"/>. Thread-safe.</para>
    /// </remarks>
    public sealed class HintDotClient : IDisposable
    {
        /// <summary>The ingestion path under <see cref="HintDotConfig.Endpoint"/>.</summary>
        public const string IngestPath = "/v1/events";

        /// <summary>How often the open session is saved for recovery after a crash.</summary>
        public static readonly TimeSpan SaveInterval = TimeSpan.FromSeconds(10);

        /// <summary>
        /// A memory peak this much above the last saved one, in MB, saves the session at once: the jump right before
        /// an out-of-memory crash is not lost to <see cref="SaveInterval"/>.
        /// </summary>
        public const int MemorySaveStepMb = 64;

        /// <summary>How often queued events are sent in a release build.</summary>
        public static readonly TimeSpan SendInterval = TimeSpan.FromSeconds(30);

        /// <summary>How often queued events are sent in the Editor and development builds.</summary>
        public static readonly TimeSpan DebugSendInterval = TimeSpan.FromSeconds(2);

        /// <summary>
        /// The longest a focused session goes without an event: after this long with none, a
        /// <c>heartbeat</c> tells the server the session is still played, so a
        /// realtime view keeps counting it. It is sent with the next tick rather than at the next
        /// <see cref="SendInterval"/>. The server counts a session silent after 90 seconds with no event,
        /// which leaves room for one late send, not for three missed keep-alives.
        /// </summary>
        public static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(30);

        /// <summary>
        /// The event that says how often an error came again in its session: the error's <c>event_id</c> as
        /// <c>error_event_id</c> and the total so far as <c>repeats</c>. The server keeps it apart from the game's events.
        /// </summary>
        public const string ErrorRepeatEvent = "error_repeat";

        /// <summary>
        /// How often the errors that came again are counted to the server while they go on. Also when the player steps
        /// away and at the session's end, so a killed game loses at most this much of the count.
        /// </summary>
        public static readonly TimeSpan RepeatInterval = TimeSpan.FromMinutes(1);

        /// <summary>The recommended event for starting a level, with <c>level</c>.</summary>
        public const string LevelStartEvent = "level_start";

        /// <summary>The recommended event for completing a level, with <c>level</c> and optional <c>time_sec</c>.</summary>
        public const string LevelCompleteEvent = "level_complete";

        /// <summary>The recommended event for failing a level, with <c>level</c> and optional <c>reason</c>.</summary>
        public const string LevelFailEvent = "level_fail";

        /// <summary>
        /// The property the SDK adds to each level event: the start's number among the install's starts of the
        /// level, from 1. An outcome carries its start's number, 0 before any start.
        /// </summary>
        public const string AttemptProp = "attempt";

        /// <summary>
        /// The property the SDK adds to each level event: the install's completes of the level before it. Above 0
        /// on a start is a replay of a level already passed.
        /// </summary>
        public const string PassesProp = "passes";

        /// <summary>
        /// The most distinct levels the SDK counts. A level event of a further level is sent without
        /// <see cref="AttemptProp"/> and <see cref="PassesProp"/>, with one warning.
        /// </summary>
        public const int MaxCountedLevels = 1000;

        /// <summary>The name of the SDK's keep-alive event.</summary>
        public const string HeartbeatEvent = "heartbeat";

        /// <summary>
        /// The name of the event for a freeze the game came back from: <c>duration_ms</c>, and <c>loading</c> when
        /// <see cref="SetLoading"/> was on during it. Its time is the last tick before the freeze.
        /// </summary>
        public const string FreezeEvent = "freeze";

        /// <summary>The most <see cref="FreezeEvent"/> events a session sends. Further freezes are not reported.</summary>
        public const int MaxFreezesPerSession = 20;

        /// <summary>
        /// The name of the event a native crash is reported with on the next launch: <c>code</c>,
        /// <c>module</c>, <c>offset</c> and, for an access violation, <c>access</c> and <c>address</c>, with
        /// the crashed run's stack and last log lines.
        /// </summary>
        public const string CrashEvent = "crash";

        private readonly HintDotConfig config;
        private readonly HintDotHost host;
        private readonly ILog log;
        private readonly StateStore store;
        private readonly EventQueue queue;
        private readonly Dispatcher dispatcher;
        private readonly AttachmentUploads attachments;

        /* The picture KeepScreenshot took for the next message, null when none. */
        private byte[] keptScreenshot;

        /* The game's save provider (SetFeedbackSaveProvider), null when none. */
        private Func<HintDotSave> saveProvider;

        /* The one that needs time (SetFeedbackSaveProviderAsync), null when none. At most one of the two is set. */
        private Func<CancellationToken, Task<HintDotSave>> asyncSaveProvider;

        /* The save CaptureFeedbackSave took for the next message, null when none. */
        private SaveCapture keptSave;
        private readonly SessionTracker tracker = new SessionTracker();
        private readonly ErrorFilter errors = new ErrorFilter();

        /* Warnings and other log lines have caps of their own, so they never crowd out the errors. */
        private readonly ErrorFilter warnings = new ErrorFilter();
        private readonly ErrorFilter logs = new ErrorFilter();
        private readonly object gate = new object();
        private readonly FrameStats frameStats = new FrameStats();
        private readonly MemoryStats memoryStats = new MemoryStats();

        /* The memory peak in the session as last saved, in MB. */
        private long savedPeakMb;

        /*
         * How the game started, held while the first session of the process is open. Null in every other session, and
         * in a process whose player had not allowed collecting when it began: nothing from before a yes is kept.
         */
        private GameStart gameStart;
        private readonly LogTail logTail = new LogTail();

        /* When this run's last messages were sent, for FeedbackRules.MaxPerMinute. */
        private readonly Queue<DateTime> feedbackSent = new Queue<DateTime>();
        private bool feedbackLimitWarned;

        private QueueWriter writer;
        private bool levelsFullWarned;

        /* The level of the session's open start, null when its last level event was an outcome or none was sent. */
        private string openLevel;
        private HangWatch hangs;
        private bool stallRecorded;
        private SdkState state = new SdkState();

        /* The data epoch of the state last saved, -1 for none: read by the dispatcher as it builds a batch, without the gate. */
        private long sentEpoch = -1;
        private bool started;
        private bool closed;
        private DateTime lastSave;
        private DateTime lastEmit;
        private DateTime lastRepeats;
        private bool loading;

        /* Loading was on at some moment since the last tick: a blocking load begins and ends between two ticks. */
        private bool loadedSinceBeat;
        private int freezesSent;
        private string quality;

        /// <exception cref="ArgumentException">the key, endpoint, data folder or transport is missing</exception>
        public HintDotClient(HintDotConfig config, HintDotHost host)
            : this(config, host, null)
        {
        }

        /* Tests pass makeQueue, given the queue folder, for a queue whose files fail as chosen. Null: the real one. */
        internal HintDotClient(HintDotConfig config, HintDotHost host, Func<string, EventQueue> makeQueue)
        {
            if (config == null || string.IsNullOrEmpty(config.ApiKey) || string.IsNullOrEmpty(config.Endpoint))
            {
                throw new ArgumentException("An API key and an endpoint are required.");
            }

            if (host == null || host.Transport == null || string.IsNullOrEmpty(host.DataDirectory))
            {
                throw new ArgumentException("A transport and a data folder are required.");
            }

            this.config = config;
            this.host = host;
            log = host.Log ?? NullLog.Instance;
            Directory = Path.Combine(host.DataDirectory, "hintdot", KeyHash(config.ApiKey));
            store = new StateStore(Directory, log);
            string queueFolder = Path.Combine(Directory, "queue");
            queue = makeQueue != null ? makeQueue(queueFolder) : new EventQueue(queueFolder, host.Clock, log);
            Func<bool> isUnmetered = host.IsUnmetered ?? (() => true);
            attachments = new AttachmentUploads(Path.Combine(Directory, "screenshots"), SaveFolder, config.Endpoint,
                config.ApiKey, host.Transport, host.Clock, host.IsOnline,
                () => !config.SaveFilesOnWifiOnly || isUnmetered(), log, host.Random, Info,
                config.MaxFeedbackFilesMb * AttachmentUploads.Megabyte);
            dispatcher = new Dispatcher(queue, host.Transport, host.Clock, host.IsOnline, log, host.Random,
                new DispatcherSettings
                {
                    Url = config.Endpoint.TrimEnd('/') + IngestPath,
                    ApiKey = config.ApiKey,
                    Sdk = config.Sdk,
                    Interval = config.Debug ? DebugSendInterval : SendInterval,
                    Verbose = config.VerboseLog,
                    DataEpoch = OnDataEpoch,
                    DataEpochChanged = OnDataEpochChanged,
                    KnownDataEpoch = () => Interlocked.Read(ref sentEpoch) is long epoch && epoch >= 0 ? epoch : (long?)null,
                    Stored = attachments.Stored,
                    Dropped = attachments.Dropped,
                });
        }

        /// <summary>
        /// This app key's folder: <c>state.json</c> and <c>queue/</c>. One folder per key, so two
        /// games on one PC never share a queue.
        /// </summary>
        public string Directory { get; }

        /// <summary>The player's stored consent answer.</summary>
        public HintDotConsent Consent
        {
            get
            {
                lock (gate)
                {
                    return state.Consent;
                }
            }
        }

        /// <summary>True while the player has opted out of all collection (<see cref="SetOptOut"/>).</summary>
        public bool OptedOut
        {
            get
            {
                lock (gate)
                {
                    return state.OptedOut;
                }
            }
        }

        /// <summary>The queue, for the Unity layer's diagnostics and for tests.</summary>
        public EventQueue Queue => queue;

        /// <summary>
        /// What is queued and how sending goes. Reads the queue folder, so call it at most a few times a
        /// second, not every frame. Any thread.
        /// </summary>
        public HintDotStatus Status()
        {
            return new HintDotStatus(queue.Count(), dispatcher.State);
        }

        /// <summary>
        /// The freeze watch, for tests: <c>null</c> until collecting starts, and always when
        /// <see cref="HintDotHost.WatchHangs"/> is off.
        /// </summary>
        public HangWatch Hangs => hangs;

        /// <summary>
        /// Loads the stored state and, unless the player opted out, said no, or has not answered in full mode, ends a
        /// session the previous run left open
        /// (<c>reason: recovered</c>, with its <c>cause</c>: <c>crash</c> when
        /// <see cref="HintDotHost.CrashFolder"/> holds a crash report written since it started, <c>hang</c> when
        /// the game was frozen at the end, else <c>unknown</c>) and starts a new one. Idempotent.
        /// </summary>
        public void Start()
        {
            lock (gate)
            {
                if (started)
                {
                    return;
                }

                started = true;
                state = store.Load();
                Interlocked.Exchange(ref sentEpoch, state.DataEpoch ?? -1);
                attachments.Load();
                if (!Collecting)
                {
                    queue.Clear();
                    attachments.Clear();
                    return;
                }

                StartHelpers();
                if (config.CollectStartup)
                {
                    /* Before Begin, which stores this build as the last one started. */
                    gameStart = new GameStart
                    {
                        FirstOfBuild = !string.IsNullOrEmpty(config.Build) && state.Build != config.Build,
                    };
                }

                Begin(host.Clock.UtcNow);
            }
        }

        /// <summary>
        /// Queues a custom event. Dropped with a warning when it breaks the server's rules
        /// (<see cref="EventRules"/>). Dropped silently while the player has opted out. An event the game sends
        /// while the SDK holds it unfocused or paused marks it active again (a <c>heartbeat</c> with
        /// <c>focused: true</c>): the game is being played, whatever focus the engine last reported.
        /// The level events (<see cref="LevelStartEvent"/>, <see cref="LevelCompleteEvent"/>,
        /// <see cref="LevelFailEvent"/>) are sent with the next <see cref="Tick"/>, the others at the send interval,
        /// and carry the install's counts of their <c>level</c> (<see cref="AttemptProp"/>, <see cref="PassesProp"/>)
        /// in place of any the game gave.
        /// </summary>
        /// <param name="name">the event name</param>
        /// <param name="props">custom properties, may be <c>null</c>. Copied, so the caller may reuse it</param>
        public void Track(string name, IDictionary<string, object> props = null)
        {
            lock (gate)
            {
                if (!Open())
                {
                    return;
                }

                if (!Collecting)
                {
                    Info("Dropped \"" + name + "\": " + (state.OptedOut ? "the player opted out." : Waiting ? "the player has not answered yet." : "the player said no."));
                    return;
                }

                if (!EventRules.TryPrepare(name, props, out Dictionary<string, object> clean, out string problem))
                {
                    log.Warn(problem);
                    return;
                }

                DateTime now = host.Clock.UtcNow;
                Wake(now);
                bool level = name == LevelStartEvent || name == LevelCompleteEvent || name == LevelFailEvent;
                long? epoch = null;
                if (level)
                {
                    /* A session that timed out ends first: its open start must not be closed by the next session's outcome. */
                    EnsureSession(now);
                    bool closes = CloseLevel(name, clean);
                    if (CountLevel(name, clean, closes))
                    {
                        epoch = state.DataEpoch;
                    }
                }

                TrackLocked(name, clean, now, dataEpoch: epoch);
                /* A funnel step: a player who quits before the interval and never returns would lose it. */
                if (level)
                {
                    dispatcher.Flush();
                }
            }
        }

        /* The level a level event names, as text. Empty without one, as the server reads a missing property. */
        private static string LevelKey(Dictionary<string, object> props)
        {
            return props.TryGetValue("level", out object raw) && raw != null
                ? raw as string ?? Convert.ToString(raw, CultureInfo.InvariantCulture)
                : "";
        }

        /*
         * Whether an outcome closes an open start, by the server's rule: the session's previous level event is a start
         * of the same level. An outcome that does not is warned about, since the server counts no win or fail for it.
         * A start opens its level. The open start lives in memory and goes with the session.
         */
        private bool CloseLevel(string name, Dictionary<string, object> props)
        {
            string key = LevelKey(props);
            if (name == LevelStartEvent)
            {
                openLevel = key;
                return false;
            }

            bool closes = openLevel == key;
            openLevel = null;
            if (!closes)
            {
                log.Warn("Event '" + name + "' of level '" + key + "' has no open '" + LevelStartEvent
                         + "' of that level in this session: the server counts no outcome for it.");
            }

            return closes;
        }

        /*
         * Adds the install's counts of the event's level to it, so the server reads replays and the attempts
         * to a first pass off each event instead of the player's whole history. Saved at once: a kill would
         * otherwise number the next start again. A complete raises the passes only when it closes an open start
         * (closes), since the server counts no win otherwise. Skipped without a level, without room under the
         * property cap, and for a level past MaxCountedLevels. True when the counts were added.
         */
        private bool CountLevel(string name, Dictionary<string, object> props, bool closes)
        {
            if (!props.TryGetValue("level", out object raw) || raw == null)
            {
                return false;
            }

            int room = EventRules.MaxProps - props.Count + (props.ContainsKey(AttemptProp) ? 1 : 0)
                       + (props.ContainsKey(PassesProp) ? 1 : 0);
            if (room < 2)
            {
                log.Warn("Event '" + name + "' has no room for the SDK's '" + AttemptProp + "' and '" + PassesProp
                         + "': it is sent without them.");
                return false;
            }

            string key = LevelKey(props);
            if (!state.Levels.TryGetValue(key, out LevelCount count))
            {
                if (state.Levels.Count >= MaxCountedLevels)
                {
                    if (!levelsFullWarned)
                    {
                        log.Warn(MaxCountedLevels + " levels are counted: events of further levels are sent without '"
                                 + AttemptProp + "' and '" + PassesProp + "'.");
                        levelsFullWarned = true;
                    }

                    return false;
                }

                count = new LevelCount();
                state.Levels[key] = count;
            }

            if (name == LevelStartEvent)
            {
                count.Starts++;
            }

            props[AttemptProp] = count.Starts;
            props[PassesProp] = count.Passes;
            if (name == LevelCompleteEvent && closes)
            {
                count.Passes++;
            }

            Save();
            return true;
        }

        /*
         * From the dispatcher, outside its lock: an accepted batch's answer named the app's data epoch. The first one an
         * install learns is only kept: whether a deletion came before cannot be told, and from then on every batch names
         * it. Another than the kept one is a deletion this install missed (OnDataEpochChanged is the usual way to learn
         * of one). Not collecting, nothing is kept: the answer was to a message sent without consent, or came after a
         * "no" or an opt-out.
         */
        private void OnDataEpoch(long epoch)
        {
            lock (gate)
            {
                if (!Collecting || state.DataEpoch == epoch)
                {
                    return;
                }

                if (state.DataEpoch.HasValue)
                {
                    StartAgain();
                }

                state.DataEpoch = epoch;
                Save();
            }
        }

        /*
         * From the dispatcher, outside its lock: the server refused a batch made for the kept data epoch (409
         * DATA_EPOCH_CHANGED), as the app's data was deleted there, and `refused` holds its lines. Everything queued was
         * made for that data too, so it goes with the pictures of its messages, and the install starts again from the
         * new epoch. The players' messages stay, those of the refused batch first, with their pictures: one may have
         * been written offline after the deletion, and the server, judging each by its time, drops the others. A batch
         * built before the new epoch was kept is refused too: its messages are queued again and nothing else changes.
         */
        private void OnDataEpochChanged(long epoch, IReadOnlyList<string> refused)
        {
            lock (gate)
            {
                if (!Collecting)
                {
                    return;
                }

                if (state.DataEpoch == epoch)
                {
                    foreach (string line in refused ?? new string[0])
                    {
                        if (IsMessage(line))
                        {
                            queue.Append(line, true);
                        }
                    }

                    return;
                }

                StartAgain();
                var kept = new List<string>();
                queue.ClearKeeping(line =>
                {
                    if (!IsMessage(line))
                    {
                        return false;
                    }

                    kept.Add(EventIdOf(line));
                    return true;
                }, refused);
                attachments.ClearExcept(kept);
                state.DataEpoch = epoch;
                Save();
            }
        }

        /* True for a queued line of a player's message (FeedbackRules.EventName). */
        private static bool IsMessage(string line)
        {
            Dictionary<string, object> parsed = JsonReader.TryParseObject(line);
            return parsed != null && parsed.TryGetValue("name", out object name) && name as string == FeedbackRules.EventName;
        }

        /* The event id of a queued line, null when it has none. */
        private static string EventIdOf(string line)
        {
            Dictionary<string, object> parsed = JsonReader.TryParseObject(line);
            return parsed != null && parsed.TryGetValue("event_id", out object id) ? id as string : null;
        }

        /*
         * The app's data was deleted on the server, so what the device keeps because the server had it goes: the level
         * counts, the session count, the first_launch mark and the open session, whose session_start is gone (no
         * session_end, it would be a row with no start). The next session starts at the next tick, event or return to
         * the front, on the thread that starts sessions (DeviceProps), as the install's first. The install id, consent
         * and version stay. Under the gate.
         */
        private void StartAgain()
        {
            state.Levels.Clear();
            levelsFullWarned = false;
            state.FirstLaunchSent = false;
            state.SessionCount = 0;
            tracker.End();
            gameStart = null;
            state.Session = null;
            Info("The app's data was deleted on the server: the next session starts as the install's first.");
        }

        /* A game event proves play: an engine that reported a focus loss may never report the return. */
        private void Wake(DateTime now)
        {
            if (tracker.Active)
            {
                return;
            }

            DateTime? quietSince = tracker.Resume(now);
            if (quietSince.HasValue)
            {
                EndSession("timeout", quietSince.Value);
            }

            if (tracker.IsOpen)
            {
                Heartbeat(true, now);
            }
        }

        /// <summary>
        /// Queues an <c>error</c> event for an unhandled exception, with its stack parsed into
        /// <c>frames</c> (<see cref="StackParser"/>): once per type and first in-app frame per session
        /// (<see cref="ErrorFilter"/>), at most
        /// <see cref="ErrorFilter.MaxPerSession"/> distinct ones. The type and message
        /// are cut to <see cref="EventRules.MaxValueLength"/> characters, the stack (sent in its own
        /// field, not as a property) to <see cref="EventRules.MaxStackLength"/>. Ignored when
        /// <see cref="HintDotConfig.ReportLevel"/> is <see cref="HintDotReportLevel.None"/>.
        /// </summary>
        public void ReportError(string type, string message, string stack)
        {
            lock (gate)
            {
                if (config.ReportLevel < HintDotReportLevel.Exceptions || !Open() || !Collecting)
                {
                    return;
                }

                QueueFault("error", type, message, stack, errors, false);
            }
        }

        /// <summary>
        /// Queues a line of the game's log when <see cref="HintDotConfig.ReportLevel"/> takes its kind: an
        /// error or a failed assertion as an <c>error</c> event (type <c>LogError</c> or <c>LogAssert</c>), a warning
        /// as a <c>warning</c> event, any other line as a <c>log</c> event, each with its stack parsed into
        /// <c>frames</c>. Once per type and masked message per session (<see cref="ErrorFilter.AdmitLogged(string, string, DateTime)"/>):
        /// a line logged every frame is sent once, then counted (<see cref="ErrorRepeatEvent"/>). Logged errors share the cap of
        /// <see cref="ErrorFilter.MaxPerSession"/> distinct ones with exceptions, warnings and other lines have
        /// one each. Cut as <see cref="ReportError"/> cuts.
        /// </summary>
        public void ReportLog(HintDotLogType type, string message, string stack)
        {
            lock (gate)
            {
                if (config.ReportLevel < LevelOf(type) || !Open() || !Collecting)
                {
                    return;
                }

                switch (type)
                {
                    case HintDotLogType.Error:
                        QueueFault("error", "LogError", message, stack, errors, true);
                        break;
                    case HintDotLogType.Assert:
                        QueueFault("error", "LogAssert", message, stack, errors, true);
                        break;
                    case HintDotLogType.Warning:
                        QueueFault("warning", "Warning", message, stack, warnings, true);
                        break;
                    default:
                        QueueFault("log", "Log", message, stack, logs, true);
                        break;
                }
            }
        }

        /* The lowest report level that sends a log line of this kind. */
        private static HintDotReportLevel LevelOf(HintDotLogType type)
        {
            switch (type)
            {
                case HintDotLogType.Error:
                case HintDotLogType.Assert:
                    return HintDotReportLevel.Errors;
                case HintDotLogType.Warning:
                    return HintDotReportLevel.Warnings;
                default:
                    return HintDotReportLevel.Logs;
            }
        }

        /* Queues an exception or a log line once its filter admits it. Called under the lock, collecting. */
        private void QueueFault(string name, string type, string message, string stack, ErrorFilter filter, bool logged)
        {
            DateTime now = host.Clock.UtcNow;
            EnsureSession(now);
            /* The frames come from the stack as sent, so the reader sees the frames the group is keyed by. */
            string sent = EventRules.Cut(stack ?? string.Empty, EventRules.MaxStackLength);
            List<StackFrame> frames = StackParser.Parse(sent);
            string cutMessage = EventRules.Cut(message ?? string.Empty, EventRules.MaxValueLength);
            ReportedError error = logged
                ? filter.AdmitLogged(type, cutMessage, now)
                : filter.Admit(type, cutMessage, frames, now);
            if (error == null)
            {
                return;
            }

            error.EventId = TrackLocked(name, new Dictionary<string, object>
            {
                ["message"] = cutMessage,
                ["type"] = EventRules.Cut(type ?? string.Empty, EventRules.MaxValueLength),
            }, now, sent, frames);
        }

        /// <summary>
        /// Sends a message the player wrote in the game's own form, with the category the player picked. It goes at once,
        /// without waiting for the send interval: a player often quits right after writing.
        /// </summary>
        /// <remarks>
        /// <para>
        /// With the player's consent, or in anonymous mode, it is an event of the open session like any other: it carries
        /// the install id or the anonymous id, the session and the next number in it, and waits in the queue on disk
        /// while offline. Without consent (full mode before the answer, after a "no", after <see cref="SetOptOut"/>) it is
        /// still sent, because the player asked to send it, but as the message alone: no install id, anonymous id,
        /// session or session number, and nothing else is collected because of it. Such a message is held in memory
        /// only, never on disk, and a failed send is tried again while the game runs.
        /// </para>
        /// <para>
        /// <paramref name="attachDetails"/> is the player's answer to the form's "Attach technical details" check, off
        /// unless the player ticks it. On, the message carries the last <see cref="LogTail.MaxLength"/> characters of the
        /// game's log (<see cref="AddLogLine"/>), every absolute path cut to its file name. Without consent it also adds
        /// the game's version, platform and engine, which the message otherwise goes without.
        /// </para>
        /// <para>
        /// Checked on the device, each with a warning and never an exception: a <c>null</c>, empty or blank text is not
        /// sent. A text over <see cref="FeedbackRules.MaxTextLength"/> characters is sent cut. A category other than
        /// <see cref="FeedbackRules.Bug"/>, <see cref="FeedbackRules.Idea"/> or <see cref="FeedbackRules.Other"/> is left out, the text still goes.
        /// Properties that break <see cref="EventRules"/> are left out. More than <see cref="FeedbackRules.MaxPerMinute"/>
        /// messages in a minute are dropped.
        /// </para>
        /// </remarks>
        /// <param name="text">what the player wrote</param>
        /// <param name="category"><see cref="FeedbackRules.Bug"/>, <see cref="FeedbackRules.Idea"/>, <see cref="FeedbackRules.Other"/> or <c>null</c></param>
        /// <param name="props">the game's own properties (the level, a save slot), may be <c>null</c>. Copied</param>
        /// <param name="attachDetails">true when the player chose to attach technical details</param>
        /// <param name="attachScreenshot">true to send the picture <see cref="KeepScreenshot"/> took with the message,
        /// when the player chose to attach it. Every call drops the kept picture, sent or not</param>
        /// <param name="attachSave">true to send the save <see cref="CaptureFeedbackSave"/> took with the message, when
        /// the player chose to attach it. The message does not wait for it: a save still compressing follows once it
        /// is ready. Every call drops the kept save, sent or not</param>
        public void SendFeedback(string text, string category = null, IDictionary<string, object> props = null,
            bool attachDetails = false, bool attachScreenshot = false, bool attachSave = false)
        {
            lock (gate)
            {
                if (!Open())
                {
                    return;
                }

                byte[] screenshot = keptScreenshot;
                keptScreenshot = null;
                SaveCapture save = keptSave;
                keptSave = null;
                if (!attachSave && save != null)
                {
                    save.Release(log);
                    save = null;
                }

                if (!attachScreenshot)
                {
                    screenshot = null;
                }
                else if (screenshot != null)
                {
                    string refused = ScreenshotRules.Problem(screenshot);
                    if (refused != null)
                    {
                        log.Warn(refused);
                        screenshot = null;
                    }
                }

                string sent = FeedbackRules.Text(text, out bool cut);
                if (sent == null)
                {
                    log.Warn("A feedback message without text is not sent.");
                    save?.Release(log);
                    return;
                }

                if (cut)
                {
                    log.Warn("A feedback message is longer than " + FeedbackRules.MaxTextLength
                             + " characters: it is sent cut.");
                }

                if (!FeedbackRules.IsCategory(category))
                {
                    log.Warn("Feedback category '" + category + "' is not one of '" + FeedbackRules.Bug + "', '"
                             + FeedbackRules.Idea + "' and '" + FeedbackRules.Other
                             + "': the message is sent without a category.");
                    category = null;
                }

                DateTime now = host.Clock.UtcNow;
                if (!FeedbackRules.AdmitAt(feedbackSent, now))
                {
                    if (!feedbackLimitWarned)
                    {
                        log.Warn("More than " + FeedbackRules.MaxPerMinute
                                 + " feedback messages in a minute: further ones are dropped.");
                        feedbackLimitWarned = true;
                    }

                    save?.Release(log);
                    return;
                }

                feedbackLimitWarned = false;
                Dictionary<string, object> clean = FeedbackRules.Props(category, props, out string problem);
                if (problem != null)
                {
                    log.Warn(problem);
                }

                string attached = attachDetails ? logTail.Text() : null;
                string eventId;
                if (Collecting)
                {
                    Wake(now);
                    EnsureSession(now);
                    eventId = Emit(FeedbackRules.EventName, clean, now, tracker.Current.Id, tracker.NextSeq(),
                        log: string.IsNullOrEmpty(attached) ? null : attached, text: sent);
                }
                else
                {
                    eventId = UuidV7.New(now);
                    dispatcher.Hold(new HintDotEvent
                    {
                        EventId = eventId,
                        Name = FeedbackRules.EventName,
                        ClientTime = now,
                        AppVersion = attachDetails ? config.AppVersion ?? string.Empty : null,
                        Platform = attachDetails ? config.Platform ?? string.Empty : null,
                        Engine = attachDetails ? config.Engine : null,
                        EngineVersion = attachDetails ? config.EngineVersion : null,
                        Props = clean,
                        Log = string.IsNullOrEmpty(attached) ? null : attached,
                        Text = sent,
                    }.ToJson());
                    Info("A feedback message is waiting to be sent (in memory only: the player gave no consent).");
                }

                if (screenshot != null)
                {
                    /* Without consent the message lives in memory only, and so does its picture. */
                    attachments.AddScreenshot(eventId, screenshot, onDisk: Collecting);
                }

                if (save != null)
                {
                    attachments.AddSave(eventId, save);
                }
            }

            dispatcher.Flush();
        }

        /// <summary>
        /// Keeps <paramref name="jpeg"/>, the frame the engine layer took when the player opened the feedback form, for
        /// the next <see cref="SendFeedback"/> with <c>attachScreenshot</c>. A new picture replaces the kept one, and
        /// <c>null</c> drops it (a capture that failed). Kept in memory only until that call. Thread-safe.
        /// </summary>
        /// <param name="jpeg">a JPEG, or <c>null</c>. Not copied: do not change it after</param>
        public void KeepScreenshot(byte[] jpeg)
        {
            lock (gate)
            {
                keptScreenshot = jpeg;
            }
        }

        /// <summary>
        /// Registers the game's save provider, which <see cref="CaptureFeedbackSave"/> calls: it returns the save to
        /// attach to a feedback message (<see cref="HintDotSave.FromBytes"/> or <see cref="HintDotSave.FromFile"/>), or
        /// <c>null</c> when there is none now. A game that can serialise its state at any moment returns a fresh
        /// snapshot, one that cannot returns its last checkpoint. <c>null</c> removes the provider. Thread-safe.
        /// </summary>
        public void SetFeedbackSaveProvider(Func<HintDotSave> provider)
        {
            lock (gate)
            {
                saveProvider = provider;
                asyncSaveProvider = null;
            }
        }

        /// <summary>
        /// As <see cref="SetFeedbackSaveProvider"/>, for a game that needs time to make its save: the provider starts
        /// it and returns at once, and its task ends with the save, or with <c>null</c> when there is none. The message
        /// never waits for it. When the player sends first, the save follows its message as soon as it is there. A game
        /// that quits before that loses the save, not the message. Replaces the other kind of provider, and <c>null</c>
        /// removes it. Thread-safe.
        /// </summary>
        /// <param name="provider">called on the thread of <see cref="CaptureFeedbackSave"/>. Its token is cancelled when
        /// nobody needs the save any more (<see cref="DiscardFeedback"/>, a message sent without it, a new capture, a
        /// "no"): the game may then stop and end the task as cancelled. Its task may end on any thread</param>
        public void SetFeedbackSaveProviderAsync(Func<CancellationToken, Task<HintDotSave>> provider)
        {
            lock (gate)
            {
                asyncSaveProvider = provider;
                saveProvider = null;
            }
        }

        /// <summary>
        /// Drops the picture and the save kept for the next <see cref="SendFeedback"/>, from disk too: the player closed
        /// the form without sending. A save the game is still making is told to stop. A message already sent keeps its
        /// files. Thread-safe.
        /// </summary>
        public void DiscardFeedback()
        {
            lock (gate)
            {
                keptScreenshot = null;
                DropKeptSave();
            }
        }

        /// <summary>
        /// Takes the player's save for the next <see cref="SendFeedback"/> with <c>attachSave</c>, at the moment the
        /// player decided to report, before the form opens: by the time they send, a checkpoint may have been written
        /// over. Calls the save provider on this thread, then copies and gzip-compresses the save on a worker thread, so
        /// a large file never stalls a frame. A new capture replaces the kept one. With consent the copy is kept on
        /// disk, without consent in memory only.
        /// </summary>
        /// <remarks>
        /// Never throws. No provider, a provider that throws or returns a save with neither bytes nor a file, a file
        /// that cannot be read or compressed ends with -1 and a warning. A provider that returns <c>null</c> ends with -1
        /// and no warning. A save larger than the server takes is refused at its upload, with a warning.
        /// </remarks>
        /// <param name="done">called once with the save's size in bytes after compression, or -1 when there is none.
        /// Called on the worker thread, or on this one when the capture ends at once; may be <c>null</c></param>
        public void CaptureFeedbackSave(Action<long> done)
        {
            SaveCapture capture;
            HintDotSave save = null;
            Task<HintDotSave> making = null;
            bool onDisk;
            DateTime now;
            lock (gate)
            {
                if (!Open())
                {
                    Report(done, -1);
                    return;
                }

                DropKeptSave();
                if (saveProvider == null && asyncSaveProvider == null)
                {
                    log.Warn("No feedback save provider is set (SetFeedbackSaveProvider): no save was captured.");
                    Report(done, -1);
                    return;
                }

                now = host.Clock.UtcNow;
                capture = new SaveCapture(UuidV7.New(now), null);
                try
                {
                    if (asyncSaveProvider != null)
                    {
                        making = asyncSaveProvider(capture.Unwanted);
                    }
                    else
                    {
                        save = saveProvider();
                    }
                }
                catch (Exception e)
                {
                    WarnProviderFailed(e);
                    Report(done, -1);
                    return;
                }

                if (making == null && !IsUsable(save))
                {
                    Report(done, -1);
                    return;
                }

                keptSave = capture;
                onDisk = Collecting;
            }

            if (making == null)
            {
                Compress(capture, save, onDisk, now, done);
            }
            else if (making.IsCompleted)
            {
                Made(capture, making, onDisk, done);
            }
            else
            {
                /* On the thread the game ends its task on: a browser has no other. */
                making.ContinueWith(task => Made(capture, task, onDisk, done), CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }

        /* The game's task ended: its save is compressed, anything else ends the capture. */
        private void Made(SaveCapture capture, Task<HintDotSave> task, bool onDisk, Action<long> done)
        {
            HintDotSave save = null;
            if (task.IsFaulted)
            {
                WarnProviderFailed(task.Exception.GetBaseException());
            }
            else if (!task.IsCanceled)
            {
                save = task.Result;
            }

            if (!IsUsable(save))
            {
                capture.Fail();
                Report(done, -1);
                return;
            }

            Compress(capture, save, onDisk, host.Clock.UtcNow, done);
        }

        private void Compress(SaveCapture capture, HintDotSave save, bool onDisk, DateTime now, Action<long> done)
        {
            if (save.Bytes != null)
            {
                /* Copied here, so the game may change its buffer once this returns. */
                save = HintDotSave.FromBytes(save.Name, (byte[])save.Bytes.Clone(), save.SavedAtUtc);
            }

            capture.Name = SaveCapture.CleanName(save.Name, save.Path);
            if (host.BackgroundWrites)
            {
                ThreadPool.QueueUserWorkItem(_ => Report(done, capture.Compress(save, SaveFolder, onDisk, now, log)));
            }
            else
            {
                Report(done, capture.Compress(save, SaveFolder, onDisk, now, log));
            }
        }

        private void WarnProviderFailed(Exception e)
        {
            log.Warn("The feedback save provider failed: no save was captured (" + e.Message + ").");
        }

        /* Whether the provider gave a save. None now (null) is no problem, one without content is. */
        private bool IsUsable(HintDotSave save)
        {
            if (save == null)
            {
                return false;
            }

            if (save.Bytes != null || !string.IsNullOrEmpty(save.Path))
            {
                return true;
            }

            log.Warn("The feedback save provider returned a save with neither bytes nor a file: no save was captured.");
            return false;
        }

        /* The folder of saves: captures being compressed and saves waiting for their upload. */
        private string SaveFolder => Path.Combine(Directory, "saves");

        /* Lets the kept save go, its file too. Under the lock. */
        private void DropKeptSave()
        {
            keptSave?.Release(log);
            keptSave = null;
        }

        private void Report(Action<long> done, long size)
        {
            if (done == null)
            {
                return;
            }

            try
            {
                done(size);
            }
            catch (Exception e)
            {
                log.Warn("A feedback save callback threw: " + e.Message);
            }
        }

        /// <summary>
        /// Keeps one line of the game's log in memory for a message that attaches it (<see cref="SendFeedback"/>): the
        /// last <see cref="LogTail.MaxLength"/> characters, every absolute path cut to its file name. Never written to
        /// disk or sent otherwise. The engine layer feeds every line, whatever <see cref="HintDotConfig.ReportLevel"/>
        /// sends as events.
        /// </summary>
        public void AddLogLine(string line)
        {
            logTail.Add(line);
        }

        /// <summary>
        /// Records the player's answer. It is stored, so later launches keep it. In full mode <c>true</c> gives the
        /// install a new id and starts its first session, with <c>session_start</c> and <c>first_launch</c>: nothing
        /// from before the answer is sent. After an earlier <c>false</c> it is a new install the same way.
        /// <c>false</c> deletes the id with every queued event and the open session after an earlier <c>true</c>,
        /// sends nothing (no <c>session_end</c>) and stops collecting, on later launches too.
        /// In anonymous mode the answer is stored and changes nothing sent. Repeating the current answer does
        /// nothing, and so does any answer while the player has opted out (<see cref="SetOptOut"/>).
        /// </summary>
        public void SetConsent(bool granted)
        {
            lock (gate)
            {
                HintDotConsent answer = granted ? HintDotConsent.Granted : HintDotConsent.Denied;
                if (!Open() || state.OptedOut || state.Consent == answer)
                {
                    return;
                }

                DateTime now = host.Clock.UtcNow;
                if (config.Mode == HintDotMode.Anonymous)
                {
                    state.Consent = answer;
                    Save();
                    return;
                }

                if (!granted)
                {
                    /* Refused or withdrawn: nothing queued leaves the device, and nothing more is collected. */
                    tracker.End();
                    gameStart = null;
                    queue.Clear();
                    attachments.Clear();
                    DropKeptSave();
                    dispatcher.Reset();
                    state = new SdkState { Consent = HintDotConsent.Denied, Version = state.Version, Build = state.Build };
                    Save();
                    return;
                }

                /* Nothing was collected before the answer or after a "no": the install and its first session start now. */
                state.Consent = HintDotConsent.Granted;
                state.InstallId = Guid.NewGuid().ToString("D");
                state.AnonId = null;
                state.AnonWeek = null;
                state.FirstLaunchSent = false;
                state.SessionCount = 0;
                StartHelpers();
                Begin(now);
            }
        }

        /// <summary>
        /// The player's "do not count me", for a game's settings or privacy screen rather than the consent
        /// dialog: the objection anonymous mode must allow. In full mode a <c>false</c> answer to
        /// <see cref="SetConsent"/> already stops collecting.
        /// <c>true</c> deletes the queue, the install id, the consent answer and the open session
        /// without sending a <c>session_end</c>, and stops all collection, on later launches too. <c>false</c>
        /// starts again with a new session, as on a first launch with no answer. Repeating the current choice does
        /// nothing.
        /// </summary>
        public void SetOptOut(bool optedOut)
        {
            lock (gate)
            {
                if (!Open() || state.OptedOut == optedOut)
                {
                    return;
                }

                if (optedOut)
                {
                    tracker.End();
                    gameStart = null;
                    queue.Clear();
                    attachments.Clear();
                    DropKeptSave();
                    dispatcher.Reset();
                    state = new SdkState { OptedOut = true, Version = state.Version, Build = state.Build };
                    Save();
                    return;
                }

                state.OptedOut = false;
                Save();
                if (Collecting)
                {
                    StartHelpers();
                    Begin(host.Clock.UtcNow);
                }
            }
        }

        /// <summary>
        /// The main-thread tick: times the session out after 30 minutes of inactivity, saves it
        /// every <see cref="SaveInterval"/>, sends a <c>heartbeat</c> at once when the focused session has
        /// queued nothing for <see cref="HeartbeatInterval"/> and the device is online, and sends when a
        /// send is due. Each call tells the freeze watch (<see cref="HintDotHost.WatchHangs"/>) the main thread
        /// is alive, so call it from the main thread only. The tick after a freeze of
        /// <see cref="HangWatch.SurvivedThreshold"/> or more queues a <see cref="FreezeEvent"/>.
        /// </summary>
        public void Tick()
        {
            bool heldOnly;
            lock (gate)
            {
                if (!Open())
                {
                    return;
                }

                /* Not collecting: only a message held in memory (SendFeedback) may go. */
                heldOnly = !Collecting;
                if (!heldOnly)
                {
                    TickCollecting();
                }
            }

            dispatcher.Tick(heldOnly);
            attachments.Tick();
        }

        /* Tick's part for a collecting SDK. Under the lock. */
        private void TickCollecting()
        {
            DateTime now = host.Clock.UtcNow;
            DateTime? quietSince = tracker.Advance(now);
            BeatWatch(now, quietSince.HasValue);
            if (quietSince.HasValue)
            {
                EndSession("timeout", quietSince.Value);
            }

            /* Played with no session open: the app's data was deleted on the server and its session went with it. */
            if (tracker.Active && !tracker.IsOpen)
            {
                StartSession(now);
            }

            /* Back from a freeze: the stored session must stop saying it is frozen. */
            if (tracker.IsOpen && (stallRecorded || now - lastSave >= SaveInterval))
            {
                SaveSession(now);
            }

            stallRecorded = false;

            if (tracker.IsOpen && now - lastRepeats >= RepeatInterval)
            {
                QueueRepeats(tracker.Current.Id, now);
            }

            /* Offline, a heartbeat would only arrive late, when it says nothing about now. */
            if (tracker.Active && tracker.IsOpen && now - lastEmit >= HeartbeatInterval
                && host.IsOnline())
            {
                Heartbeat(true, now);
            }

            if (writer == null)
            {
                queue.Persist();
            }
        }

        /*
         * Tells the freeze watch the main thread is alive and queues the freeze that ended with it. A silence that
         * timed the session out is no freeze: the session ends where it began. Under the lock.
         */
        private void BeatWatch(DateTime now, bool timedOut)
        {
            Freeze? freeze = hangs?.Beat(now, tracker.Active);
            bool whileLoading = loadedSinceBeat;
            loadedSinceBeat = loading;
            if (!freeze.HasValue || timedOut || !tracker.IsOpen || freezesSent >= MaxFreezesPerSession)
            {
                return;
            }

            freezesSent++;
            var props = new Dictionary<string, object>
            {
                ["duration_ms"] = (long)freeze.Value.Duration.TotalMilliseconds,
            };
            if (whileLoading)
            {
                props["loading"] = true;
            }

            Emit(FreezeEvent, props, freeze.Value.Since, tracker.Current.Id, tracker.NextSeq());
        }

        /// <summary>
        /// Counts one rendered frame of the open session. Call it once per frame from the main thread, before
        /// <see cref="Tick"/>. Does nothing when <see cref="HintDotConfig.CollectFps"/> is off. A frame while the game
        /// is unfocused, paused or loading (<see cref="SetLoading"/>) leaves its second out.
        /// </summary>
        public void Frame()
        {
            if (!config.CollectFps)
            {
                return;
            }

            lock (gate)
            {
                if (!Open() || !Collecting || !tracker.IsOpen)
                {
                    return;
                }

                frameStats.Frame(host.Clock.UtcNow, tracker.Active && !loading);
            }
        }

        /// <summary>
        /// Hands in the memory the game takes, in bytes: <paramref name="usedBytes"/> what the process holds in RAM,
        /// <paramref name="committedBytes"/> what the system promised it. May be called every frame, one reading a
        /// second counts. 0 or less is no reading. A peak <see cref="MemorySaveStepMb"/> MB above the last saved one
        /// saves the session at once. Does nothing when <see cref="HintDotConfig.CollectMemory"/> is off.
        /// </summary>
        public void Memory(long usedBytes, long committedBytes)
        {
            if (!config.CollectMemory)
            {
                return;
            }

            lock (gate)
            {
                if (!Open() || !Collecting || !tracker.IsOpen)
                {
                    return;
                }

                DateTime now = host.Clock.UtcNow;
                if (memoryStats.Add(now, usedBytes, committedBytes) && memoryStats.PeakMb >= savedPeakMb + MemorySaveStepMb)
                {
                    SaveSession(now);
                }
            }
        }

        /// <summary>
        /// The first frame after the game's first scene is loaded, <paramref name="processAgeMs"/> milliseconds after
        /// the process started (<see cref="ProcessAge"/>), <c>null</c> when that is not known. Sent on
        /// <c>session_end</c> of the session the process began with, and saved at once. Only the first call counts.
        /// Ignored in any other session, and in a process that began without the player's permission to collect.
        /// </summary>
        public void FirstFrame(long? processAgeMs)
        {
            MarkStart(GameStart.FirstFrame, processAgeMs);
        }

        /// <summary>
        /// The player can play now, usually the menu is up. <paramref name="processAgeMs"/> and everything else as in
        /// <see cref="FirstFrame"/>. Only the first call counts, so a game may call it each time its menu opens.
        /// </summary>
        public void GameReady(long? processAgeMs)
        {
            MarkStart(GameStart.Ready, processAgeMs);
        }

        private void MarkStart(int stage, long? processAgeMs)
        {
            lock (gate)
            {
                if (!Open() || !Collecting || gameStart == null || !tracker.IsOpen)
                {
                    return;
                }

                if (!gameStart.Reach(stage, processAgeMs))
                {
                    return;
                }

                SaveSession(host.Clock.UtcNow);
            }
        }

        /// <summary>
        /// Marks a load the game blocks on, such as a scene load: <c>true</c> before it, <c>false</c> after it.
        /// The seconds with any loading in them are left out of the frame rate, and a freeze during it is marked
        /// <c>loading</c>. Optional: a game that never calls it is measured whole.
        /// </summary>
        public void SetLoading(bool isLoading)
        {
            lock (gate)
            {
                if (loading != isLoading)
                {
                    loading = isLoading;
                    loadedSinceBeat |= isLoading;
                    frameStats.Spoil();
                }
            }
        }

        /// <summary>
        /// The game's quality level by name (<c>QualitySettings.names</c>), sent on <c>session_end</c> beside the
        /// frame rate, so it can be told apart by quality. The last one handed in before the end is sent. Cut to the
        /// server's value length. <c>null</c> or empty sends none.
        /// </summary>
        public void SetQuality(string name)
        {
            lock (gate)
            {
                quality = string.IsNullOrEmpty(name) ? null : EventRules.Cut(name, EventRules.MaxValueLength);
            }
        }

        /// <summary>
        /// Unity's <c>OnApplicationFocus</c>. Losing focus queues a <c>heartbeat</c> with
        /// <c>focused: false</c> (the player stepped away, the game did not stop), saves the session
        /// and sends at once. Regaining it after 30 minutes ends the old session and starts a new one.
        /// </summary>
        public void OnFocus(bool hasFocus)
        {
            Activity(now => tracker.SetFocus(hasFocus, now));
        }

        /// <summary>Unity's <c>OnApplicationPause</c>: as <see cref="OnFocus"/>, with pausing as losing focus.</summary>
        public void OnPause(bool paused)
        {
            Activity(now => tracker.SetPause(paused, now));
        }

        /// <summary>Makes the next <see cref="Tick"/> send without waiting for the interval.</summary>
        public void Flush()
        {
            dispatcher.Flush();
        }

        /// <summary>
        /// Unity's <c>Application.quitting</c>: queues <c>session_end</c> (<c>reason: quit</c>) and
        /// writes the queue to disk. With a <see cref="HintDotHost.QuitTransport"/> it then sends the queue and
        /// blocks the calling thread for the answers up to <see cref="HintDotConfig.QuitSendWait"/> in all
        /// (<see cref="Dispatcher.SendOnQuit"/>). Without consent or after an opt-out only the player's messages held in
        /// memory (<see cref="SendFeedback"/>) are sent, never the queue. What was not stored by then the next launch
        /// sends. Cancels nothing and needs no frames. Later calls are ignored.
        /// </summary>
        public void Quit()
        {
            if (Close(out bool collecting) && host.QuitTransport != null)
            {
                dispatcher.SendOnQuit(host.QuitTransport, config.QuitSendWait, heldOnly: !collecting);
            }
        }

        /* Ends the session and writes the queue: true for the call that closed the client, with whether it collected. */
        private bool Close(out bool collecting)
        {
            lock (gate)
            {
                collecting = false;
                if (!started || closed)
                {
                    return false;
                }

                collecting = Collecting;
                closed = true;
                hangs?.Dispose();
                if (tracker.IsOpen)
                {
                    DateTime now = host.Clock.UtcNow;
                    DateTime? quietSince = tracker.Advance(now);
                    if (quietSince.HasValue)
                    {
                        EndSession("timeout", quietSince.Value);
                    }
                    else
                    {
                        EndSession("quit", now);
                    }
                }

                writer?.Dispose();
                queue.Persist();
                return true;
            }
        }

        /// <summary>Same as <see cref="Quit"/>.</summary>
        public void Dispose()
        {
            Quit();
        }

        /* Full mode collects nothing before the answer or after a "no". */
        private bool Collecting =>
            !state.OptedOut && !(config.Mode == HintDotMode.Full && state.Consent != HintDotConsent.Granted);

        /* Full mode before the answer: nothing is kept, written or sent. */
        private bool Waiting => config.Mode == HintDotMode.Full && state.Consent == HintDotConsent.Unknown;

        private void Save()
        {
            store.Save(state);
            Interlocked.Exchange(ref sentEpoch, state.DataEpoch ?? -1);
        }

        private bool Open()
        {
            return started && !closed;
        }

        private void Activity(Func<DateTime, DateTime?> change)
        {
            bool send;
            lock (gate)
            {
                if (!Open())
                {
                    return;
                }

                DateTime now = host.Clock.UtcNow;
                if (!Collecting)
                {
                    /* No session to time: only whether the game is in front, for the session a later yes or opt-in opens. */
                    change(now);
                    return;
                }

                bool wasActive = tracker.Active;
                DateTime? quietSince = change(now);
                frameStats.Spoil();
                BeatWatch(now, quietSince.HasValue);
                if (quietSince.HasValue)
                {
                    EndSession("timeout", quietSince.Value);
                }

                send = !tracker.Active;
                if (tracker.Active && !tracker.IsOpen)
                {
                    StartSession(now);
                }
                else if (send && tracker.IsOpen)
                {
                    /* Once per step away: losing focus and then pausing is one absence. */
                    if (wasActive)
                    {
                        QueueRepeats(tracker.Current.Id, now);
                        Heartbeat(false, now);
                    }

                    SaveSession(now);
                }
                else if (tracker.Active && !wasActive)
                {
                    /* Back: say so now rather than at the next interval. */
                    Heartbeat(true, now);
                }
            }

            if (send)
            {
                /* An unfocused game may stop ticking (runInBackground off): send now, not at the next tick. */
                dispatcher.Flush();
                dispatcher.Tick();
            }
        }

        private void Begin(DateTime now)
        {
            SessionSnapshot left = state.Session;
            if (left != null)
            {
                /* Killed, frozen or crashed: the session ends where it was last saved. */
                Dictionary<string, object> props = SessionEndProps(left, left.LastActivity, "recovered");
                CrashInfo crash = CrashReports.FindBetween(host.CrashFolder, left.StartedAt, now);
                ExitCause cause = ExitCause.Of(crash != null, ExitOf(left), left.StalledSince.HasValue);
                props["cause"] = cause.Cause;
                if (cause.Anr)
                {
                    props["anr"] = true;
                }

                if (cause.Foreground.HasValue)
                {
                    props["foreground"] = cause.Foreground.Value;
                }

                if (cause.Cause == "hang" && left.StalledSince.HasValue)
                {
                    props["stalled_at"] = HintDotEvent.Iso(left.StalledSince.Value);
                }

                Emit("session_end", props, left.LastActivity, left.Id, left.NextSeq);
                if (crash != null)
                {
                    EmitCrash(crash, left);
                }

                state.Session = null;
            }

            StartSession(now);
            if (state.Version != null && (state.Version != config.AppVersion || BuildChanged()))
            {
                /* The build id is a GUID nobody can read, so the event says what changed instead of sending it. */
                var props = new Dictionary<string, object>
                {
                    ["previous_version"] = state.Version,
                    ["changed"] = state.Version != config.AppVersion ? "version" : "rebuild",
                };
                TrackLocked("app_update", props, now);
            }

            state.Version = config.AppVersion;
            /* An unknown build (the Editor) keeps the last known one, so Editor runs between two runs of one build are no update. */
            if (!string.IsNullOrEmpty(config.Build)) state.Build = config.Build;
            Save();
            dispatcher.Flush();
        }

        /* The system's record of the run the session was left open in, null for none or when it cannot be read. */
        private ProcessExit ExitOf(SessionSnapshot left)
        {
            if (host.RecentExits == null || left.ProcessId == 0)
            {
                return null;
            }

            try
            {
                return ExitCause.Find(host.RecentExits(), left);
            }
            catch (Exception e)
            {
                log.Warn("Could not read how the last run ended: " + e.Message);
                return null;
            }
        }

        /*
         * The crash as an event of the session it ended, after its session_end (which stands at the last
         * save, before the crash): the dump's exception and the crashed run's stack and last log lines.
         */
        private void EmitCrash(CrashInfo crash, SessionSnapshot left)
        {
            var props = new Dictionary<string, object>
            {
                ["code"] = Hex(crash.Code, 8),
                ["offset"] = Hex(crash.Offset, 1),
            };
            if (crash.Module != null)
            {
                props["module"] = EventRules.Cut(crash.Module, EventRules.MaxValueLength);
            }

            if (crash.Access != null && crash.Target.HasValue)
            {
                props["access"] = crash.Access;
                props["address"] = Hex(crash.Target.Value, 1);
            }

            CrashLog.Read(crash.Folder == null ? null : Path.Combine(crash.Folder, "Player.log"), out string stack,
                out string log);
            DateTime at = crash.At > left.LastActivity ? crash.At : left.LastActivity;
            Emit(CrashEvent, props, at, left.Id, left.NextSeq + 1, stack, log);
        }

        private static string Hex(ulong value, int digits)
        {
            return "0x" + value.ToString("X" + digits.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
        }

        /* The background helpers, started once at Start. */
        private void StartHelpers()
        {
            if (writer == null && host.BackgroundWrites)
            {
                writer = new QueueWriter(queue);
            }

            if (hangs == null && host.WatchHangs)
            {
                hangs = new HangWatch(host.Clock, RecordStall);
                hangs.Reset(host.Clock.UtcNow, tracker.Active);
                if (host.BackgroundWrites)
                {
                    hangs.Run();
                }
            }
        }

        /*
         * On the watch's thread. A main thread frozen inside the SDK holds the lock: then the stall is
         * offered again at the next check rather than blocking the watch.
         */
        private bool RecordStall(DateTime since)
        {
            if (!Monitor.TryEnter(gate, TimeSpan.FromMilliseconds(200)))
            {
                return false;
            }

            try
            {
                SessionSnapshot open = Snapshot();
                if (!Open() || !Collecting || open == null)
                {
                    return true;
                }

                open.StalledSince = since;
                state.Session = open;
                Save();
                savedPeakMb = memoryStats.PeakMb;
                stallRecorded = true;
                return true;
            }
            finally
            {
                Monitor.Exit(gate);
            }
        }

        /* Only two known builds can differ: the Editor has none, and it shares the data folder with a Windows build. */
        private bool BuildChanged()
        {
            return !string.IsNullOrEmpty(state.Build) && !string.IsNullOrEmpty(config.Build) && state.Build != config.Build;
        }

        /*
         * The open session's keep-alive. `focused` false marks the player stepping away. Sent with the next
         * tick, not at the next interval: waiting for it would leave the server's newest event up to a
         * minute old, and one failed send would make a played session look silent.
         */
        private void Heartbeat(bool focused, DateTime now)
        {
            Emit(HeartbeatEvent, new Dictionary<string, object> { ["focused"] = focused }, now, tracker.Current.Id,
                tracker.NextSeq());
            dispatcher.Flush();
        }

        /*
         * Queues how often each error of the session came again, for those that did since the last time: the total, so a
         * lost event is made good by the next one. It takes no number in the session and does not put the heartbeat off,
         * since the server stores it apart from the session's events and would take the session for silent.
         */
        private void QueueRepeats(string sessionId, DateTime now)
        {
            lastRepeats = now;
            foreach (ErrorFilter filter in new[] { errors, warnings, logs })
            {
                foreach (ReportedError error in filter.TakeRepeats())
                {
                    var e = new HintDotEvent
                    {
                        EventId = UuidV7.New(now),
                        Name = ErrorRepeatEvent,
                        ClientTime = error.LastAt,
                        InstallId = state.InstallId,
                        AnonId = AnonIdFor(error.LastAt),
                        SessionId = sessionId,
                        ErrorEventId = error.EventId,
                        Repeats = error.Repeats,
                    };
                    queue.Append(e.ToJson(), false);
                    writer?.Signal();
                }
            }
        }

        /* Queues an event of the open session, a new one when none is; returns its id. */
        private string TrackLocked(string name, Dictionary<string, object> props, DateTime now, string stack = null,
            IList<StackFrame> frames = null, long? dataEpoch = null)
        {
            EnsureSession(now);
            SessionSnapshot session = tracker.Current;
            return Emit(name, props, now, session.Id, tracker.NextSeq(), stack, null, frames, dataEpoch);
        }

        private void EnsureSession(DateTime now)
        {
            DateTime? quietSince = tracker.Advance(now);
            if (quietSince.HasValue)
            {
                EndSession("timeout", quietSince.Value);
            }

            if (!tracker.IsOpen)
            {
                StartSession(now);
            }
        }

        private void StartSession(DateTime now)
        {
            tracker.Begin(UuidV7.New(now), now);
            openLevel = null;
            errors.Reset();
            warnings.Reset();
            logs.Reset();
            lastRepeats = now;
            frameStats.Reset();
            memoryStats.Reset();
            savedPeakMb = 0;
            freezesSent = 0;
            hangs?.Reset(now, tracker.Active);
            var device = new Dictionary<string, object>();
            try
            {
                IDictionary<string, object> provided = host.DeviceProps();
                if (provided != null)
                {
                    foreach (KeyValuePair<string, object> entry in provided)
                    {
                        device[entry.Key] = entry.Value;
                    }
                }
            }
            catch (Exception e)
            {
                log.Warn("Could not read the device properties: " + e.Message);
            }

            if (state.InstallId != null)
            {
                state.SessionCount++;
            }

            if (!EventRules.TryPrepare("session_start", device, out Dictionary<string, object> props, out string problem))
            {
                log.Warn(problem);
                props = new Dictionary<string, object>();
            }

            Emit("session_start", props, now, tracker.Current.Id, tracker.NextSeq());
            SaveSession(now);
            /*
             * At the install's first session, or its first since the app's data was deleted (OnDataEpoch). Marked sent
             * only after the session is stored: a kill between the two sends it again in session 2, never loses it.
             */
            if (state.InstallId != null && !state.FirstLaunchSent)
            {
                Emit("first_launch", new Dictionary<string, object>(), now, tracker.Current.Id, tracker.NextSeq());
                state.FirstLaunchSent = true;
                Save();
            }
        }

        private void EndSession(string reason, DateTime at)
        {
            SessionSnapshot ended = tracker.End();
            if (ended == null)
            {
                return;
            }

            QueueRepeats(ended.Id, host.Clock.UtcNow);
            AddMeasures(ended);
            gameStart = null;
            Emit("session_end", SessionEndProps(ended, at, reason), at, ended.Id, ended.NextSeq);
            state.Session = null;
            Save();
        }

        private void SaveSession(DateTime now)
        {
            state.Session = Snapshot();
            Save();
            savedPeakMb = memoryStats.PeakMb;
            lastSave = now;
        }

        /* The open session as it is saved: with the frames, memory and start so far and the quality level. Null when none is open. */
        private SessionSnapshot Snapshot()
        {
            SessionSnapshot open = tracker.Current;
            if (open != null)
            {
                open.ProcessId = host.ProcessId;
                AddMeasures(open);
            }

            return open;
        }

        private void AddMeasures(SessionSnapshot session)
        {
            session.FrameSeconds = config.CollectFps ? frameStats.Histogram() : null;
            session.Quality = quality;
            session.Memory = memoryStats.Snapshot();
            session.Start = gameStart?.Copy();
        }

        /* Queues an event; returns its id. */
        private string Emit(string name, Dictionary<string, object> props, DateTime at, string sessionId, long seq,
            string stack = null, string log = null, IList<StackFrame> frames = null, long? dataEpoch = null,
            string text = null)
        {
            var e = new HintDotEvent
            {
                DataEpoch = dataEpoch,
                Stack = stack,
                Frames = frames,
                Log = log,
                Text = text,
                EventId = UuidV7.New(host.Clock.UtcNow),
                Name = name,
                ClientTime = at,
                InstallId = state.InstallId,
                AnonId = AnonIdFor(at),
                SessionId = sessionId,
                Seq = seq,
                AppVersion = config.AppVersion ?? string.Empty,
                Platform = config.Platform ?? string.Empty,
                Engine = config.Engine,
                EngineVersion = config.EngineVersion,
                SessionNum = state.InstallId != null ? state.SessionCount : 0,
                Props = props,
            };
            lastEmit = host.Clock.UtcNow;
            queue.Append(e.ToJson(), EventQueue.IsEssential(name));
            writer?.Signal();
            Info("Queued \"" + name + "\".");
            return e.EventId;
        }

        private void Info(string message)
        {
            if (config.VerboseLog)
            {
                log.Info(message);
            }
        }

        /*
         * The anonymous id for an event at `at`. Null with an install id. A new id at the start of each UTC
         * week (the period of the server's anonymisation salt), never for an older week: a session
         * recovered from last week or a clock set back keeps the current id rather than making another.
         */
        private string AnonIdFor(DateTime at)
        {
            if (state.InstallId != null)
            {
                return null;
            }

            string week = AnonymousId.WeekOf(at);
            if (state.AnonId == null || string.CompareOrdinal(week, state.AnonWeek ?? string.Empty) > 0)
            {
                state.AnonId = Guid.NewGuid().ToString("D");
                state.AnonWeek = week;
                Save();
            }

            return state.AnonId;
        }

        /*
         * duration_ms is the span from session_start to session_end, the number a reader checks against the
         * two timestamps. engaged_ms is the part of it the game was focused and not paused. The frame rate,
         * memory, start and quality level are the session's as last counted or saved.
         */
        private static Dictionary<string, object> SessionEndProps(SessionSnapshot ended, DateTime at, string reason)
        {
            long duration = Math.Max(0L, (long)(at - ended.StartedAt).TotalMilliseconds);
            var props = new Dictionary<string, object>
            {
                ["duration_ms"] = duration,
                ["engaged_ms"] = Math.Min(ended.EngagedMs, duration),
                ["reason"] = reason,
            };
            FrameStats.AddProps(ended.FrameSeconds, props);
            MemoryStats.AddProps(ended.Memory, props);
            GameStart.AddProps(ended.Start, props);
            if (ended.Quality != null)
            {
                props["quality"] = ended.Quality;
            }

            return props;
        }

        private static string KeyHash(string apiKey)
        {
            using (SHA256 sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(apiKey));
                return BitConverter.ToString(hash, 0, 8).Replace("-", string.Empty).ToLowerInvariant();
            }
        }
    }
}

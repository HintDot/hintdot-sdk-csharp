using System;
using System.Collections.Generic;
using System.Text;

namespace HintDotSdk.Core
{
    /// <summary>Where and how a <see cref="Dispatcher"/> sends.</summary>
    public sealed class DispatcherSettings
    {
        /// <summary>The ingestion URL, <c>…/v1/events</c>.</summary>
        public string Url;

        /// <summary>The app's ingestion key.</summary>
        public string ApiKey;

        /// <summary>The SDK and its version, <c>unity/0.1.0</c>: marks the batch as an SDK's.</summary>
        public string Sdk;

        /// <summary>How often to look for queued batches while nothing else asks for a send.</summary>
        public TimeSpan Interval;

        /// <summary>True to tell <see cref="ILog.Info"/> each send's outcome and going offline.</summary>
        public bool Verbose;

        /// <summary>
        /// Told the app's data epoch (<c>data_epoch</c>, epoch milliseconds) each accepted batch's answer names, outside
        /// the dispatcher's lock and on the thread the answer came on. <c>null</c> to ignore it.
        /// </summary>
        public Action<long> DataEpoch;

        /// <summary>
        /// Told the app's data epoch and the refused batch's lines when the server refused a batch made for another
        /// epoch (HTTP 409, <c>DATA_EPOCH_CHANGED</c>): the app's data was deleted there. The batch is out of the queue
        /// by then, and <see cref="Dropped"/> is not told of it: the listener decides what of it to queue again.
        /// Outside the dispatcher's lock and on the thread the answer came on. <c>null</c> to ignore it.
        /// </summary>
        public Action<long, IReadOnlyList<string>> DataEpochChanged;

        /// <summary>
        /// The app's data epoch each batch is made for, read as each envelope is built, from any thread and under the
        /// dispatcher's lock, so it must not lock. <c>null</c>, or a <c>null</c> answer: the batch names none.
        /// </summary>
        public Func<long?> KnownDataEpoch;

        /// <summary>
        /// Told the lines of each batch the server stored and the indices among them it refused, outside the
        /// dispatcher's lock and on the thread the answer came on, a quit's answers included. <c>null</c> to ignore it.
        /// </summary>
        public Action<IReadOnlyList<string>, ICollection<int>> Stored;

        /// <summary>
        /// Told the lines of each batch dropped unsent (refused whole but for deleted data, or an event too large), outside the dispatcher's
        /// lock and on the thread the answer came on. <c>null</c> to ignore it.
        /// </summary>
        public Action<IReadOnlyList<string>> Dropped;
    }

    /// <summary>
    /// Sends the queue's batches, oldest first and one request at a time, and applies
    /// <see cref="SendPolicy"/> to each answer.
    /// </summary>
    /// <remarks>
    /// Driven by <see cref="Tick"/>, which the Unity layer calls from the main thread, because
    /// <c>UnityWebRequest</c> lives there. The batch envelope is built at each attempt, so
    /// <c>sent_at</c> is always that attempt's device time: a time kept from an earlier attempt would
    /// make the server shift every event forward by the gap between the two. Thread-safe.
    /// </remarks>
    public sealed class Dispatcher
    {
        private readonly EventQueue queue;
        private readonly ITransport transport;
        private readonly IClock clock;
        private readonly Func<bool> isOnline;
        private readonly ILog log;
        private readonly Random random;
        private readonly DispatcherSettings settings;
        private readonly object gate = new object();

        private bool inFlight;

        /* The batch the request in flight carries, null when none: a quit does not send it again. */
        private QueuedFile onTheWire;
        private bool stopped;
        private int failures;
        private DateTime nextLook = DateTime.MinValue;
        private DateTime backoffUntil = DateTime.MinValue;
        private int? lastStatus;
        private DateTime? lastAnswerAt;
        private bool offline;

        /* Kept across a request in flight, a backoff and going offline, so the answer's interval cannot drop it. */
        private bool flushRequested;

        /* Messages held in memory only (Hold), oldest first. Each goes in a request of its own, before the queue. */
        private readonly List<string> held = new List<string>();

        /// <param name="queue">the batches to send</param>
        /// <param name="transport">sends a request</param>
        /// <param name="clock">the device time for <c>sent_at</c>, the interval and the backoff</param>
        /// <param name="isOnline">false while the device has no network at all. Checked before each attempt</param>
        /// <param name="log">told about dropped batches and a rejected key, and with
        /// <see cref="DispatcherSettings.Verbose"/> about each outcome</param>
        /// <param name="random">the backoff jitter</param>
        /// <param name="settings">the endpoint and the batch envelope</param>
        public Dispatcher(EventQueue queue, ITransport transport, IClock clock, Func<bool> isOnline, ILog log,
            Random random, DispatcherSettings settings)
        {
            this.queue = queue;
            this.transport = transport;
            this.clock = clock;
            this.isOnline = isOnline;
            this.log = log;
            this.random = random;
            this.settings = settings;
        }

        /// <summary>
        /// True once the server answered 401: the key is unknown or was replaced. Nothing is sent
        /// until the next launch. The queue is kept for a corrected key.
        /// </summary>
        public bool Stopped
        {
            get
            {
                lock (gate)
                {
                    return stopped;
                }
            }
        }

        /// <summary>The last answer, a running backoff and a stop, as one consistent snapshot.</summary>
        public SendState State
        {
            get
            {
                lock (gate)
                {
                    DateTime? retryAt = backoffUntil > clock.UtcNow ? backoffUntil : (DateTime?)null;
                    return new SendState(lastStatus, lastAnswerAt, retryAt, stopped);
                }
            }
        }

        /// <summary>The most events <see cref="Hold"/> keeps. A further one drops the oldest.</summary>
        public const int MaxHeld = 50;

        /// <summary>
        /// Starts an attempt when one is due: the interval has passed or <see cref="Flush"/> was
        /// called, no backoff is running, no request is in flight, and the device is online. An event held in
        /// memory (<see cref="Hold"/>) goes first, alone. Else seals the batch being filled, so the newest events go
        /// too, and sends the oldest batch.
        /// </summary>
        /// <param name="heldOnly">true to send only what <see cref="Hold"/> keeps and leave the queue alone</param>
        public void Tick(bool heldOnly = false)
        {
            QueuedFile file;
            string body;
            lock (gate)
            {
                DateTime now = clock.UtcNow;
                if (inFlight || stopped || now < backoffUntil || (now < nextLook && !flushRequested)
                    || (heldOnly && held.Count == 0))
                {
                    return;
                }

                nextLook = now + settings.Interval;
                if (!isOnline())
                {
                    if (!offline)
                    {
                        offline = true;
                        Info("The device is offline: sending waits for the network.");
                    }

                    return;
                }

                offline = false;
                /* Asked for and now answered: the queue is looked at, whatever the outcome. */
                flushRequested = false;

                if (held.Count > 0)
                {
                    /* A held event has no file: the null name tells the answer to take it out of memory. */
                    file = new QueuedFile(null, new[] { held[0] });
                }
                else
                {
                    queue.Seal();
                    file = queue.Oldest();
                    if (file == null)
                    {
                        return;
                    }
                }

                body = Body(file, now);
                inFlight = true;
                onTheWire = file;
            }

            transport.Post(settings.Url, body, result => OnAnswer(file, result));
        }

        /// <summary>
        /// Sends what is queued through <paramref name="quitTransport"/> and blocks the calling thread until the last
        /// answer or until <paramref name="wait"/> has passed in all, whichever comes first. The batch being filled is
        /// sealed and goes first, as it holds the session's end, then the events held in memory, which live there only,
        /// then the other batches oldest first. The batch a request already carries is passed over. With
        /// <paramref name="heldOnly"/> only the events held in memory go: the player did not consent. A batch the server stored is deleted, as is one it refused for good. A
        /// failure, a batch too large or no answer within the bound keeps the batch and sends nothing more: the next
        /// launch sends it, and the server drops the events it already stored. Returns at once, sending nothing,
        /// while offline, during a backoff or after a 401. Never throws for the network.
        /// </summary>
        /// <remarks>
        /// Made for a quit: it needs no frames and touches no backoff, so the dispatcher is not meant to be used after it.
        /// An answer that comes after the bound is still applied to the queue. Thread-safe.
        /// </remarks>
        /// <param name="quitTransport">a transport that answers off the calling thread, as the calling thread waits</param>
        /// <param name="wait">the bound for the whole send. Zero or less starts the first request and returns</param>
        /// <param name="heldOnly">true to send only what <see cref="Hold"/> keeps and leave the queue alone</param>
        public void SendOnQuit(ITransport quitTransport, TimeSpan wait, bool heldOnly = false)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            /* Once: after it the next newest batch is no end, and the oldest go before it. */
            bool newestFirst = !heldOnly;
            while (true)
            {
                QueuedFile file;
                string body;
                lock (gate)
                {
                    DateTime now = clock.UtcNow;
                    if (stopped || now < backoffUntil || !isOnline())
                    {
                        return;
                    }

                    file = NextForQuit(heldOnly, newestFirst);
                    newestFirst = false;
                    if (file == null)
                    {
                        return;
                    }

                    body = Body(file, now);
                }

                var answered = new System.Threading.ManualResetEventSlim(false);
                bool goOn = false;
                quitTransport.Post(settings.Url, body, result =>
                {
                    Outcome outcome = QuitAnswered(file, result);
                    goOn = outcome.Gone;
                    if (outcome.EpochChanged.HasValue)
                    {
                        settings.DataEpochChanged?.Invoke(outcome.EpochChanged.Value, outcome.RefusedLines);
                    }

                    Tell(outcome);
                    answered.Set();
                });

                TimeSpan left = wait - watch.Elapsed;
                if (left <= TimeSpan.Zero || !answered.Wait(left))
                {
                    Info(wait <= TimeSpan.Zero
                        ? "A quit's send went without waiting for its answer: the next launch sends the rest."
                        : "A quit's send got no answer within "
                          + ((long)wait.TotalMilliseconds).ToString(System.Globalization.CultureInfo.InvariantCulture)
                          + " ms: the next launch sends the rest.");
                    return;
                }

                if (!goOn)
                {
                    return;
                }
            }
        }

        /*
         * What a quit sends next, never the one on the wire: the newest batch when `newest`, else a held event, else
         * the oldest batch unless `heldOnly`. Under the lock.
         */
        private QueuedFile NextForQuit(bool heldOnly, bool newest)
        {
            if (newest)
            {
                queue.Seal();
                QueuedFile last = queue.Newest(onTheWire?.Name);
                if (last != null)
                {
                    return last;
                }
            }

            foreach (string line in held)
            {
                if (onTheWire == null || onTheWire.Name != null || !ReferenceEquals(onTheWire.Lines[0], line))
                {
                    return new QueuedFile(null, new[] { line });
                }
            }

            if (heldOnly)
            {
                return null;
            }

            queue.Seal();
            return queue.Oldest(onTheWire?.Name);
        }

        /* Applies the answer to a quit's request. Gone: the batch is gone and the next may go. */
        private Outcome QuitAnswered(QueuedFile file, HttpResult result)
        {
            lock (gate)
            {
                SendAction action = SendPolicy.Decide(result, 1, random).Action;
                if (action == SendAction.Delete)
                {
                    Info("Sent " + file.Lines.Count + " event(s) on quit: HTTP " + result.Status + ".");
                    Dictionary<string, object> data = AnswerData(result.Body);
                    LogRefused(file, data);
                    Remove(file);
                    return new Outcome { Gone = true, Stored = file, Refused = RefusedIndices(data) };
                }

                if (action == SendAction.Drop)
                {
                    long? changed = ChangedEpoch(result);
                    if (changed.HasValue)
                    {
                        Info("The app's data was deleted on the server: a batch of " + file.Lines.Count
                             + " event(s) made for it was dropped on quit.");
                    }
                    else
                    {
                        log.Warn("The server rejected a batch of " + file.Lines.Count + " event(s) with HTTP "
                                 + result.Status + "; it was dropped.");
                    }

                    Remove(file);
                    return changed.HasValue
                        ? new Outcome { Gone = true, EpochChanged = changed, RefusedLines = file.Lines }
                        : new Outcome { Gone = true, Dropped = file };
                }

                Info("Sending " + file.Lines.Count + " event(s) on quit failed ("
                     + (result.Status == 0 ? "no answer" : "HTTP " + result.Status)
                     + "): the next launch sends them.");
                return new Outcome();
            }
        }

        /* What an answer did to its batch, told to the settings' listeners outside the lock. */
        private struct Outcome
        {
            public bool Gone;
            public QueuedFile Stored;
            public ICollection<int> Refused;
            public QueuedFile Dropped;
            public long? Epoch;
            public long? EpochChanged;

            /* The lines of a batch refused for deleted data, handed to DataEpochChanged instead of Dropped. */
            public IReadOnlyList<string> RefusedLines;
        }

        private void Tell(Outcome outcome)
        {
            if (outcome.Stored != null)
            {
                settings.Stored?.Invoke(outcome.Stored.Lines, outcome.Refused);
            }

            if (outcome.Dropped != null)
            {
                settings.Dropped?.Invoke(outcome.Dropped.Lines);
            }
        }

        /// <summary>
        /// Makes the next <see cref="Tick"/> that may send do so without waiting for the interval: at once,
        /// after the answer to a request in flight, at the end of a running backoff (the server asked for
        /// the pause), or when the device is back online.
        /// </summary>
        public void Flush()
        {
            lock (gate)
            {
                flushRequested = true;
            }
        }

        /// <summary>
        /// Keeps one event line in memory only, never on disk, and sends it at the next <see cref="Tick"/> that may
        /// send, before the queue. A failed send keeps it for the next try while the game runs. Past
        /// <see cref="MaxHeld"/> the oldest is dropped with a warning.
        /// </summary>
        /// <param name="json">one JSON object without line breaks (<see cref="HintDotEvent.ToJson"/>)</param>
        public void Hold(string json)
        {
            lock (gate)
            {
                if (held.Count >= MaxHeld)
                {
                    held.RemoveAt(0);
                    log.Warn("More than " + MaxHeld + " events wait in memory to be sent: the oldest was dropped.");
                }

                held.Add(json);
                flushRequested = true;
            }
        }

        /// <summary>
        /// Forgets the backoff and a pending <see cref="Flush"/>: the queue was cleared, there is nothing to send. Events
        /// held in memory (<see cref="Hold"/>) stay.
        /// </summary>
        public void Reset()
        {
            lock (gate)
            {
                failures = 0;
                backoffUntil = DateTime.MinValue;
                flushRequested = false;
            }
        }

        private void OnAnswer(QueuedFile file, HttpResult result)
        {
            Outcome outcome = Answered(file, result);
            if (outcome.Epoch.HasValue)
            {
                settings.DataEpoch?.Invoke(outcome.Epoch.Value);
            }

            if (outcome.EpochChanged.HasValue)
            {
                settings.DataEpochChanged?.Invoke(outcome.EpochChanged.Value, outcome.RefusedLines);
            }

            Tell(outcome);
        }

        /* Applies the answer: what it did to the batch, with the data epoch an accepted batch's answer names. */
        private Outcome Answered(QueuedFile file, HttpResult result)
        {
            var told = new Outcome();
            lock (gate)
            {
                inFlight = false;
                onTheWire = null;
                SendDecision decision = SendPolicy.Decide(result, failures + 1, random);
                DateTime now = clock.UtcNow;
                lastStatus = result.Status;
                lastAnswerAt = now;
                switch (decision.Action)
                {
                    case SendAction.Delete:
                        Info("Sent " + file.Lines.Count + " event(s): HTTP " + result.Status + ".");
                        Dictionary<string, object> data = AnswerData(result.Body);
                        LogRefused(file, data);
                        told.Epoch = data != null && data.TryGetValue("data_epoch", out object named) && named is long n
                            ? n
                            : (long?)null;
                        told.Stored = file;
                        told.Refused = RefusedIndices(data);
                        Remove(file);
                        break;
                    case SendAction.Drop:
                        told.EpochChanged = ChangedEpoch(result);
                        if (told.EpochChanged.HasValue)
                        {
                            Info("The app's data was deleted on the server: a batch of " + file.Lines.Count
                                 + " event(s) made for it was dropped.");
                        }
                        else
                        {
                            log.Warn("The server rejected a batch of " + file.Lines.Count + " event(s) with HTTP "
                                     + result.Status + "; it was dropped.");
                        }

                        if (told.EpochChanged.HasValue)
                        {
                            told.RefusedLines = file.Lines;
                        }
                        else
                        {
                            told.Dropped = file;
                        }

                        Remove(file);
                        break;
                    case SendAction.Split:
                        SplitOutcome outcome = file.Name == null ? SplitOutcome.SingleEvent : queue.Split(file);
                        if (outcome == SplitOutcome.Failed)
                        {
                            /* The batch stays whole: it is split at a later attempt, after a pause as for a failed send. */
                            failures++;
                            backoffUntil = now + SendPolicy.Backoff(failures, random);
                            Info("A batch of " + file.Lines.Count + " event(s) is too large (HTTP 413) and could not be "
                                 + "split now: next try in " + Seconds(backoffUntil - now) + ".");
                            return told;
                        }

                        if (outcome == SplitOutcome.Split)
                        {
                            Info("A batch of " + file.Lines.Count + " event(s) is too large (HTTP 413): split in two, the halves go next.");
                        }

                        if (outcome == SplitOutcome.SingleEvent)
                        {
                            log.Warn("An event is larger than the server accepts (HTTP 413); it was dropped.");
                            told.Dropped = file;
                            Remove(file);
                        }

                        break;
                    case SendAction.Stop:
                        log.Warn("The server does not know this API key (HTTP 401). Sending stops until the next "
                                 + "launch; queued events are kept.");
                        stopped = true;
                        return told;
                    case SendAction.Retry:
                        failures++;
                        backoffUntil = now + decision.Delay;
                        Info("Sending " + file.Lines.Count + " event(s) failed ("
                             + (result.Status == 0 ? "no answer" : "HTTP " + result.Status) + "): next try in "
                             + Seconds(decision.Delay) + ".");
                        return told;
                }

                /*
                 * Answered: the rest of a backlog goes at the next tick, new events at the interval. A held event took
                 * the attempt a flush asked for, so the queue is looked at next too.
                 */
                failures = 0;
                backoffUntil = DateTime.MinValue;
                nextLook = file.Name == null || held.Count > 0 || queue.HasSealed()
                    ? DateTime.MinValue
                    : now + settings.Interval;
            }

            return told;
        }

        /* Takes a sent or dropped batch away: a held event from memory, a queued batch from disk. Under the lock. */
        private void Remove(QueuedFile file)
        {
            if (file.Name == null)
            {
                held.Remove(file.Lines[0]);
            }
            else
            {
                queue.Delete(file);
            }
        }

        /*
         * The events the server stored the batch without, named in its answer as
         * refused: [{index, reason, field}], index into the batch's events. One warning each, so a
         * rule the device does not check (or a newer one) still shows in the developer's console. A
         * body that is not that shape is ignored: the batch was taken either way.
         */
        private void LogRefused(QueuedFile file, Dictionary<string, object> data)
        {
            if (data == null || !(data.TryGetValue("refused", out object list) && list is List<object> refused))
            {
                return;
            }

            foreach (object item in refused)
            {
                if (!(item is Dictionary<string, object> entry))
                {
                    continue;
                }

                long index = entry.TryGetValue("index", out object at) && at is long n ? n : -1;
                string name = index >= 0 && index < file.Lines.Count ? EventName(file.Lines[(int)index]) : null;
                string reason = entry.TryGetValue("reason", out object why) ? why as string : null;
                string field = entry.TryGetValue("field", out object what) ? what as string : null;
                log.Warn("The server refused the event \"" + (name ?? "?") + "\": " + (reason ?? "unknown reason")
                         + (string.IsNullOrEmpty(field) ? "" : " (" + field + ")")
                         + ".");
            }
        }

        /* The indices of the batch's events the answer names as refused; empty when none or not that shape. */
        private static ICollection<int> RefusedIndices(Dictionary<string, object> data)
        {
            var indices = new HashSet<int>();
            if (data == null || !(data.TryGetValue("refused", out object list) && list is List<object> refused))
            {
                return indices;
            }

            foreach (object item in refused)
            {
                if (item is Dictionary<string, object> entry && entry.TryGetValue("index", out object at) && at is long n
                    && n >= 0 && n <= int.MaxValue)
                {
                    indices.Add((int)n);
                }
            }

            return indices;
        }

        /* The app's data epoch a refusal names when the batch was made for another one (409 DATA_EPOCH_CHANGED), else null. */
        private static long? ChangedEpoch(HttpResult result)
        {
            if (result.Status != 409 || result.Body == null)
            {
                return null;
            }

            Dictionary<string, object> answer = JsonReader.TryParseObject(result.Body);
            if (answer == null || !(answer.TryGetValue("code", out object code) && code as string == "DATA_EPOCH_CHANGED")
                || !(answer.TryGetValue("args", out object args) && args is Dictionary<string, object> named)
                || !(named.TryGetValue("dataEpoch", out object epoch) && epoch is long value))
            {
                return null;
            }

            return value;
        }

        /* The answer's data object, or null when the body is not JSON of the server's envelope. */
        private static Dictionary<string, object> AnswerData(string body)
        {
            Dictionary<string, object> answer = body == null ? null : JsonReader.TryParseObject(body);
            return answer != null && answer.TryGetValue("data", out object data) ? data as Dictionary<string, object> : null;
        }

        private void Info(string message)
        {
            if (settings.Verbose)
            {
                log.Info(message);
            }
        }

        private static string Seconds(TimeSpan span)
        {
            return Math.Ceiling(span.TotalSeconds).ToString(System.Globalization.CultureInfo.InvariantCulture) + " s";
        }

        private static string EventName(string line)
        {
            Dictionary<string, object> fields = JsonReader.TryParseObject(line);
            return fields != null && fields.TryGetValue("name", out object name) ? name as string : null;
        }

        private string Body(QueuedFile file, DateTime now)
        {
            var text = new StringBuilder(256 * file.Lines.Count + 128);
            text.Append("{\"api_key\":");
            JsonWriter.AppendString(text, settings.ApiKey);
            text.Append(",\"sent_at\":");
            JsonWriter.AppendString(text, HintDotEvent.Iso(now));
            text.Append(",\"sdk\":");
            JsonWriter.AppendString(text, settings.Sdk);
            long? epoch = settings.KnownDataEpoch?.Invoke();
            if (epoch.HasValue)
            {
                text.Append(",\"data_epoch\":").Append(epoch.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }

            text.Append(",\"events\":[");
            for (int i = 0; i < file.Lines.Count; i++)
            {
                if (i > 0)
                {
                    text.Append(',');
                }

                text.Append(file.Lines[i]);
            }

            text.Append("]}");
            return text.ToString();
        }
    }
}

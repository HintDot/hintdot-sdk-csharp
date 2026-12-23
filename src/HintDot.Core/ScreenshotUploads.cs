using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace HintDotSdk.Core
{
    /*
     * Feedback screenshots waiting to be uploaded. A picture goes in a request of its own once the server stored its
     * message (Stored), never before, because the server takes a picture only for a message it has. A message dropped or
     * refused takes its picture with it. With consent a picture waits on disk ({folder}/{event id}.jpg, renamed to
     * .ready.jpg once its message is stored), so a game closed or offline sends it at the next launch. Without consent it
     * lives in memory only and is lost on quit. At most MaxWaiting wait: a further one drops the oldest.
     * Thread-safe: Stored and Dropped come on the thread a batch's answer came on.
     */
    internal sealed class ScreenshotUploads
    {
        /* The most pictures that wait, as many as one session may store. */
        public const int MaxWaiting = 3;

        private const string Waiting = ".jpg";
        private const string Ready = ".ready.jpg";
        private const string Partial = ".part";

        private sealed class Pending
        {
            public string EventId;

            /* The bytes of a picture in memory, null for one on disk until it is read for its upload. */
            public byte[] Jpeg;

            /* The file of a picture on disk, null for one in memory. */
            public string Path;

            /* Its message was stored: it may be uploaded. */
            public bool Ready;
        }

        private readonly string folder;
        private readonly string endpoint;
        private readonly string apiKey;
        private readonly ITransport transport;
        private readonly IClock clock;
        private readonly Func<bool> isOnline;
        private readonly ILog log;
        private readonly Random random;
        private readonly Action<string> info;
        private readonly object gate = new object();
        private readonly List<Pending> pending = new List<Pending>();

        private bool inFlight;
        private bool stopped;
        private int failures;
        private DateTime backoffUntil = DateTime.MinValue;

        public ScreenshotUploads(string folder, string endpoint, string apiKey, ITransport transport, IClock clock,
            Func<bool> isOnline, ILog log, Random random, Action<string> info)
        {
            this.folder = folder;
            this.endpoint = endpoint.TrimEnd('/');
            this.apiKey = apiKey;
            this.transport = transport;
            this.clock = clock;
            this.isOnline = isOnline;
            this.log = log;
            this.random = random;
            this.info = info;
        }

        /* How many pictures wait, in memory and on disk. */
        public int Count
        {
            get
            {
                lock (gate)
                {
                    return pending.Count;
                }
            }
        }

        /* Picks up the pictures an earlier run left on disk, oldest first. Writes nothing when the folder is missing. */
        public void Load()
        {
            lock (gate)
            {
                if (!Directory.Exists(folder))
                {
                    return;
                }

                try
                {
                    foreach (string partial in Directory.GetFiles(folder, "*" + Partial))
                    {
                        File.Delete(partial);
                    }

                    /* Event ids are UUIDv7: by name is by time. */
                    foreach (string path in Directory.GetFiles(folder, "*" + Waiting).OrderBy(p => p, StringComparer.Ordinal))
                    {
                        string name = System.IO.Path.GetFileName(path);
                        bool ready = name.EndsWith(Ready, StringComparison.Ordinal);
                        string id = name.Substring(0, name.Length - (ready ? Ready : Waiting).Length);
                        pending.Add(new Pending { EventId = id, Path = path, Ready = ready });
                    }
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                {
                    log.Warn("Feedback screenshots left by an earlier run could not be read: " + e.Message);
                }

                while (pending.Count > MaxWaiting)
                {
                    Forget(pending[0]);
                }
            }
        }

        /*
         * Keeps the picture of the message `eventId` until the message is stored. `onDisk` writes it to disk, for a
         * message in the queue on disk. A picture that cannot be written waits in memory.
         */
        public void Add(string eventId, byte[] jpeg, bool onDisk)
        {
            lock (gate)
            {
                if (pending.Count >= MaxWaiting)
                {
                    log.Warn("More than " + MaxWaiting + " feedback screenshots wait to be sent: the oldest was dropped.");
                    Forget(pending[0]);
                }

                var item = new Pending { EventId = eventId, Jpeg = jpeg };
                if (onDisk)
                {
                    string path = System.IO.Path.Combine(folder, eventId + Waiting);
                    try
                    {
                        Directory.CreateDirectory(folder);
                        string partial = path + Partial;
                        File.WriteAllBytes(partial, jpeg);
                        File.Move(partial, path);
                        item.Path = path;
                        item.Jpeg = null;
                    }
                    catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                    {
                        info("A feedback screenshot could not be written to disk: it waits in memory (" + e.Message + ").");
                    }
                }

                pending.Add(item);
            }
        }

        /* A batch the server stored: its messages' pictures may go, those of the messages it refused are dropped. */
        public void Stored(IReadOnlyList<string> lines, ICollection<int> refused)
        {
            lock (gate)
            {
                foreach (Pending item in pending.ToList())
                {
                    if (item.Ready)
                    {
                        continue;
                    }

                    int index = IndexOf(lines, item.EventId);
                    if (index < 0)
                    {
                        continue;
                    }

                    if (refused != null && refused.Contains(index))
                    {
                        log.Warn("The server refused a feedback message: its screenshot is not sent.");
                        Forget(item);
                        continue;
                    }

                    item.Ready = true;
                    if (item.Path != null)
                    {
                        string ready = System.IO.Path.Combine(folder, item.EventId + Ready);
                        try
                        {
                            File.Move(item.Path, ready);
                            item.Path = ready;
                        }
                        catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                        {
                            /* Still ready in this run. A next launch that finds it waiting drops it with the oldest. */
                        }
                    }
                }
            }
        }

        /* A batch dropped unsent: its messages will never be stored, so their pictures go too. */
        public void Dropped(IReadOnlyList<string> lines)
        {
            lock (gate)
            {
                foreach (Pending item in pending.ToList())
                {
                    if (!item.Ready && IndexOf(lines, item.EventId) >= 0)
                    {
                        Forget(item);
                    }
                }
            }
        }

        /*
         * Drops every waiting picture, in memory and on disk, as the queue is cleared: a "no", an opt-out or the app's
         * data deleted on the server. An upload already on the wire still ends.
         */
        public void Clear()
        {
            ClearExcept(null);
        }

        /*
         * As Clear, keeping the pictures of the messages `kept` names by event id (null keeps none): the app's data was
         * deleted on the server, and these messages are queued again.
         */
        public void ClearExcept(ICollection<string> kept)
        {
            lock (gate)
            {
                foreach (Pending item in pending.ToList())
                {
                    if (kept == null || !kept.Contains(item.EventId))
                    {
                        Forget(item);
                    }
                }
            }
        }

        /*
         * Uploads the oldest picture whose message is stored, one request at a time, when no backoff runs, the key was
         * not refused and the device is online.
         */
        public void Tick()
        {
            Pending item;
            byte[] jpeg;
            lock (gate)
            {
                if (inFlight || stopped || clock.UtcNow < backoffUntil)
                {
                    return;
                }

                item = pending.FirstOrDefault(p => p.Ready);
                if (item == null || !isOnline())
                {
                    return;
                }

                jpeg = item.Jpeg;
                if (jpeg == null)
                {
                    try
                    {
                        jpeg = File.ReadAllBytes(item.Path);
                    }
                    catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                    {
                        log.Warn("A feedback screenshot could not be read from disk: it was dropped (" + e.Message + ").");
                        Forget(item);
                        return;
                    }
                }

                inFlight = true;
            }

            transport.PostJpeg(endpoint + "/v1/feedback/" + item.EventId + "/screenshot", apiKey, jpeg,
                result => Answered(item, result));
        }

        private void Answered(Pending item, HttpResult result)
        {
            lock (gate)
            {
                inFlight = false;
                int status = result.Status;
                if ((status >= 200 && status < 300) || status == 409)
                {
                    /* Stored, or the message has one already or its session has its cap: either way nothing to send. */
                    info("Sent a feedback screenshot: HTTP " + status + ".");
                    failures = 0;
                    Forget(item);
                    return;
                }

                if (status == 401)
                {
                    log.Warn("The server does not know this API key (HTTP 401): feedback screenshots are not sent until "
                             + "the next launch.");
                    stopped = true;
                    return;
                }

                if (status == 0 || status == 408 || status == 429 || status >= 500)
                {
                    failures++;
                    TimeSpan delay = SendPolicy.Backoff(failures, random);
                    if (result.RetryAfter.HasValue && result.RetryAfter.Value > delay)
                    {
                        delay = result.RetryAfter.Value;
                    }

                    backoffUntil = clock.UtcNow + delay;
                    info("Sending a feedback screenshot failed ("
                         + (status == 0 ? "no answer" : "HTTP " + status) + "): next try in "
                         + Math.Ceiling(delay.TotalSeconds).ToString(System.Globalization.CultureInfo.InvariantCulture)
                         + " s.");
                    return;
                }

                log.Warn("The server refused a feedback screenshot with HTTP " + status + "; it was dropped.");
                failures = 0;
                Forget(item);
            }
        }

        /* Takes a picture away, its file too. Under the lock. */
        private void Forget(Pending item)
        {
            pending.Remove(item);
            if (item.Path == null)
            {
                return;
            }

            try
            {
                File.Delete(item.Path);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                log.Warn("A feedback screenshot could not be deleted from disk: " + e.Message);
            }
        }

        /* The index of the line that is the event `eventId`, -1 when none. */
        private static int IndexOf(IReadOnlyList<string> lines, string eventId)
        {
            string key = "{\"event_id\":\"" + eventId + "\"";
            for (int i = 0; i < lines.Count; i++)
            {
                if (lines[i].StartsWith(key, StringComparison.Ordinal))
                {
                    return i;
                }
            }

            return -1;
        }
    }
}

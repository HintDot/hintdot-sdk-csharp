using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace HintDotSdk.Core
{
    /*
     * The files of feedback messages waiting to be uploaded: screenshots and saves. A file goes in a request of its own
     * once the server stored its message (Stored), never before, because the server takes a file only for a message it
     * has. A message dropped or refused takes its files with it. With consent a file waits on disk, so a game closed or
     * offline sends it at the next launch: a screenshot as {screenshots}/{event id}.jpg, a save as
     * {saves}/{event id}.save.gz beside its name and time in {event id}.save.json, each renamed with .ready once its
     * message is stored. Without consent a file lives in memory only and is lost on quit. At most MaxScreenshots and
     * MaxSaves wait: a further one drops the oldest of its kind. A save may still be compressing when its message is
     * sent: it waits for that, and while the connection is metered when the Wi-Fi rule is on. Thread-safe: Stored and
     * Dropped come on the thread a batch's answer came on.
     */
    internal sealed class AttachmentUploads
    {
        /* The most screenshots that wait. */
        public const int MaxScreenshots = 3;

        /* The most saves that wait: each may be 50 MB. */
        public const int MaxSaves = 1;

        private const string Partial = ".part";

        private enum Kind
        {
            Screenshot,
            Save,
        }

        /* One kind's uploads: one request at a time, and its own backoff. Under the lock. */
        private sealed class Lane
        {
            public bool InFlight;
            public int Failures;
            public DateTime BackoffUntil = DateTime.MinValue;
        }

        private sealed class Pending
        {
            public string EventId;
            public Kind Kind;

            /* The bytes of a file in memory, null for one on disk until it is read for its upload. */
            public byte[] Bytes;

            /* The file on disk, null for one in memory or a save still compressing. */
            public string Path;

            /* A save's capture while it compresses; null once its file was taken over, and for a screenshot. */
            public SaveCapture Capture;

            /* A save's name and time. */
            public string Name;
            public DateTime SavedAtUtc;

            /* Its message was stored: it may be uploaded. */
            public bool Ready;
        }

        private readonly string screenshotFolder;
        private readonly string saveFolder;
        private readonly string endpoint;
        private readonly string apiKey;
        private readonly ITransport transport;
        private readonly IClock clock;
        private readonly Func<bool> isOnline;
        private readonly Func<bool> mayUploadSave;
        private readonly ILog log;
        private readonly Random random;
        private readonly Action<string> info;
        private readonly object gate = new object();
        private readonly List<Pending> pending = new List<Pending>();

        /* Pictures and saves go in lanes of their own: a 50 MB save failing or on the wire never holds a picture. */
        private readonly Lane screenshotLane = new Lane();
        private readonly Lane saveLane = new Lane();
        private bool stopped;

        /* mayUploadSave: false while a save must wait for an unmetered connection. */
        public AttachmentUploads(string screenshotFolder, string saveFolder, string endpoint, string apiKey,
            ITransport transport, IClock clock, Func<bool> isOnline, Func<bool> mayUploadSave, ILog log, Random random,
            Action<string> info)
        {
            this.screenshotFolder = screenshotFolder;
            this.saveFolder = saveFolder;
            this.endpoint = endpoint.TrimEnd('/');
            this.apiKey = apiKey;
            this.transport = transport;
            this.clock = clock;
            this.isOnline = isOnline;
            this.mayUploadSave = mayUploadSave;
            this.log = log;
            this.random = random;
            this.info = info;
        }

        /* How many files wait, in memory and on disk. */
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

        /* How many saves wait. */
        public int SaveCount
        {
            get
            {
                lock (gate)
                {
                    return pending.Count(p => p.Kind == Kind.Save);
                }
            }
        }

        /*
         * Picks up the files an earlier run left on disk, oldest first, and deletes the leftovers of a capture or a
         * write it did not finish. Writes nothing when a folder is missing.
         */
        public void Load()
        {
            lock (gate)
            {
                LoadKind(Kind.Screenshot);
                LoadKind(Kind.Save);
                Trim(Kind.Screenshot);
                Trim(Kind.Save);
            }
        }

        private void LoadKind(Kind kind)
        {
            string folder = FolderOf(kind);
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

                if (kind == Kind.Save)
                {
                    foreach (string capture in Directory.GetFiles(folder, "capture-*"))
                    {
                        File.Delete(capture);
                    }
                }

                string waiting = Suffix(kind, false);
                string ready = Suffix(kind, true);
                /* Event ids are UUIDv7: by name is by time. */
                foreach (string path in Directory.GetFiles(folder, "*" + waiting).OrderBy(p => p, StringComparer.Ordinal))
                {
                    string name = System.IO.Path.GetFileName(path);
                    bool isReady = name.EndsWith(ready, StringComparison.Ordinal);
                    string id = name.Substring(0, name.Length - (isReady ? ready : waiting).Length);
                    var item = new Pending { EventId = id, Kind = kind, Path = path, Ready = isReady };
                    if (kind == Kind.Save && !ReadMeta(item))
                    {
                        File.Delete(path);
                        continue;
                    }

                    pending.Add(item);
                }
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                log.Warn("Feedback files left by an earlier run could not be read: " + e.Message);
            }
        }

        /*
         * Keeps the picture of the message `eventId` until the message is stored. `onDisk` writes it to disk, for a
         * message in the queue on disk. A picture that cannot be written waits in memory.
         */
        public void AddScreenshot(string eventId, byte[] jpeg, bool onDisk)
        {
            lock (gate)
            {
                MakeRoom(Kind.Screenshot);
                var item = new Pending { EventId = eventId, Kind = Kind.Screenshot, Bytes = jpeg };
                if (onDisk)
                {
                    string path = System.IO.Path.Combine(screenshotFolder, eventId + Suffix(Kind.Screenshot, false));
                    try
                    {
                        Directory.CreateDirectory(screenshotFolder);
                        string partial = path + Partial;
                        File.WriteAllBytes(partial, jpeg);
                        File.Move(partial, path);
                        item.Path = path;
                        item.Bytes = null;
                    }
                    catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                    {
                        info("A feedback screenshot could not be written to disk: it waits in memory (" + e.Message + ").");
                    }
                }

                pending.Add(item);
            }
        }

        /*
         * Keeps the save of the message `eventId` until the message is stored, taking the capture over: its file, once
         * compressed, becomes the upload's. A capture made with consent is on disk, one made without in memory.
         */
        public void AddSave(string eventId, SaveCapture capture)
        {
            lock (gate)
            {
                MakeRoom(Kind.Save);
                var item = new Pending { EventId = eventId, Kind = Kind.Save, Capture = capture, Name = capture.Name };
                pending.Add(item);
                TakeOver(item);
            }
        }

        /* A batch the server stored: its messages' files may go, those of the messages it refused are dropped. */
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
                        log.Warn("The server refused a feedback message: its " + Noun(item.Kind) + " is not sent.");
                        Forget(item);
                        continue;
                    }

                    item.Ready = true;
                    if (item.Path != null)
                    {
                        string ready = System.IO.Path.Combine(FolderOf(item.Kind), item.EventId + Suffix(item.Kind, true));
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

        /* A batch dropped unsent: its messages will never be stored, so their files go too. */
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
         * Drops every waiting file, in memory and on disk, as the queue is cleared: a "no", an opt-out or the app's data
         * deleted on the server. An upload already on the wire still ends.
         */
        public void Clear()
        {
            ClearExcept(null);
        }

        /*
         * As Clear, keeping the files of the messages `kept` names by event id (null keeps none): the app's data was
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
         * Uploads the oldest picture and the oldest save whose messages are stored, one request of each kind at a time,
         * each when its kind's backoff does not run, the key was not refused and the device is online. A save waits
         * while it compresses and while it may not use the connection.
         */
        public void Tick()
        {
            Tick(Kind.Screenshot);
            Tick(Kind.Save);
        }

        private void Tick(Kind kind)
        {
            Pending item = null;
            byte[] body;
            string path;
            lock (gate)
            {
                Lane lane = LaneOf(kind);
                if (lane.InFlight || stopped || clock.UtcNow < lane.BackoffUntil)
                {
                    return;
                }

                if (kind == Kind.Save)
                {
                    foreach (Pending p in pending.Where(p => p.Capture != null).ToList())
                    {
                        TakeOver(p);
                    }

                    if (!mayUploadSave())
                    {
                        return;
                    }
                }

                item = pending.FirstOrDefault(p => p.Kind == kind && p.Ready && p.Capture == null);
                if (item == null || !isOnline())
                {
                    return;
                }

                body = item.Bytes;
                path = item.Path;
                if (item.Kind == Kind.Screenshot && body == null)
                {
                    try
                    {
                        body = File.ReadAllBytes(path);
                    }
                    catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                    {
                        log.Warn("A feedback screenshot could not be read from disk: it was dropped (" + e.Message + ").");
                        Forget(item);
                        return;
                    }
                }

                lane.InFlight = true;
            }

            Pending sent = item;
            if (item.Kind == Kind.Screenshot)
            {
                transport.PostFile(endpoint + "/v1/feedback/" + item.EventId + "/screenshot", apiKey, "image/jpeg",
                    null, body, null, result => Answered(sent, result));
            }
            else
            {
                var headers = new Dictionary<string, string>
                {
                    ["X-File-Name"] = Uri.EscapeDataString(item.Name),
                    ["X-Saved-At"] = item.SavedAtUtc.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
                };
                transport.PostFile(endpoint + "/v1/feedback/" + item.EventId + "/save", apiKey, "application/gzip",
                    headers, body, body == null ? path : null, result => Answered(sent, result));
            }
        }

        private void Answered(Pending item, HttpResult result)
        {
            lock (gate)
            {
                Lane lane = LaneOf(item.Kind);
                lane.InFlight = false;
                int status = result.Status;
                string noun = Noun(item.Kind);
                if (status >= 200 && status < 300)
                {
                    info("Sent a feedback " + noun + ": HTTP " + status + ".");
                    lane.Failures = 0;
                    Forget(item);
                    return;
                }

                if (status == 409)
                {
                    log.Warn("The server did not store a feedback " + noun + " (HTTP 409): its message has one, the app "
                             + "takes none, or the player reached the day's limit set in the app's settings.");
                    lane.Failures = 0;
                    Forget(item);
                    return;
                }

                if (status == 401)
                {
                    log.Warn("The server does not know this API key (HTTP 401): feedback files are not sent until "
                             + "the next launch.");
                    stopped = true;
                    return;
                }

                if (status == 0 || status == 408 || status == 429 || status >= 500)
                {
                    lane.Failures++;
                    TimeSpan delay = SendPolicy.Backoff(lane.Failures, random);
                    if (result.RetryAfter.HasValue && result.RetryAfter.Value > delay)
                    {
                        delay = result.RetryAfter.Value;
                    }

                    lane.BackoffUntil = clock.UtcNow + delay;
                    info("Sending a feedback " + noun + " failed ("
                         + (status == 0 ? "no answer" : "HTTP " + status) + "): next try in "
                         + Math.Ceiling(delay.TotalSeconds).ToString(CultureInfo.InvariantCulture) + " s.");
                    return;
                }

                log.Warn("The server refused a feedback " + noun + " with HTTP " + status + "; it was dropped.");
                lane.Failures = 0;
                Forget(item);
            }
        }

        private Lane LaneOf(Kind kind)
        {
            return kind == Kind.Screenshot ? screenshotLane : saveLane;
        }

        /*
         * Takes a save's compressed file over from its capture once it is ready: a file on disk moves to the upload's
         * name beside its name and time, so a next launch sends it. A failed capture drops the save. Under the lock.
         */
        private void TakeOver(Pending item)
        {
            SaveCapture capture = item.Capture;
            SaveCapture.Stage stage = capture.Current;
            if (stage == SaveCapture.Stage.Compressing)
            {
                return;
            }

            item.Capture = null;
            if (stage == SaveCapture.Stage.Failed)
            {
                pending.Remove(item);
                return;
            }

            item.SavedAtUtc = capture.SavedAtUtc;
            if (capture.GzipPath == null)
            {
                item.Bytes = capture.Gzip;
                return;
            }

            string path = System.IO.Path.Combine(saveFolder, item.EventId + Suffix(Kind.Save, item.Ready));
            try
            {
                WriteMeta(item);
                File.Move(capture.GzipPath, path);
                capture.GzipPath = path;
                item.Path = path;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                /* Sent from where it is in this run, lost on quit. */
                item.Path = capture.GzipPath;
                info("A feedback save file could not be kept for the next launch: " + e.Message);
            }
        }

        private void WriteMeta(Pending item)
        {
            string meta = MetaPath(item.EventId);
            string partial = meta + Partial;
            string json = JsonWriter.Write(new Dictionary<string, object>
            {
                ["name"] = item.Name,
                ["saved_at"] = item.SavedAtUtc.ToString("o", CultureInfo.InvariantCulture),
            });
            File.WriteAllText(partial, json);
            if (File.Exists(meta))
            {
                File.Delete(meta);
            }

            File.Move(partial, meta);
        }

        /* A save's name and time from its .save.json; false when it is missing or unreadable. */
        private bool ReadMeta(Pending item)
        {
            try
            {
                var meta = JsonReader.Parse(File.ReadAllText(MetaPath(item.EventId))) as Dictionary<string, object>;
                if (meta == null || !(meta.TryGetValue("name", out object name) && name is string text)
                                 || !(meta.TryGetValue("saved_at", out object at) && at is string time))
                {
                    return false;
                }

                item.Name = text;
                item.SavedAtUtc = DateTime.Parse(time, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)
                    .ToUniversalTime();
                return true;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is FormatException)
            {
                return false;
            }
        }

        /* Drops the oldest of a kind when a new one would pass its most. Under the lock. */
        private void MakeRoom(Kind kind)
        {
            int most = kind == Kind.Screenshot ? MaxScreenshots : MaxSaves;
            if (pending.Count(p => p.Kind == kind) >= most)
            {
                log.Warn("More than " + most + " feedback " + Noun(kind) + (most == 1 ? "" : "s")
                         + " wait to be sent: the oldest was dropped.");
                Forget(pending.First(p => p.Kind == kind));
            }
        }

        private void Trim(Kind kind)
        {
            int most = kind == Kind.Screenshot ? MaxScreenshots : MaxSaves;
            while (pending.Count(p => p.Kind == kind) > most)
            {
                Forget(pending.First(p => p.Kind == kind));
            }
        }

        /* Takes a file away, from disk too, and lets a save's capture go. Under the lock. */
        private void Forget(Pending item)
        {
            pending.Remove(item);
            if (item.Capture != null)
            {
                item.Capture.Release(log);
                return;
            }

            Delete(item.Path);
            if (item.Kind == Kind.Save && item.Path != null)
            {
                Delete(MetaPath(item.EventId));
            }
        }

        private void Delete(string path)
        {
            if (path == null)
            {
                return;
            }

            try
            {
                File.Delete(path);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                log.Warn("A feedback file could not be deleted from disk: " + e.Message);
            }
        }

        private string FolderOf(Kind kind)
        {
            return kind == Kind.Screenshot ? screenshotFolder : saveFolder;
        }

        private string MetaPath(string eventId)
        {
            return System.IO.Path.Combine(saveFolder, eventId + ".save.json");
        }

        private static string Suffix(Kind kind, bool ready)
        {
            if (kind == Kind.Screenshot)
            {
                return ready ? ".ready.jpg" : ".jpg";
            }

            return ready ? ".ready.save.gz" : ".save.gz";
        }

        private static string Noun(Kind kind)
        {
            return kind == Kind.Screenshot ? "screenshot" : "save file";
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

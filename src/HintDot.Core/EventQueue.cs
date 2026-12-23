using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace HintDotSdk.Core
{
    /// <summary>
    /// The events waiting to be sent, kept on disk so that offline play survives a quit, a crash and
    /// days without a connection.
    /// </summary>
    /// <remarks>
    /// <para>
    /// One file is one batch: <c>current.ndjson</c> collects events, one JSON object per line, and is
    /// sealed under a UUID v7 name (so the folder sorts by age) when it reaches
    /// <see cref="MaxEventsPerFile"/> or at a send attempt. A sealed file is sent as often as needed
    /// with the same lines, and the server drops the repeats by <c>event_id</c>.
    /// </para>
    /// <para>
    /// <see cref="Append"/> only buffers in memory and is cheap on any thread. <see cref="Persist"/>
    /// writes the buffer, and every other operation persists first. A line torn by a crash is skipped
    /// on read. The folder is capped by <see cref="MaxAge"/> and by a size, the oldest files losing their
    /// events first, all but the essential ones (<see cref="IsEssential"/>). Nothing is written to disk before the first event, so an empty queue leaves no folder.
    /// </para>
    /// <para>
    /// A file that cannot be deleted stays on disk and in the queue's view of it, so a reopened queue
    /// sees what this one saw. A batch the queue is done with (sent, dropped) is never returned again:
    /// a <c>.done</c> marker beside it says so after a restart, and the deletion is retried later. A copy
    /// (a kept batch, a split half) whose original is still on disk is never sent: the original is.
    /// </para>
    /// <para>
    /// <see cref="Clear"/> never lets a cleared event go. A batch being filled that it can neither delete nor empty
    /// is kept out of sending under a <c>current.cleared</c> marker, also after a restart: new events wait in memory
    /// until the file can be emptied.
    /// </para>
    /// <para>Thread-safe: every member takes one lock.</para>
    /// </remarks>
    public sealed class EventQueue
    {
        /// <summary>Events per file: the most the server accepts in one batch.</summary>
        public const int MaxEventsPerFile = 100;

        /// <summary>The size cap of the folder, 10 MB.</summary>
        public const long DefaultMaxBytes = 10L * 1024 * 1024;

        /// <summary>Files older than this are dropped. The server rejects events older than 31 days.</summary>
        public static readonly TimeSpan MaxAge = TimeSpan.FromDays(30);

        private const string CurrentName = "current.ndjson";
        private const string Extension = ".ndjson";

        /* Marks a batch that holds only essential events after the size cap made room from it. */
        private const string KeptSuffix = "-k";

        /* Beside a batch the queue is done with but could not delete: it is never sent again. */
        private const string DoneExtension = ".done";

        /* Says current.ndjson holds events Clear could neither delete nor empty: they are never sealed or sent. */
        private const string ClearedMarkerName = "current.cleared";

        private readonly string directory;
        private readonly IClock clock;
        private readonly ILog log;
        private readonly long maxBytes;
        private readonly Action<string> deleteFile;
        private readonly Action<string> emptyFile;
        private readonly object gate = new object();
        private readonly List<string> pending = new List<string>();
        private long pendingBytes;

        /* Batches the queue is done with whose file is still on disk. */
        private readonly HashSet<string> done = new HashSet<string>(StringComparer.Ordinal);

        /* Loaded from the folder on first use. */
        private List<SealedFile> sealedFiles;
        private int currentLines;
        private long currentBytes;
        private bool currentEndsCleanly;

        /* current.ndjson holds cleared events (ClearedMarkerName): nothing is written to it or sealed before it is emptied. */
        private bool currentCleared;

        /// <param name="directory">the queue folder. Created on the first write</param>
        /// <param name="clock">names sealed files and judges their age</param>
        /// <param name="log">told about dropped files and torn lines</param>
        /// <param name="maxBytes">the size cap. <see cref="DefaultMaxBytes"/> outside tests</param>
        public EventQueue(string directory, IClock clock, ILog log, long maxBytes = DefaultMaxBytes)
            : this(directory, clock, log, maxBytes, File.Delete)
        {
        }

        /*
         * Tests pass a deleteFile and an emptyFile that fail for chosen files, as a file another process holds open.
         * Null emptyFile truncates the file.
         */
        internal EventQueue(string directory, IClock clock, ILog log, long maxBytes, Action<string> deleteFile,
            Action<string> emptyFile = null)
        {
            this.directory = directory;
            this.clock = clock;
            this.log = log;
            this.maxBytes = maxBytes;
            this.deleteFile = deleteFile;
            this.emptyFile = emptyFile ?? (path => File.WriteAllText(path, ""));
        }

        /// <summary>
        /// True for the events the size cap never drops (<c>session_start</c>, <c>session_end</c>,
        /// <c>crash</c>, a player's <c>feedback</c>): retention, session length and crashes are built from them, a
        /// message is what the player chose to send, and they are a few small lines a session.
        /// </summary>
        public static bool IsEssential(string name)
        {
            return name == "session_start" || name == "session_end" || name == HintDotClient.CrashEvent
                   || name == FeedbackRules.EventName;
        }

        /// <summary>
        /// Queues one event line. When the folder would grow past the size cap, the oldest sealed
        /// batches lose their other events first, keeping the essential ones (<see cref="IsEssential"/>).
        /// An essential event never makes room. Either is always queued: past the cap when only essential
        /// events and the batch being filled are left.
        /// </summary>
        /// <param name="json">one JSON object without line breaks (<see cref="HintDotEvent.ToJson"/>)</param>
        /// <param name="essential">the event is essential (<see cref="IsEssential"/> of its name)</param>
        public void Append(string json, bool essential)
        {
            lock (gate)
            {
                Load();
                long size = Encoding.UTF8.GetByteCount(json) + 1;
                if (!essential)
                {
                    MakeRoom(size);
                }

                pending.Add(json);
                pendingBytes += size;
                if (currentLines + pending.Count >= MaxEventsPerFile)
                {
                    SealLocked();
                }
            }
        }

        /// <summary>
        /// Writes the buffered lines to <c>current.ndjson</c>. On an I/O error they stay buffered for
        /// the next call. Called by a background writer, and before a quit.
        /// </summary>
        public void Persist()
        {
            lock (gate)
            {
                PersistLocked();
            }
        }

        /// <summary>Closes <c>current.ndjson</c> as a batch of its own, if it holds any event.</summary>
        public void Seal()
        {
            lock (gate)
            {
                SealLocked();
            }
        }

        /// <summary>
        /// The oldest sealed batch, or <c>null</c> when none waits. Files past <see cref="MaxAge"/> and
        /// files with no readable line are deleted on the way. Torn lines are left out of
        /// <see cref="QueuedFile.Lines"/>. Also <c>null</c>, keeping the file, when the oldest one cannot
        /// be read: the next attempt tries it again. Files the queue is done with but could not delete
        /// are deleted on the way when they can be.
        /// </summary>
        public QueuedFile Oldest()
        {
            return Oldest(null);
        }

        /// <summary>
        /// As <see cref="Oldest()"/>, passing over the batch named <paramref name="except"/>: the one a request has on
        /// the wire. <c>null</c> passes over none.
        /// </summary>
        public QueuedFile Oldest(string except)
        {
            return Next(except, false);
        }

        /// <summary>
        /// As <see cref="Oldest(string)"/>, the newest sealed batch: the one sealed last, which a quit sends first as it
        /// holds the session's end.
        /// </summary>
        public QueuedFile Newest(string except)
        {
            return Next(except, true);
        }

        /* The oldest or the newest live batch but `except`, deleting on the way what is too old or empty. */
        private QueuedFile Next(string except, bool newest)
        {
            lock (gate)
            {
                Load();
                SweepLocked();
                Predicate<SealedFile> live = f => IsLive(f.Name) && f.Name != except;
                SealedFile file;
                while ((file = newest ? sealedFiles.FindLast(live) : sealedFiles.Find(live)) != null)
                {
                    if (TooOld(file.Name))
                    {
                        log.Warn("Dropped queued events older than " + MaxAge.Days + " days (" + file.Name + ").");
                        RetireLocked(file.Name);
                        continue;
                    }

                    List<string> lines = ReadLines(file.Name);
                    if (lines == null)
                    {
                        return null;
                    }

                    if (lines.Count == 0)
                    {
                        RetireLocked(file.Name);
                        continue;
                    }

                    return new QueuedFile(file.Name, lines);
                }

                return null;
            }
        }

        /// <summary>
        /// Deletes a sent or rejected batch. A batch already gone is ignored. A batch that cannot be
        /// deleted is never returned again, also after a restart unless its marker cannot be written
        /// either. Its deletion is retried by <see cref="Oldest()"/>.
        /// </summary>
        public void Delete(QueuedFile file)
        {
            lock (gate)
            {
                Load();
                RetireLocked(file.Name);
            }
        }

        /// <summary>
        /// Replaces a batch the server found too large with its two halves, in the same place of the
        /// order.
        /// </summary>
        /// <returns>
        /// <see cref="SplitOutcome.SingleEvent"/>, leaving the file as it is, when it holds a single event.
        /// <see cref="SplitOutcome.Failed"/>, leaving the file as it is and no half to be sent beside it,
        /// when a half could not be written or the file could not be deleted
        /// </returns>
        public SplitOutcome Split(QueuedFile file)
        {
            lock (gate)
            {
                Load();
                if (file.Lines.Count < 2)
                {
                    return SplitOutcome.SingleEvent;
                }

                if (!DeleteCopiesLocked(file.Name))
                {
                    return SplitOutcome.Failed;
                }

                string stem = Path.GetFileNameWithoutExtension(file.Name);
                int half = file.Lines.Count / 2;
                var first = new List<string>();
                var second = new List<string>();
                for (int i = 0; i < file.Lines.Count; i++)
                {
                    (i < half ? first : second).Add(file.Lines[i]);
                }

                /* Both halves are written before the original goes: a crash in between resends, never loses. */
                string firstName = stem + "-a" + Extension;
                string secondName = stem + "-b" + Extension;
                if (!TryAddSealed(firstName, first))
                {
                    return SplitOutcome.Failed;
                }

                if (!TryAddSealed(secondName, second))
                {
                    /* The original stays the one copy: a first half beside it would be sent twice. */
                    DeleteLocked(firstName);
                    return SplitOutcome.Failed;
                }

                if (!DeleteLocked(file.Name))
                {
                    /* The original stays the one copy. A half left on disk is not sent while the original is there. */
                    DeleteLocked(firstName);
                    DeleteLocked(secondName);
                    return SplitOutcome.Failed;
                }

                return SplitOutcome.Split;
            }
        }

        /// <summary>
        /// Deletes every queued event, buffered or on disk: the player said no. A file that cannot be
        /// deleted is never sent: a batch is marked done, the batch being filled is emptied. A batch being filled
        /// that can be neither deleted nor emptied is kept out of sending, also after a restart, and the events
        /// queued after it wait in memory until it can be emptied.
        /// </summary>
        public void Clear()
        {
            lock (gate)
            {
                pending.Clear();
                pendingBytes = 0;
                Load();
                currentLines = 0;
                currentBytes = 0;
                currentEndsCleanly = true;
                if (!Directory.Exists(directory))
                {
                    currentCleared = false;
                    return;
                }

                string current = Path.Combine(directory, CurrentName);
                if (File.Exists(current) && !TryDelete(current) && !TryEmpty(current))
                {
                    KeepCurrentOutLocked();
                }
                else
                {
                    ForgetClearedLocked();
                }

                foreach (SealedFile file in sealedFiles.ToArray())
                {
                    RetireLocked(file.Name);
                }
            }
        }

        /// <summary>
        /// Deletes every queued event as <see cref="Clear"/> does, then queues again, in their order, the lines
        /// <paramref name="keep"/> accepts: first those of <paramref name="older"/>, then the queue's own. A batch that
        /// cannot be read loses its lines with it.
        /// </summary>
        /// <param name="keep">says which lines stay. Called under the queue's lock: it must not use the queue</param>
        /// <param name="older">lines already taken out of the queue, older than all it holds (a refused batch), or
        /// <c>null</c></param>
        public void ClearKeeping(Predicate<string> keep, IEnumerable<string> older)
        {
            lock (gate)
            {
                Load();
                var kept = new List<string>();
                if (older != null)
                {
                    kept.AddRange(older.Where(line => keep(line)));
                }

                foreach (SealedFile file in sealedFiles)
                {
                    if (IsLive(file.Name))
                    {
                        kept.AddRange((ReadLines(file.Name) ?? new List<string>()).Where(line => keep(line)));
                    }
                }

                if (!currentCleared && currentLines > 0)
                {
                    kept.AddRange((ReadLines(CurrentName) ?? new List<string>()).Where(line => keep(line)));
                }

                kept.AddRange(pending.Where(line => keep(line)));
                Clear();
                foreach (string line in kept)
                {
                    Append(line, true);
                }
            }
        }

        /// <summary>True when a sealed batch waits to be sent. Does not read the files.</summary>
        public bool HasSealed()
        {
            lock (gate)
            {
                Load();
                return sealedFiles.Exists(file => IsLive(file.Name));
            }
        }

        /// <summary>
        /// The number of events queued to be sent, buffered ones included. Reads the folder.
        /// </summary>
        public int Count()
        {
            lock (gate)
            {
                Load();
                int count = currentLines + pending.Count;
                foreach (SealedFile file in sealedFiles)
                {
                    if (IsLive(file.Name))
                    {
                        count += ReadLines(file.Name)?.Count ?? 0;
                    }
                }

                return count;
            }
        }

        /*
         * Writes the buffered lines, sealing the batch being filled each time it holds a server batch: lines that
         * waited in memory past one (the file could not be written) would make a batch the server refuses.
         */
        private void PersistLocked()
        {
            while (pending.Count > 0)
            {
                if (!CurrentIsClean())
                {
                    return;
                }

                if (currentLines >= MaxEventsPerFile)
                {
                    if (!MoveCurrentLocked())
                    {
                        return;
                    }

                    continue;
                }

                int take = Math.Min(pending.Count, MaxEventsPerFile - currentLines);
                var text = new StringBuilder();
                long bytes = 0;
                if (!currentEndsCleanly)
                {
                    /* The last line was torn by a crash: start a fresh line so the next event is not glued to it. */
                    text.Append('\n');
                }

                for (int i = 0; i < take; i++)
                {
                    text.Append(pending[i]).Append('\n');
                    bytes += Encoding.UTF8.GetByteCount(pending[i]) + 1;
                }

                try
                {
                    Directory.CreateDirectory(directory);
                    File.AppendAllText(Path.Combine(directory, CurrentName), text.ToString(), new UTF8Encoding(false));
                }
                catch (IOException e)
                {
                    log.Warn("Could not write queued events, keeping them in memory: " + e.Message);
                    return;
                }
                catch (UnauthorizedAccessException e)
                {
                    log.Warn("Could not write queued events, keeping them in memory: " + e.Message);
                    return;
                }

                currentEndsCleanly = true;
                currentLines += take;
                currentBytes += bytes;
                pending.RemoveRange(0, take);
                pendingBytes -= bytes;
            }
        }

        private void SealLocked()
        {
            Load();
            PersistLocked();
            MoveCurrentLocked();
        }

        /* Seals current.ndjson under a new batch name: false when it holds events and could not be renamed. */
        private bool MoveCurrentLocked()
        {
            if (currentLines == 0)
            {
                return true;
            }

            string name = UuidV7.New(SealTime()) + Extension;
            try
            {
                File.Move(Path.Combine(directory, CurrentName), Path.Combine(directory, name));
            }
            catch (IOException e)
            {
                log.Warn("Could not close a batch of queued events: " + e.Message);
                return false;
            }
            catch (UnauthorizedAccessException e)
            {
                log.Warn("Could not close a batch of queued events: " + e.Message);
                return false;
            }

            InsertSealed(new SealedFile(name, currentBytes));
            currentLines = 0;
            currentBytes = 0;
            return true;
        }

        /*
         * The time a new batch is named by: a millisecond after the newest waiting batch at the earliest. Two UUIDs of
         * one millisecond sort at random, and a burst of events can seal many batches in one, so the folder would
         * no longer sort by age: the size cap would drop a random batch and the sending would mix the order.
         */
        private DateTime SealTime()
        {
            DateTime now = clock.UtcNow;
            DateTime? newest = sealedFiles.Count > 0 ? UuidV7.TimeOf(sealedFiles[sealedFiles.Count - 1].Name) : null;
            /* Names hold whole milliseconds: a later tick of the newest one's millisecond is still that millisecond. */
            return newest.HasValue && now < newest.Value.AddMilliseconds(1) ? newest.Value.AddMilliseconds(1) : now;
        }

        /*
         * Drops the other events of the oldest batches until `size` more bytes fit. A batch keeps its essential
         * lines under its name plus KeptSuffix, so it sorts where it was and is not read again. Stops when only
         * kept batches are left: the next sealed batch of other events makes room again. Stops too, leaving the
         * batch whole, when it cannot be read, its kept lines cannot be written or it cannot be deleted: the
         * queue goes past the cap rather than lose a session start it has not read, and the next event tries
         * again. Only the batches to be sent count against the cap.
         */
        private void MakeRoom(long size)
        {
            while (TotalBytes() + size > maxBytes)
            {
                SealedFile oldest = sealedFiles.Find(file =>
                    IsLive(file.Name) && !file.Name.EndsWith(KeptSuffix + Extension, StringComparison.Ordinal));
                if (oldest == null)
                {
                    return;
                }

                List<string> lines = ReadLines(oldest.Name);
                if (lines == null)
                {
                    return;
                }

                List<string> kept = lines.FindAll(IsEssentialLine);
                if (kept.Count == 0)
                {
                    log.Warn("The event queue is full (" + maxBytes / 1024 + " KB): dropped its oldest batch " + oldest.Name + ".");
                    RetireLocked(oldest.Name);
                    continue;
                }

                if (!DeleteCopiesLocked(oldest.Name))
                {
                    return;
                }

                /* The kept lines are written before the batch goes: a crash in between leaves the batch the one copy. */
                string keptName = Path.GetFileNameWithoutExtension(oldest.Name) + KeptSuffix + Extension;
                if (!TryAddSealed(keptName, kept))
                {
                    return;
                }

                if (!DeleteLocked(oldest.Name))
                {
                    /* The batch stays the one copy. A kept copy left on disk is not sent while the batch is there. */
                    DeleteLocked(keptName);
                    return;
                }

                if (kept.Count < lines.Count)
                {
                    log.Warn("The event queue is full (" + maxBytes / 1024 + " KB): dropped " + (lines.Count - kept.Count) +
                             " event(s) of its oldest batch " + oldest.Name + ", kept its session starts and ends.");
                }
            }
        }

        private static bool IsEssentialLine(string line)
        {
            Dictionary<string, object> e = JsonReader.TryParseObject(line);
            return e != null && e.TryGetValue("name", out object name) && IsEssential(name as string);
        }

        private long TotalBytes()
        {
            long total = currentBytes + pendingBytes;
            foreach (SealedFile file in sealedFiles)
            {
                if (IsLive(file.Name))
                {
                    total += file.Bytes;
                }
            }

            return total;
        }

        private bool TooOld(string name)
        {
            DateTime? made = UuidV7.TimeOf(name);
            return made.HasValue && clock.UtcNow - made.Value > MaxAge;
        }

        /* The batch's readable lines. Null when the file cannot be read, which is not an empty batch. */
        private List<string> ReadLines(string name)
        {
            var lines = new List<string>();
            string[] raw;
            try
            {
                raw = File.ReadAllLines(Path.Combine(directory, name), Encoding.UTF8);
            }
            catch (FileNotFoundException)
            {
                return lines;
            }
            catch (IOException e)
            {
                log.Warn("Could not read queued batch " + name + ", keeping it: " + e.Message);
                return null;
            }
            catch (UnauthorizedAccessException e)
            {
                log.Warn("Could not read queued batch " + name + ", keeping it: " + e.Message);
                return null;
            }

            int torn = 0;
            foreach (string line in raw)
            {
                if (line.Length == 0)
                {
                    continue;
                }

                if (JsonReader.TryParseObject(line) == null)
                {
                    torn++;
                    continue;
                }

                lines.Add(line);
            }

            if (torn > 0)
            {
                log.Warn("Skipped " + torn + " unreadable line(s) in queued batch " + name + ".");
            }

            return lines;
        }

        /* Writes a batch of its own. False, leaving no file of that name, when it cannot be written. */
        private bool TryAddSealed(string name, List<string> lines)
        {
            string text = string.Join("\n", lines) + "\n";
            string path = Path.Combine(directory, name);
            try
            {
                File.WriteAllText(path, text, new UTF8Encoding(false));
            }
            catch (IOException e)
            {
                return AddFailed(path, e);
            }
            catch (UnauthorizedAccessException e)
            {
                return AddFailed(path, e);
            }

            InsertSealed(new SealedFile(name, Encoding.UTF8.GetByteCount(text)));
            return true;
        }

        private bool AddFailed(string path, Exception e)
        {
            log.Warn("Could not write queued batch " + Path.GetFileName(path) + ", keeping the original: " + e.Message);
            if (File.Exists(path))
            {
                TryDelete(path);
            }

            return false;
        }

        private void InsertSealed(SealedFile file)
        {
            sealedFiles.RemoveAll(f => f.Name == file.Name);
            int at = 0;
            while (at < sealedFiles.Count && string.CompareOrdinal(sealedFiles[at].Name, file.Name) < 0)
            {
                at++;
            }

            sealedFiles.Insert(at, file);
        }

        /* True when the batch is to be sent: the queue is not done with it and it is no copy of a batch on disk. */
        private bool IsLive(string name)
        {
            return !done.Contains(name) && !HasOriginal(name);
        }

        /*
         * True for a kept copy or a split half whose original (or the original's original) is still indexed.
         * Only a failed deletion, or a crash between writing the copy and deleting the original, leaves both.
         */
        private bool HasOriginal(string name)
        {
            for (string parent = ParentOf(name); parent != null; parent = ParentOf(parent))
            {
                if (IsIndexed(parent))
                {
                    return true;
                }
            }

            return false;
        }

        /* The batch a kept copy or a split half was made from, or null for a sealed batch. */
        private static string ParentOf(string name)
        {
            string stem = Path.GetFileNameWithoutExtension(name);
            if (stem.Length < 3 || stem[stem.Length - 2] != '-')
            {
                return null;
            }

            char suffix = stem[stem.Length - 1];
            return suffix == 'a' || suffix == 'b' || suffix == KeptSuffix[1]
                ? stem.Substring(0, stem.Length - 2) + Extension
                : null;
        }

        private static bool IsCopyOf(string name, string original)
        {
            for (string parent = ParentOf(name); parent != null; parent = ParentOf(parent))
            {
                if (parent == original)
                {
                    return true;
                }
            }

            return false;
        }

        private bool IsIndexed(string name)
        {
            return sealedFiles.Exists(file => file.Name == name);
        }

        /*
         * Deletes the copies made from a batch that were left on disk, so that new copies can take their names and
         * none comes alive when the batch goes. False when one cannot be deleted.
         */
        private bool DeleteCopiesLocked(string name)
        {
            List<SealedFile> copies = sealedFiles.FindAll(file => IsCopyOf(file.Name, name));
            /* The deepest copies first: a copy of a copy never outlives the copy it was made from. */
            copies.Sort((a, b) => b.Name.Length.CompareTo(a.Name.Length));
            foreach (SealedFile copy in copies)
            {
                if (!DeleteLocked(copy.Name))
                {
                    return false;
                }
            }

            return true;
        }

        /*
         * Done with a batch: sent, dropped or cleared. Deletes it with the copies left beside it, or, when that
         * fails, keeps it out of sending under a marker that a restart reads, and SweepLocked tries again.
         */
        private void RetireLocked(string name)
        {
            if (DeleteCopiesLocked(name) && DeleteLocked(name))
            {
                return;
            }

            if (done.Add(name))
            {
                WriteDoneMarker(name);
            }
        }

        /* Deletes the files the queue is done with, and the copies whose original is still there. */
        private void SweepLocked()
        {
            foreach (SealedFile file in sealedFiles.ToArray())
            {
                if (IsIndexed(file.Name) && (done.Contains(file.Name) || HasOriginal(file.Name)))
                {
                    if (DeleteCopiesLocked(file.Name))
                    {
                        DeleteLocked(file.Name);
                    }
                }
            }
        }

        /* Deletes a batch and its marker. False, keeping it indexed, when the batch file cannot be deleted. */
        private bool DeleteLocked(string name)
        {
            if (!TryDelete(Path.Combine(directory, name)))
            {
                return false;
            }

            sealedFiles.RemoveAll(file => file.Name == name);
            if (done.Remove(name))
            {
                TryDelete(DoneMarkerPath(name));
            }

            return true;
        }

        private string DoneMarkerPath(string name)
        {
            return Path.Combine(directory, Path.GetFileNameWithoutExtension(name) + DoneExtension);
        }

        private void WriteDoneMarker(string name)
        {
            try
            {
                File.WriteAllText(DoneMarkerPath(name), "");
            }
            catch (IOException e)
            {
                log.Warn("Could not mark queued batch " + name + " done, it will be sent again after a restart: " + e.Message);
            }
            catch (UnauthorizedAccessException e)
            {
                log.Warn("Could not mark queued batch " + name + " done, it will be sent again after a restart: " + e.Message);
            }
        }

        /* Empties a file. False when it could not be. A folder already gone counts as emptied: nothing is left in it. */
        private bool TryEmpty(string path)
        {
            try
            {
                emptyFile(path);
                return true;
            }
            catch (DirectoryNotFoundException)
            {
                return true;
            }
            catch (IOException)
            {
                return false;
            }
            catch (UnauthorizedAccessException)
            {
                return false;
            }
        }

        private string ClearedMarkerPath => Path.Combine(directory, ClearedMarkerName);

        /*
         * current.ndjson holds events Clear could neither delete nor empty: they are never sealed or sent, new events
         * wait in memory until it is emptied, and a marker keeps this after a restart.
         */
        private void KeepCurrentOutLocked()
        {
            currentCleared = true;
            currentLines = 0;
            currentBytes = 0;
            currentEndsCleanly = true;
            log.Warn("Could not delete or empty " + CurrentName + ": its events are never sent, and new events wait in "
                     + "memory until it can be emptied.");
            try
            {
                File.WriteAllText(ClearedMarkerPath, "");
            }
            catch (IOException e)
            {
                ClearedMarkerNotWritten(e);
            }
            catch (UnauthorizedAccessException e)
            {
                ClearedMarkerNotWritten(e);
            }
        }

        private void ClearedMarkerNotWritten(Exception e)
        {
            log.Warn("Could not mark " + CurrentName + " cleared, its events may be sent after a restart: " + e.Message);
        }

        /*
         * current.ndjson holds no cleared events: the marker goes. False, keeping the file out, while the marker cannot
         * be deleted: the next launch would take new events written to the file for cleared ones.
         */
        private bool ForgetClearedLocked()
        {
            currentCleared = File.Exists(ClearedMarkerPath) && !TryDelete(ClearedMarkerPath);
            return !currentCleared;
        }

        /* True when current.ndjson holds no cleared events, emptying it now if it did and can. Under the lock. */
        private bool CurrentIsClean()
        {
            if (!currentCleared)
            {
                return true;
            }

            if (!TryEmpty(Path.Combine(directory, CurrentName)))
            {
                return false;
            }

            currentLines = 0;
            currentBytes = 0;
            currentEndsCleanly = true;
            return ForgetClearedLocked();
        }

        /* False when the file is still there. A file already gone counts as deleted. */
        private bool TryDelete(string path)
        {
            try
            {
                deleteFile(path);
                return true;
            }
            catch (DirectoryNotFoundException)
            {
                return true;
            }
            catch (IOException e)
            {
                log.Warn("Could not delete " + path + ": " + e.Message);
                return false;
            }
            catch (UnauthorizedAccessException e)
            {
                log.Warn("Could not delete " + path + ": " + e.Message);
                return false;
            }
        }

        private void Load()
        {
            if (sealedFiles != null)
            {
                return;
            }

            sealedFiles = new List<SealedFile>();
            currentEndsCleanly = true;
            if (!Directory.Exists(directory))
            {
                return;
            }

            /* What a "no" could not remove stays out until it can be: the marker outlives the run that wrote it. */
            currentCleared = File.Exists(ClearedMarkerPath);
            foreach (string path in Directory.GetFiles(directory, "*" + Extension))
            {
                string name = Path.GetFileName(path);
                long bytes = new FileInfo(path).Length;
                if (name == CurrentName)
                {
                    if (!currentCleared)
                    {
                        LoadCurrent(path, bytes);
                    }
                }
                else
                {
                    sealedFiles.Add(new SealedFile(name, bytes));
                }
            }

            sealedFiles.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
            foreach (string marker in Directory.GetFiles(directory, "*" + DoneExtension))
            {
                string name = Path.GetFileNameWithoutExtension(marker) + Extension;
                if (IsIndexed(name))
                {
                    done.Add(name);
                }
                else
                {
                    TryDelete(marker);
                }
            }

            if (currentCleared)
            {
                string current = Path.Combine(directory, CurrentName);
                if (!File.Exists(current) || TryDelete(current) || TryEmpty(current))
                {
                    ForgetClearedLocked();
                }
            }

            SweepLocked();
        }

        private void LoadCurrent(string path, long bytes)
        {
            currentBytes = bytes;
            byte[] content = File.ReadAllBytes(path);
            currentEndsCleanly = content.Length == 0 || content[content.Length - 1] == (byte)'\n';
            int lines = 0;
            foreach (byte b in content)
            {
                if (b == (byte)'\n')
                {
                    lines++;
                }
            }

            /* A torn last line counts too: it takes a slot of the batch, and the read skips it. */
            currentLines = currentEndsCleanly ? lines : lines + 1;
        }

        private sealed class SealedFile
        {
            internal readonly string Name;
            internal readonly long Bytes;

            internal SealedFile(string name, long bytes)
            {
                Name = name;
                Bytes = bytes;
            }
        }
    }

    /// <summary>What <see cref="EventQueue.Split"/> did with a batch.</summary>
    public enum SplitOutcome
    {
        /// <summary>The batch was replaced with its two halves.</summary>
        Split,

        /// <summary>The batch holds one event and cannot be split. It was left as it is.</summary>
        SingleEvent,

        /// <summary>A half could not be written. The batch was left as it is, with no half beside it.</summary>
        Failed,
    }

    /// <summary>A sealed batch read for sending.</summary>
    public sealed class QueuedFile
    {
        /// <summary>The file name inside the queue folder. <c>null</c> for an event the dispatcher holds in memory.</summary>
        public readonly string Name;

        /// <summary>The readable event lines, in the order they were queued. Never empty.</summary>
        public readonly IReadOnlyList<string> Lines;

        /// <summary>Wraps a batch read from <paramref name="name"/>.</summary>
        public QueuedFile(string name, IReadOnlyList<string> lines)
        {
            Name = name;
            Lines = lines;
        }
    }
}

using System;
using System.Collections.Generic;
using System.IO;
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
    /// on read. The folder is capped by <see cref="MaxAge"/> and by a size, the oldest files dropped
    /// first. Nothing is written to disk before the first event, so an empty queue leaves no folder.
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

        private readonly string directory;
        private readonly IClock clock;
        private readonly ILog log;
        private readonly long maxBytes;
        private readonly object gate = new object();
        private readonly List<string> pending = new List<string>();
        private long pendingBytes;

        /* Loaded from the folder on first use. */
        private List<SealedFile> sealedFiles;
        private int currentLines;
        private long currentBytes;
        private bool currentEndsCleanly;

        /// <param name="directory">the queue folder. Created on the first write</param>
        /// <param name="clock">names sealed files and judges their age</param>
        /// <param name="log">told about dropped files and torn lines</param>
        /// <param name="maxBytes">the size cap. <see cref="DefaultMaxBytes"/> outside tests</param>
        public EventQueue(string directory, IClock clock, ILog log, long maxBytes = DefaultMaxBytes)
        {
            this.directory = directory;
            this.clock = clock;
            this.log = log;
            this.maxBytes = maxBytes;
        }

        /// <summary>
        /// Queues one event line. When the folder would grow past the size cap, the oldest sealed
        /// files are dropped first, unless <paramref name="essential"/>: <c>session_start</c> and
        /// <c>session_end</c>, which retention and session length are built from, never cause a drop.
        /// </summary>
        /// <param name="json">one JSON object without line breaks (<see cref="HintDotEvent.ToJson"/>)</param>
        /// <param name="essential">true for session events</param>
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
        /// <see cref="QueuedFile.Lines"/>.
        /// </summary>
        public QueuedFile Oldest()
        {
            lock (gate)
            {
                Load();
                while (sealedFiles.Count > 0)
                {
                    SealedFile file = sealedFiles[0];
                    if (TooOld(file.Name))
                    {
                        log.Warn("Dropped queued events older than " + MaxAge.Days + " days (" + file.Name + ").");
                        DeleteLocked(file.Name);
                        continue;
                    }

                    List<string> lines = ReadLines(file.Name);
                    if (lines.Count == 0)
                    {
                        DeleteLocked(file.Name);
                        continue;
                    }

                    return new QueuedFile(file.Name, lines);
                }

                return null;
            }
        }

        /// <summary>Deletes a sent or rejected batch. A batch already gone is ignored.</summary>
        public void Delete(QueuedFile file)
        {
            lock (gate)
            {
                Load();
                DeleteLocked(file.Name);
            }
        }

        /// <summary>
        /// Replaces a batch the server found too large with its two halves, in the same place of the
        /// order.
        /// </summary>
        /// <returns><c>false</c>, leaving the file as it is, when it holds a single event</returns>
        public bool Split(QueuedFile file)
        {
            lock (gate)
            {
                Load();
                if (file.Lines.Count < 2)
                {
                    return false;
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
                AddSealed(stem + "-a" + Extension, first);
                AddSealed(stem + "-b" + Extension, second);
                DeleteLocked(file.Name);
                return true;
            }
        }

        /// <summary>Deletes every queued event, buffered or on disk: the player said no.</summary>
        public void Clear()
        {
            lock (gate)
            {
                pending.Clear();
                pendingBytes = 0;
                if (Directory.Exists(directory))
                {
                    foreach (string path in Directory.GetFiles(directory, "*" + Extension))
                    {
                        TryDelete(path);
                    }
                }

                sealedFiles = new List<SealedFile>();
                currentLines = 0;
                currentBytes = 0;
                currentEndsCleanly = true;
            }
        }

        /// <summary>True when a sealed batch waits. Does not read the files.</summary>
        public bool HasSealed()
        {
            lock (gate)
            {
                Load();
                return sealedFiles.Count > 0;
            }
        }

        /// <summary>The number of events queued, buffered ones included. Reads the folder.</summary>
        public int Count()
        {
            lock (gate)
            {
                Load();
                int count = currentLines + pending.Count;
                foreach (SealedFile file in sealedFiles)
                {
                    count += ReadLines(file.Name).Count;
                }

                return count;
            }
        }

        private void PersistLocked()
        {
            if (pending.Count == 0)
            {
                return;
            }

            var text = new StringBuilder();
            if (!currentEndsCleanly)
            {
                /* The last line was torn by a crash: start a fresh line so the next event is not glued to it. */
                text.Append('\n');
            }

            foreach (string line in pending)
            {
                text.Append(line).Append('\n');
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
            currentLines += pending.Count;
            currentBytes += pendingBytes;
            pending.Clear();
            pendingBytes = 0;
        }

        private void SealLocked()
        {
            Load();
            PersistLocked();
            if (currentLines == 0)
            {
                return;
            }

            string name = UuidV7.New(clock.UtcNow) + Extension;
            try
            {
                File.Move(Path.Combine(directory, CurrentName), Path.Combine(directory, name));
            }
            catch (IOException e)
            {
                log.Warn("Could not close a batch of queued events: " + e.Message);
                return;
            }

            InsertSealed(new SealedFile(name, currentBytes));
            currentLines = 0;
            currentBytes = 0;
        }

        private void MakeRoom(long size)
        {
            while (sealedFiles.Count > 0 && TotalBytes() + size > maxBytes)
            {
                string oldest = sealedFiles[0].Name;
                log.Warn("The event queue is full (" + maxBytes / 1024 + " KB): dropped its oldest batch " + oldest + ".");
                DeleteLocked(oldest);
            }
        }

        private long TotalBytes()
        {
            long total = currentBytes + pendingBytes;
            foreach (SealedFile file in sealedFiles)
            {
                total += file.Bytes;
            }

            return total;
        }

        private bool TooOld(string name)
        {
            DateTime? made = UuidV7.TimeOf(name);
            return made.HasValue && clock.UtcNow - made.Value > MaxAge;
        }

        private List<string> ReadLines(string name)
        {
            var lines = new List<string>();
            string[] raw;
            try
            {
                raw = File.ReadAllLines(Path.Combine(directory, name), Encoding.UTF8);
            }
            catch (IOException)
            {
                return lines;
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

        private void AddSealed(string name, List<string> lines)
        {
            string text = string.Join("\n", lines) + "\n";
            File.WriteAllText(Path.Combine(directory, name), text, new UTF8Encoding(false));
            InsertSealed(new SealedFile(name, Encoding.UTF8.GetByteCount(text)));
        }

        private void InsertSealed(SealedFile file)
        {
            int at = 0;
            while (at < sealedFiles.Count && string.CompareOrdinal(sealedFiles[at].Name, file.Name) < 0)
            {
                at++;
            }

            sealedFiles.Insert(at, file);
        }

        private void DeleteLocked(string name)
        {
            TryDelete(Path.Combine(directory, name));
            sealedFiles.RemoveAll(file => file.Name == name);
        }

        private void TryDelete(string path)
        {
            try
            {
                File.Delete(path);
            }
            catch (IOException e)
            {
                log.Warn("Could not delete " + path + ": " + e.Message);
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

            foreach (string path in Directory.GetFiles(directory, "*" + Extension))
            {
                string name = Path.GetFileName(path);
                long bytes = new FileInfo(path).Length;
                if (name == CurrentName)
                {
                    LoadCurrent(path, bytes);
                }
                else
                {
                    sealedFiles.Add(new SealedFile(name, bytes));
                }
            }

            sealedFiles.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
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

    /// <summary>A sealed batch read for sending.</summary>
    public sealed class QueuedFile
    {
        /// <summary>The file name inside the queue folder.</summary>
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

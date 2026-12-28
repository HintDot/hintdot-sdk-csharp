using System;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading;

namespace HintDotSdk.Core
{
    /*
     * One save the game handed over at a capture, copied and gzip-compressed off the calling thread. With consent the
     * copy and its gzip are files under the saves folder, without consent bytes in memory only (as the message). Kept
     * by the client until a send attaches it or a new capture replaces it, then by the uploads until it is sent.
     * Thread-safe: the worker completes it while the game thread reads its state.
     */
    internal sealed class SaveCapture
    {
        /* As the server's file_name column. */
        public const int MaxNameLength = 100;

        public enum Stage
        {
            Compressing,
            Ready,
            Failed,
        }

        private readonly object gate = new object();
        private Stage stage = Stage.Compressing;
        private bool released;
        private readonly CancellationTokenSource unwanted = new CancellationTokenSource();

        public SaveCapture(string id, string name)
        {
            Id = id;
            Name = name;
        }

        /* A UUIDv7, which names its files. */
        public string Id { get; }

        /* Known before the compression, null while the game still makes the save. */
        public string Name { get; set; }

        /* Cancelled when the capture is released before it is ready: nobody needs the save any more. */
        public CancellationToken Unwanted => unwanted.Token;

        /* Set by the worker before it completes the capture. */
        public DateTime SavedAtUtc { get; private set; }

        public Stage Current
        {
            get
            {
                lock (gate)
                {
                    return stage;
                }
            }
        }

        /* The gzip in memory, null for one on disk. Read once Ready. */
        public byte[] Gzip { get; private set; }

        /* The gzip's file, null for one in memory. Read once Ready; the uploads may move it. */
        public string GzipPath { get; set; }

        public long Size { get; private set; }

        /*
         * Copies and compresses the save. Never throws: a failure marks the capture Failed with a warning. Returns the
         * size after compression, or -1. A capture released meanwhile deletes its file and returns -1. A file is read
         * as a stream, so it is never held whole in memory before its compression. How large a save may be is the
         * server's to say. A file whose length or modification time changed while it was read is not kept. open replaces
         * OpenSource in tests.
         */
        public long Compress(HintDotSave save, string folder, bool onDisk, DateTime now, ILog log,
            Func<string, Stream> open = null)
        {
            lock (gate)
            {
                if (released)
                {
                    /* Given up while the game made it: nothing is written. */
                    stage = Stage.Failed;
                    return -1;
                }
            }

            Func<string, Stream> opener = open ?? OpenSource;
            string raw = null;
            string gz = null;
            try
            {
                (long Length, DateTime WrittenUtc) before = default;
                if (save.Path != null)
                {
                    before = Stamp(save.Path);
                    SavedAtUtc = save.SavedAtUtc ?? before.WrittenUtc;
                }
                else
                {
                    SavedAtUtc = save.SavedAtUtc ?? now;
                }

                byte[] memory = null;
                long size;
                if (onDisk)
                {
                    Directory.CreateDirectory(folder);
                    gz = Path.Combine(folder, "capture-" + Id + ".gz");
                    if (save.Path != null)
                    {
                        /* A copy first, the fast part: the game may write the file again while it compresses. */
                        raw = Path.Combine(folder, "capture-" + Id + ".raw");
                        using (Stream input = opener(save.Path))
                        using (FileStream copy = File.Create(raw))
                        {
                            input.CopyTo(copy);
                        }

                        RefuseChanged(save.Path, before);
                    }

                    using (Stream input = raw != null ? File.OpenRead(raw) : (Stream)new MemoryStream(save.Bytes, false))
                    using (FileStream output = File.Create(gz))
                    {
                        Compress(input, output);
                    }

                    if (raw != null)
                    {
                        File.Delete(raw);
                        raw = null;
                    }

                    size = new FileInfo(gz).Length;
                }
                else
                {
                    using (Stream input = save.Path != null ? opener(save.Path) : new MemoryStream(save.Bytes, false))
                    using (var output = new MemoryStream())
                    {
                        Compress(input, output);
                        if (save.Path != null)
                        {
                            RefuseChanged(save.Path, before);
                        }

                        memory = output.ToArray();
                    }

                    size = memory.Length;
                }

                lock (gate)
                {
                    if (released)
                    {
                        Delete(gz, log);
                        stage = Stage.Failed;
                        return -1;
                    }

                    Gzip = memory;
                    GzipPath = gz;
                    Size = size;
                    stage = Stage.Ready;
                    return size;
                }
            }
            catch (ChangedException)
            {
                log.Warn("The feedback save file changed while it was read: it is not sent.");
                return Abandon(raw, gz, log);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException
                                      || e is NotSupportedException || e is ArgumentException
                                      || e is OutOfMemoryException)
            {
                log.Warn("A feedback save file could not be read or compressed: it is not sent (" + e.Message + ").");
                return Abandon(raw, gz, log);
            }
        }

        /* Opens the game's file for reading without locking it: the game may write it meanwhile. */
        public static Stream OpenSource(string path)
        {
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 81920);
        }

        private static void Compress(Stream input, Stream output)
        {
            using (var zip = new GZipStream(output, CompressionLevel.Optimal, true))
            {
                input.CopyTo(zip);
            }
        }

        private static (long Length, DateTime WrittenUtc) Stamp(string path)
        {
            var info = new FileInfo(path);
            return (info.Length, info.LastWriteTimeUtc);
        }

        /* Throws ChangedException when the file's length or modification time is no longer what it was. */
        private static void RefuseChanged(string path, (long Length, DateTime WrittenUtc) before)
        {
            if (Stamp(path) != before)
            {
                throw new ChangedException();
            }
        }

        private long Abandon(string raw, string gz, ILog log)
        {
            Delete(raw, log);
            Delete(gz, log);
            return Fail();
        }

        /* The game wrote its file while it was read. */
        private sealed class ChangedException : Exception
        {
        }

        /* Nobody keeps it any more: its file goes now, or when its compression ends. A game still making it is told. */
        public void Release(ILog log)
        {
            bool ready;
            lock (gate)
            {
                released = true;
                ready = stage == Stage.Ready;
            }

            if (ready)
            {
                Delete(GzipPath, log);
                return;
            }

            try
            {
                unwanted.Cancel();
            }
            catch (AggregateException e)
            {
                /* What the game registered on the token threw. */
                log.Warn("The feedback save provider failed to stop: " + e.GetBaseException().Message);
            }
        }

        /*
         * The name the server takes: no folder, no control character, at most MaxNameLength characters and never
         * inside a surrogate pair. Null or empty gives "save".
         */
        public static string CleanName(string name, string path)
        {
            string chosen = !string.IsNullOrWhiteSpace(name) ? name : path != null ? Path.GetFileName(path) : null;
            if (string.IsNullOrWhiteSpace(chosen))
            {
                return "save";
            }

            var clean = new StringBuilder(chosen.Length);
            foreach (char c in chosen.Trim())
            {
                clean.Append(c < 0x20 || c == 0x7F || c == '/' || c == '\\' ? '_' : c);
            }

            string text = clean.ToString();
            if (text.Length <= MaxNameLength)
            {
                return text;
            }

            int end = char.IsHighSurrogate(text[MaxNameLength - 1]) ? MaxNameLength - 1 : MaxNameLength;
            return text.Substring(0, end);
        }

        /* There will be no save. Returns -1. */
        public long Fail()
        {
            lock (gate)
            {
                stage = Stage.Failed;
            }

            return -1;
        }

        private static void Delete(string path, ILog log)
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
                log.Warn("A feedback save file could not be deleted from disk: " + e.Message);
            }
        }
    }
}

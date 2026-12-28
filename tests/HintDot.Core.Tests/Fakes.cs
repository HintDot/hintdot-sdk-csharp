using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using HintDotSdk.Core;

namespace HintDotSdk.Core.Tests
{
    /* A clock the test moves by hand. */
    internal sealed class FakeClock : IClock
    {
        private DateTime now = new DateTime(2026, 11, 21, 12, 0, 0, DateTimeKind.Utc);

        /* Called at every read: a test looks at what is on disk in the middle of an SDK call. */
        public Action OnRead;

        public DateTime UtcNow
        {
            get
            {
                OnRead?.Invoke();
                return now;
            }
            set => now = value;
        }

        public void Advance(TimeSpan by)
        {
            UtcNow += by;
        }
    }

    /* Collects warnings and info lines. */
    internal sealed class ListLog : ILog
    {
        public readonly List<string> Warnings = new List<string>();
        public readonly List<string> Infos = new List<string>();

        public void Warn(string message)
        {
            lock (Warnings)
            {
                Warnings.Add(message);
            }
        }

        public void Info(string message)
        {
            lock (Infos)
            {
                Infos.Add(message);
            }
        }
    }

    /*
     * Records requests. Answers each with the next queued result at once, or holds it until
     * Answer() when Deferred.
     */
    internal sealed class FakeTransport : ITransport
    {
        public readonly List<(string Url, string Body)> Requests = new List<(string, string)>();
        public readonly Queue<HttpResult> Results = new Queue<HttpResult>();
        public bool Deferred;
        private Action<HttpResult> waiting;

        public void Post(string url, string json, Action<HttpResult> done)
        {
            Requests.Add((url, json));
            if (Deferred)
            {
                waiting = done;
                return;
            }

            done(Results.Count > 0 ? Results.Dequeue() : new HttpResult(202));
        }

        /* Whether a batch waits for Answer. */
        public bool Waiting => waiting != null;

        public void Answer(HttpResult result)
        {
            Action<HttpResult> done = waiting;
            waiting = null;
            done(result);
        }

        /* The events of request i, parsed. */
        public List<Dictionary<string, object>> Events(int i)
        {
            var body = (Dictionary<string, object>)JsonReader.Parse(Requests[i].Body);
            return ((List<object>)body["events"]).Cast<Dictionary<string, object>>().ToList();
        }

        public Dictionary<string, object> Body(int i)
        {
            return (Dictionary<string, object>)JsonReader.Parse(Requests[i].Body);
        }

        /* Screenshot uploads, answered at once with the next queued result, 201 by default. */
        public readonly List<(string Url, string ApiKey, byte[] Jpeg)> Uploads = new List<(string, string, byte[])>();
        public readonly Queue<HttpResult> UploadResults = new Queue<HttpResult>();

        /* Every file upload with its type, headers and whether it came from a file on disk. */
        public readonly List<(string Url, string ContentType, IDictionary<string, string> Headers, byte[] Body, bool FromDisk)>
            Files = new List<(string, string, IDictionary<string, string>, byte[], bool)>();

        public void PostFile(string url, string apiKey, string contentType, IDictionary<string, string> headers,
            byte[] body, string path, Action<HttpResult> done)
        {
            byte[] sent = body ?? File.ReadAllBytes(path);
            Uploads.Add((url, apiKey, sent));
            Files.Add((url, contentType, headers, sent, body == null));
            if (HoldFile != null && HoldFile(url))
            {
                heldFile = done;
                return;
            }

            HttpResult? scripted = FileAnswer?.Invoke(url);
            done(scripted ?? (UploadResults.Count > 0 ? UploadResults.Dequeue() : new HttpResult(201)));
        }

        /* When set, answers a file by its URL before UploadResults; null falls through to them. */
        public Func<string, HttpResult?> FileAnswer;

        /* When set, a file whose URL it accepts waits for AnswerHeldFile. */
        public Func<string, bool> HoldFile;
        private Action<HttpResult> heldFile;

        public void AnswerHeldFile(HttpResult result)
        {
            Action<HttpResult> done = heldFile;
            heldFile = null;
            done(result);
        }
    }

    /* A fresh folder under the system temp, deleted after the test. */
    internal sealed class TempDir : IDisposable
    {
        public readonly string Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "hintdot-core-tests",
            Guid.NewGuid().ToString("N"));

        public void Dispose()
        {
            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, true);
            }
        }
    }

    internal static class QueueFiles
    {
        /* Every queued event in order: sealed batches by name, then the batch being filled. */
        public static List<Dictionary<string, object>> Read(string queueDir)
        {
            var events = new List<Dictionary<string, object>>();
            if (!Directory.Exists(queueDir))
            {
                return events;
            }

            List<string> files = Directory.GetFiles(queueDir, "*.ndjson")
                .Where(f => System.IO.Path.GetFileName(f) != "current.ndjson")
                .OrderBy(f => System.IO.Path.GetFileName(f), StringComparer.Ordinal).ToList();
            string current = System.IO.Path.Combine(queueDir, "current.ndjson");
            if (File.Exists(current))
            {
                files.Add(current);
            }

            foreach (string file in files)
            {
                foreach (string line in File.ReadAllLines(file))
                {
                    Dictionary<string, object> parsed = JsonReader.TryParseObject(line);
                    if (parsed != null)
                    {
                        events.Add(parsed);
                    }
                }
            }

            return events;
        }

        public static string[] Sealed(string queueDir)
        {
            return Directory.Exists(queueDir)
                ? Directory.GetFiles(queueDir, "*.ndjson").Select(System.IO.Path.GetFileName)
                    .Where(n => n != "current.ndjson").OrderBy(n => n, StringComparer.Ordinal).ToArray()
                : new string[0];
        }
    }

    /* The client every client test uses: a game on Windows with a fixed device, writing and sending on the caller's thread. */
    internal static class TestClients
    {
        public static HintDotClient Create(TempDir temp, FakeClock clock, ListLog log, FakeTransport transport,
            HintDotMode mode, string version = "1.0.0", Func<bool> isOnline = null, string build = null,
            string crashFolder = null, bool watchHangs = false, bool verbose = false, bool collectFps = true,
            HintDotReportLevel level = HintDotReportLevel.Warnings, FakeTransport quitTransport = null,
            Func<string, EventQueue> makeQueue = null, Func<bool> isUnmetered = null, bool savesOnWifiOnly = true,
            bool collectMemory = true, bool collectStartup = true, int processId = 0,
            Func<IReadOnlyList<ProcessExit>> recentExits = null, int feedbackFilesOnDiskMb = 200)
        {
            return new HintDotClient(
                new HintDotConfig
                {
                    ApiKey = "key",
                    Endpoint = "http://localhost:8080/",
                    Mode = mode,
                    AppVersion = version,
                    Build = build ?? "build-" + version,
                    Platform = "windows",
                    Sdk = "unity/0.1.0",
                    Engine = "unity",
                    EngineVersion = "6000.6.8f1",
                    ReportLevel = level,
                    VerboseLog = verbose,
                    CollectFps = collectFps,
                    CollectMemory = collectMemory,
                    CollectStartup = collectStartup,
                    SaveFilesOnWifiOnly = savesOnWifiOnly,
                    MaxFeedbackFilesMb = feedbackFilesOnDiskMb,
                },
                new HintDotHost
                {
                    Clock = clock,
                    Transport = transport,
                    QuitTransport = quitTransport,
                    DataDirectory = temp.Path,
                    Log = log,
                    DeviceProps = () => new Dictionary<string, object> { ["cpu"] = "Ryzen", ["ram_mb"] = 32768 },
                    Random = new Random(1),
                    BackgroundWrites = false,
                    IsOnline = isOnline ?? (() => true),
                    IsUnmetered = isUnmetered ?? (() => true),
                    CrashFolder = crashFolder,
                    WatchHangs = watchHangs,
                    ProcessId = processId,
                    RecentExits = recentExits,
                },
                makeQueue);
        }
    }
}

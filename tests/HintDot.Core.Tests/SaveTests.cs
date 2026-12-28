using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using HintDotSdk.Core;
using NUnit.Framework;

namespace HintDotSdk.Core.Tests
{
    /* A feedback message's save file: captured from the game's provider, compressed, uploaded after its message. */
    public class SaveTests
    {
        private TempDir temp;
        private FakeClock clock;
        private ListLog log;
        private FakeTransport transport;
        private bool online;
        private bool unmetered;
        private bool wifiOnly;

        [SetUp]
        public void SetUp()
        {
            temp = new TempDir();
            clock = new FakeClock();
            log = new ListLog();
            transport = new FakeTransport { Deferred = true };
            online = true;
            unmetered = true;
            wifiOnly = true;
        }

        [TearDown]
        public void TearDown()
        {
            temp.Dispose();
        }

        private HintDotClient Client()
        {
            return TestClients.Create(temp, clock, log, transport, HintDotMode.Full, isOnline: () => online,
                isUnmetered: () => unmetered, savesOnWifiOnly: wifiOnly);
        }

        private HintDotClient Collecting()
        {
            HintDotClient client = Client();
            client.Start();
            client.SetConsent(true);
            client.Tick();
            transport.Answer(new HttpResult(202));
            return client;
        }

        /* Sends a message with the kept save and answers its batch: the save may go at the next tick. */
        private string SendAndStore(HintDotClient client, string text = "The boss froze", bool attachSave = true)
        {
            client.SendFeedback(text, attachSave: attachSave);
            client.Tick();
            string id = (string)transport.Events(transport.Requests.Count - 1)
                .Last(e => (string)e["name"] == FeedbackRules.EventName)["event_id"];
            transport.Answer(new HttpResult(202));
            return id;
        }

        private static long Capture(HintDotClient client)
        {
            long size = -2;
            client.CaptureFeedbackSave(s => size = s);
            return size;
        }

        private List<(string Url, string ContentType, IDictionary<string, string> Headers, byte[] Body, bool FromDisk)> Saves()
        {
            return transport.Files.Where(f => f.Url.EndsWith("/save", StringComparison.Ordinal)).ToList();
        }

        private static string SaveFolder(HintDotClient client)
        {
            return Path.Combine(client.Directory, "saves");
        }

        private static string[] SaveFiles(HintDotClient client)
        {
            return Directory.Exists(SaveFolder(client)) ? Directory.GetFiles(SaveFolder(client)) : new string[0];
        }

        private static byte[] Gunzip(byte[] gzip)
        {
            using (var input = new GZipStream(new MemoryStream(gzip), CompressionMode.Decompress))
            using (var output = new MemoryStream())
            {
                input.CopyTo(output);
                return output.ToArray();
            }
        }

        private static byte[] Bytes(string text)
        {
            return Encoding.UTF8.GetBytes(text);
        }

        /* A source stream that counts what was read from it and may act before its first read. */
        private sealed class ReadCounter : Stream
        {
            private readonly Stream inner;

            public ReadCounter(Stream inner)
            {
                this.inner = inner;
            }

            public long BytesRead { get; private set; }

            public Action OnFirstRead { get; set; }

            public override bool CanRead => true;

            public override bool CanSeek => false;

            public override bool CanWrite => false;

            public override long Length => throw new NotSupportedException();

            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                Action first = OnFirstRead;
                OnFirstRead = null;
                first?.Invoke();
                int read = inner.Read(buffer, offset, count);
                BytesRead += read;
                return read;
            }

            public override void Flush()
            {
            }

            public override long Seek(long offset, SeekOrigin origin)
            {
                throw new NotSupportedException();
            }

            public override void SetLength(long value)
            {
                throw new NotSupportedException();
            }

            public override void Write(byte[] buffer, int offset, int count)
            {
                throw new NotSupportedException();
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    inner.Dispose();
                }

                base.Dispose(disposing);
            }
        }

        /* Scenario P23. */
        [Test]
        public void ACaptureCallsTheProviderOnceAndTheSendTakesTheSave()
        {
            HintDotClient client = Collecting();
            int calls = 0;
            client.SetFeedbackSaveProvider(() =>
            {
                calls++;
                return HintDotSave.FromBytes("slot1.sav", Bytes("{\"level\":3}"));
            });

            long size = Capture(client);
            string id = SendAndStore(client);
            client.Tick();

            Assert.That(calls, Is.EqualTo(1));
            Assert.That(Saves(), Has.Count.EqualTo(1));
            Assert.That(Saves()[0].Url, Is.EqualTo("http://localhost:8080/v1/feedback/" + id + "/save"));
            Assert.That(Saves()[0].ContentType, Is.EqualTo("application/gzip"));
            Assert.That(size, Is.EqualTo(Saves()[0].Body.Length), "the callback has the size after compression");
            Assert.That(Gunzip(Saves()[0].Body), Is.EqualTo(Bytes("{\"level\":3}")));

            SendAndStore(client, "again");
            client.Tick();
            Assert.That(Saves(), Has.Count.EqualTo(1), "the send took it: the next has none");
            Assert.That(SaveFiles(client), Is.Empty, "deleted once uploaded");
        }

        /* Scenario P23. */
        [Test]
        public void ASaveGoesOnlyWhenTheSendAttachesItAndANewCaptureReplacesTheKeptOne()
        {
            HintDotClient client = Collecting();
            string content = "first";
            client.SetFeedbackSaveProvider(() => HintDotSave.FromBytes("slot1.sav", Bytes(content)));

            Capture(client);
            SendAndStore(client, "No save", attachSave: false);
            client.Tick();
            Assert.That(Saves(), Is.Empty, "off by default");
            Assert.That(SaveFiles(client), Is.Empty, "the send dropped the kept save, its file too");

            Capture(client);
            content = "second";
            Capture(client);
            SendAndStore(client);
            client.Tick();
            Assert.That(Gunzip(Saves().Single().Body), Is.EqualTo(Bytes("second")), "the newest capture");
        }

        /* Scenario P24. */
        [Test]
        public void ACaptureWithoutASaveGivesMinusOneAndTheTextStillGoes()
        {
            HintDotClient client = Collecting();
            Assert.That(Capture(client), Is.EqualTo(-1), "no provider");
            Assert.That(log.Warnings.Last(), Does.Contain("No feedback save provider"));

            client.SetFeedbackSaveProvider(() => throw new InvalidOperationException("disk full"));
            Assert.That(Capture(client), Is.EqualTo(-1));
            Assert.That(log.Warnings.Last(), Does.Contain("disk full"));

            client.SetFeedbackSaveProvider(() => HintDotSave.FromFile(Path.Combine(temp.Path, "gone.sav")));
            Assert.That(Capture(client), Is.EqualTo(-1));
            Assert.That(log.Warnings.Last(), Does.Contain("could not be read"));

            int warnings = log.Warnings.Count;
            client.SetFeedbackSaveProvider(() => null);
            Assert.That(Capture(client), Is.EqualTo(-1));
            Assert.That(log.Warnings, Has.Count.EqualTo(warnings), "no save now is no problem");

            string id = SendAndStore(client);
            client.Tick();
            Assert.That(id, Is.Not.Null, "the message went");
            Assert.That(Saves(), Is.Empty);
        }

        /* Scenario P25. */
        [Test]
        public void AFileWrittenAgainAfterTheCaptureDoesNotChangeTheUpload()
        {
            HintDotClient client = Collecting();
            string file = Path.Combine(temp.Path, "checkpoint.sav");
            File.WriteAllText(file, "before");
            client.SetFeedbackSaveProvider(() => HintDotSave.FromFile(file));

            Capture(client);
            File.WriteAllText(file, "after");
            SendAndStore(client);
            client.Tick();

            Assert.That(Gunzip(Saves().Single().Body), Is.EqualTo(Bytes("before")));
            Assert.That(Saves()[0].Headers["X-File-Name"], Is.EqualTo("checkpoint.sav"), "the file's own name");
            Assert.That(Saves()[0].FromDisk, Is.True, "with consent it goes from disk");
        }

        /* Scenario P26: how large a save may be is the server's to say. Random bytes do not compress. */
        [Test]
        public void ASaveOfAnySizeIsCapturedAndOffered()
        {
            HintDotClient client = Collecting();
            var large = new byte[51 * 1024 * 1024];
            new Random(7).NextBytes(large);
            client.SetFeedbackSaveProvider(() => HintDotSave.FromBytes("huge.sav", large));

            Assert.That(Capture(client), Is.GreaterThan(50L * 1024 * 1024));
            transport.FileAnswer = _ => new HttpResult(413, null, "{\"message\":\"This file is at most 50 MB.\"}");
            SendAndStore(client);
            client.Tick();
            Assert.That(Saves(), Has.Count.EqualTo(1));
            Assert.That(log.Warnings.Single(), Does.Contain("This file is at most 50 MB."));
            Assert.That(SaveFiles(client), Is.Empty, "dropped, not tried again");
        }

        /* Scenario P31. */
        [TestCase(false)]
        [TestCase(true)]
        public void AFileWrittenWhileItIsReadIsNotKept(bool onDisk)
        {
            Directory.CreateDirectory(temp.Path);
            string file = Path.Combine(temp.Path, "checkpoint.sav");
            File.WriteAllText(file, "before");
            string folder = Path.Combine(temp.Path, "v");
            var capture = new SaveCapture("0190a000-0000-7000-8000-000000000001", "checkpoint.sav");

            long size = capture.Compress(HintDotSave.FromFile(file), folder, onDisk, clock.UtcNow, log,
                path => new ReadCounter(SaveCapture.OpenSource(path))
                {
                    OnFirstRead = () => File.AppendAllText(file, " and after"),
                });

            Assert.That(size, Is.EqualTo(-1));
            Assert.That(capture.Current, Is.EqualTo(SaveCapture.Stage.Failed));
            Assert.That(log.Warnings.Last(), Does.Contain("changed while it was read"));
            Assert.That(Directory.Exists(folder) ? Directory.GetFiles(folder) : new string[0], Is.Empty);
        }

        /* Scenario P27. */
        [Test]
        public void ASaveGoesWithItsNameAndTime()
        {
            HintDotClient client = Collecting();
            var written = new DateTime(2026, 12, 23, 14, 2, 0, DateTimeKind.Utc);
            client.SetFeedbackSaveProvider(() => HintDotSave.FromBytes("сейв 1/2.sav", Bytes("x"), written));

            Capture(client);
            SendAndStore(client);
            client.Tick();

            Assert.That(Saves()[0].Headers["X-File-Name"], Is.EqualTo(Uri.EscapeDataString("сейв 1_2.sav")),
                "UTF-8 percent-encoded, with no folder");
            Assert.That(Saves()[0].Headers["X-Saved-At"], Is.EqualTo("2026-12-23T14:02:00.000Z"));
        }

        /* Scenario P27: a file's time is its modification time, bytes' the capture's. */
        [Test]
        public void ASavesTimeComesFromItsFileOrItsCapture()
        {
            HintDotClient client = Collecting();
            string file = Path.Combine(temp.Path, "auto.sav");
            File.WriteAllText(file, "x");
            File.SetLastWriteTimeUtc(file, new DateTime(2026, 12, 20, 9, 0, 0, DateTimeKind.Utc));
            client.SetFeedbackSaveProvider(() => HintDotSave.FromFile(file));
            Capture(client);
            SendAndStore(client);
            client.Tick();
            Assert.That(Saves()[0].Headers["X-Saved-At"], Is.EqualTo("2026-12-20T09:00:00.000Z"));

            client.SetFeedbackSaveProvider(() => HintDotSave.FromBytes(null, Bytes("y")));
            Capture(client);
            SendAndStore(client);
            client.Tick();
            Assert.That(Saves()[1].Headers["X-Saved-At"],
                Is.EqualTo(clock.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture)));
            Assert.That(Saves()[1].Headers["X-File-Name"], Is.EqualTo("save"), "no name gives save");
        }

        /* Scenario P27 with P16: without consent the save is compressed in memory and never written. */
        [Test]
        public void WithoutConsentTheSaveLivesInMemoryOnly()
        {
            HintDotClient client = Client();
            client.Start();
            client.SetFeedbackSaveProvider(() => HintDotSave.FromBytes("slot1.sav", Bytes("x")));

            Capture(client);
            client.SendFeedback("Held", attachSave: true);
            Assert.That(SaveFiles(client), Is.Empty, "nothing on disk");
            client.Tick();
            transport.Answer(new HttpResult(202));
            client.Tick();

            Assert.That(Saves(), Has.Count.EqualTo(1));
            Assert.That(Saves()[0].FromDisk, Is.False);
        }

        /* Scenario P28: a save still compressing waits; its message does not. */
        [Test]
        public void ASaveStillCompressingWaitsAndGoesOnceReady()
        {
            var uploads = new AttachmentUploads(Path.Combine(temp.Path, "s"), Path.Combine(temp.Path, "v"),
                "http://localhost:8080", "key", transport, clock, () => true, () => true, log, new Random(1), _ => { },
                long.MaxValue);
            var capture = new SaveCapture("0190a000-0000-7000-8000-000000000001", "slot1.sav");
            string id = "0190a000-0000-7000-8000-000000000002";
            uploads.AddSave(id, capture);
            uploads.Stored(new[] { "{\"event_id\":\"" + id + "\"}" }, null);

            uploads.Tick();
            Assert.That(transport.Files, Is.Empty, "still compressing");

            capture.Compress(HintDotSave.FromBytes("slot1.sav", Bytes("x")), Path.Combine(temp.Path, "v"), true,
                clock.UtcNow, log);
            uploads.Tick();
            Assert.That(transport.Files, Has.Count.EqualTo(1));
            Assert.That(transport.Files[0].Url, Does.EndWith(id + "/save"));
        }

        /* Scenario P29. */
        [Test]
        public void OnMeteredDataTheSaveWaitsAndThePictureDoesNot()
        {
            HintDotClient client = Collecting();
            unmetered = false;
            client.SetFeedbackSaveProvider(() => HintDotSave.FromBytes("slot1.sav", Bytes("x")));
            client.KeepScreenshot(ScreenshotTests.Jpeg());
            Capture(client);
            client.SendFeedback("On the train", attachScreenshot: true, attachSave: true);
            client.Tick();
            transport.Answer(new HttpResult(202));
            client.Tick();
            client.Tick();

            Assert.That(transport.Files.Select(f => f.ContentType), Is.EqualTo(new[] { "image/jpeg" }));

            unmetered = true;
            client.Tick();
            Assert.That(Saves(), Has.Count.EqualTo(1), "goes once on Wi-Fi");
        }

        /* Scenario P29: the rule off, metered data does not hold a save. */
        [Test]
        public void WithTheRuleOffASaveGoesOnMeteredData()
        {
            wifiOnly = false;
            unmetered = false;
            HintDotClient client = Collecting();
            client.SetFeedbackSaveProvider(() => HintDotSave.FromBytes("slot1.sav", Bytes("x")));
            Capture(client);
            SendAndStore(client);
            client.Tick();

            Assert.That(Saves(), Has.Count.EqualTo(1));
        }

        /* Scenario P30: the saves of several messages wait together, with consent on disk, without it in memory. */
        [TestCase(true)]
        [TestCase(false)]
        public void TheSavesOfSeveralMessagesWaitTogether(bool consent)
        {
            HintDotClient client = consent ? Collecting() : Client();
            if (!consent)
            {
                client.Start();
            }

            online = false;
            string content = "first";
            client.SetFeedbackSaveProvider(() => HintDotSave.FromBytes("slot1.sav", Bytes(content)));
            Capture(client);
            client.SendFeedback("One", attachSave: true);
            content = "second";
            Capture(client);
            client.SendFeedback("Two", attachSave: true);

            Assert.That(log.Warnings, Is.Empty);
            online = true;
            for (int i = 0; i < 6; i++)
            {
                client.Tick();
                while (transport.Waiting)
                {
                    transport.Answer(new HttpResult(202));
                }
            }

            Assert.That(Saves().Select(s => Encoding.UTF8.GetString(Gunzip(s.Body))), Is.EqualTo(new[] { "first", "second" }));
        }

        /* Scenario P30: within one message the save goes before its picture, and a compressing save counts once ready. */
        [Test]
        public void WhenOneMessagesFilesDoNotFitItsSaveGoesFirst()
        {
            var uploads = new AttachmentUploads(Path.Combine(temp.Path, "s"), Path.Combine(temp.Path, "v"),
                "http://localhost:8080", "key", transport, clock, () => true, () => true, log, new Random(1), _ => { },
                1000);
            var noise = new byte[900];
            new Random(7).NextBytes(noise);
            var capture = new SaveCapture("0190a000-0000-7000-8000-000000000001", "slot1.sav");
            uploads.AddScreenshot("0190a000-0000-7000-8000-000000000002", ScreenshotTests.Jpeg(size: 300), true);
            uploads.AddSave("0190a000-0000-7000-8000-000000000002", capture);
            uploads.AddScreenshot("0190a000-0000-7000-8000-000000000003", ScreenshotTests.Jpeg(size: 300), true);
            Assert.That(uploads.Count, Is.EqualTo(3), "its size is not known yet");

            capture.Compress(HintDotSave.FromBytes("slot1.sav", noise), Path.Combine(temp.Path, "v"), true,
                clock.UtcNow, log);
            uploads.Tick();
            Assert.That(uploads.SaveCount, Is.EqualTo(0));
            Assert.That(uploads.Count, Is.EqualTo(2));
        }

        /* Scenario P33: a save that takes the game long never holds the message, and follows it once it is there. */
        [TestCase(true)]
        [TestCase(false)]
        public void ASaveTheGameIsStillMakingFollowsItsMessage(bool consent)
        {
            HintDotClient client = consent ? Collecting() : Client();
            if (!consent)
            {
                client.Start();
            }

            var making = new TaskCompletionSource<HintDotSave>();
            client.SetFeedbackSaveProviderAsync(_ => making.Task);
            Assert.That(Capture(client), Is.EqualTo(-2), "not known yet");
            string id = SendAndStore(client);
            client.Tick();
            Assert.That(Saves(), Is.Empty);

            clock.Advance(TimeSpan.FromMinutes(3));
            making.SetResult(HintDotSave.FromBytes("world.sav", Bytes("big world")));
            client.Tick();
            Assert.That(Saves(), Has.Count.EqualTo(1));
            Assert.That(Saves()[0].Url, Does.EndWith(id + "/save"));
            Assert.That(Saves()[0].Headers["X-File-Name"], Is.EqualTo("world.sav"));
            Assert.That(Saves()[0].FromDisk, Is.EqualTo(consent));
            Assert.That(Gunzip(Saves()[0].Body), Is.EqualTo(Bytes("big world")));
        }

        /* Scenario P33: an async provider that fails, is cancelled or has no save gives -1, as a plain one. */
        [Test]
        public void AnAsyncProviderWithoutASaveGivesMinusOne()
        {
            HintDotClient client = Collecting();
            client.SetFeedbackSaveProviderAsync(_ => Task.FromException<HintDotSave>(new IOException("disk full")));
            Assert.That(Capture(client), Is.EqualTo(-1));
            Assert.That(log.Warnings.Last(), Does.Contain("disk full"));
            client.SetFeedbackSaveProviderAsync(_ => throw new InvalidOperationException("no world"));
            Assert.That(Capture(client), Is.EqualTo(-1));
            Assert.That(log.Warnings.Last(), Does.Contain("no world"));
            int warned = log.Warnings.Count;
            client.SetFeedbackSaveProviderAsync(_ => Task.FromResult<HintDotSave>(null));
            Assert.That(Capture(client), Is.EqualTo(-1));
            client.SetFeedbackSaveProviderAsync(_ => Task.FromCanceled<HintDotSave>(new CancellationToken(true)));
            Assert.That(Capture(client), Is.EqualTo(-1));
            Assert.That(log.Warnings, Has.Count.EqualTo(warned), "no save now, or one given up, is no problem");
            SendAndStore(client);
            client.Tick();
            Assert.That(Saves(), Is.Empty);
        }

        /* Scenario P33: the last provider set is the one that counts, whichever kind it is, and null removes it. */
        [Test]
        public void TheLastProviderSetCounts()
        {
            HintDotClient client = Collecting();
            client.SetFeedbackSaveProviderAsync(_ => Task.FromResult(HintDotSave.FromBytes("a", Bytes("async"))));
            client.SetFeedbackSaveProvider(() => HintDotSave.FromBytes("b", Bytes("plain")));
            Capture(client);
            SendAndStore(client);
            client.Tick();
            Assert.That(Gunzip(Saves()[0].Body), Is.EqualTo(Bytes("plain")));
            client.SetFeedbackSaveProviderAsync(null);
            Assert.That(Capture(client), Is.EqualTo(-1));
        }

        /* Scenario P34: the player closed the form. The picture and the save go at once, a save being made is told to stop. */
        [Test]
        public void ADiscardDropsThePictureAndTheSave()
        {
            HintDotClient client = Collecting();
            client.SetFeedbackSaveProvider(() => HintDotSave.FromBytes("slot1.sav", Bytes("x")));
            Capture(client);
            client.KeepScreenshot(ScreenshotTests.Jpeg());
            Assert.That(SaveFiles(client), Has.Length.EqualTo(1));
            client.DiscardFeedback();
            Assert.That(SaveFiles(client), Is.Empty, "gone from disk");

            var making = new TaskCompletionSource<HintDotSave>();
            CancellationToken stop = default;
            client.SetFeedbackSaveProviderAsync(token =>
            {
                stop = token;
                token.Register(() => throw new InvalidOperationException("the game's own fault"));
                return making.Task;
            });
            Capture(client);
            Assert.That(stop.IsCancellationRequested, Is.False);
            client.DiscardFeedback();
            Assert.That(stop.IsCancellationRequested, Is.True);
            making.SetResult(HintDotSave.FromBytes("late.sav", Bytes("late")));
            Assert.That(SaveFiles(client), Is.Empty, "a save finished after all is not written");

            client.SendFeedback("Later", attachScreenshot: true, attachSave: true);
            client.Tick();
            transport.Answer(new HttpResult(202));
            client.Tick();
            Assert.That(transport.Files, Is.Empty);
        }

        /* Scenario P34: a message already sent keeps its files, the save still being made too. */
        [Test]
        public void ADiscardAfterTheSendTakesNothingFromTheMessage()
        {
            HintDotClient client = Collecting();
            var making = new TaskCompletionSource<HintDotSave>();
            client.SetFeedbackSaveProviderAsync(_ => making.Task);
            Capture(client);
            SendAndStore(client);
            client.DiscardFeedback();
            making.SetResult(HintDotSave.FromBytes("world.sav", Bytes("x")));
            client.Tick();
            Assert.That(Saves(), Has.Count.EqualTo(1));
        }

        /* Scenario P34: a "no" while the game makes the save: it is told to stop, and nothing is written after. */
        [Test]
        public void ANoWhileTheSaveIsMadeLeavesNothing()
        {
            HintDotClient client = Collecting();
            var making = new TaskCompletionSource<HintDotSave>();
            CancellationToken stop = default;
            client.SetFeedbackSaveProviderAsync(token =>
            {
                stop = token;
                return making.Task;
            });
            Capture(client);
            client.SetConsent(false);
            Assert.That(stop.IsCancellationRequested, Is.True);
            making.SetResult(HintDotSave.FromBytes("world.sav", Bytes("x")));
            Assert.That(SaveFiles(client), Is.Empty);
        }

        /* Scenario P15 for a save: with consent it waits on disk with its name and time, and goes at the next launch. */
        [Test]
        public void WithConsentASaveWaitsOnDiskForTheNextLaunch()
        {
            HintDotClient client = Collecting();
            online = false;
            var written = new DateTime(2026, 12, 23, 14, 2, 0, DateTimeKind.Utc);
            client.SetFeedbackSaveProvider(() => HintDotSave.FromBytes("slot1.sav", Bytes("x"), written));
            Capture(client);
            client.SendFeedback("Offline", attachSave: true);
            client.Tick();
            client.Quit();

            online = true;
            HintDotClient next = Client();
            next.Start();
            next.Tick();
            transport.Answer(new HttpResult(202));
            next.Tick();

            Assert.That(Saves(), Has.Count.EqualTo(1));
            Assert.That(Saves()[0].Headers["X-File-Name"], Is.EqualTo("slot1.sav"));
            Assert.That(Saves()[0].Headers["X-Saved-At"], Is.EqualTo("2026-12-23T14:02:00.000Z"));
            Assert.That(SaveFiles(next), Is.Empty, "the file and its name deleted once uploaded");
        }

        /* Scenario P15 for a save: a "no" deletes the saves on disk, the kept capture too. */
        [Test]
        public void ANoDeletesTheSavesOnDiskAndTheKeptCapture()
        {
            HintDotClient client = Collecting();
            online = false;
            client.SetFeedbackSaveProvider(() => HintDotSave.FromBytes("slot1.sav", Bytes("x")));
            Capture(client);
            client.SendFeedback("Offline", attachSave: true);
            Capture(client);
            Assert.That(SaveFiles(client), Is.Not.Empty);

            client.SetConsent(false);

            Assert.That(SaveFiles(client), Is.Empty);
        }

        /* Scenario P14 for a save: a 409 is the app's settings or the player's day, said in the warning. */
        [Test]
        public void ARefusedSaveIsDroppedWithTheReason()
        {
            HintDotClient client = Collecting();
            client.SetFeedbackSaveProvider(() => HintDotSave.FromBytes("slot1.sav", Bytes("x")));
            transport.UploadResults.Enqueue(new HttpResult(409));
            Capture(client);
            SendAndStore(client);
            client.Tick();
            client.Tick();

            Assert.That(Saves(), Has.Count.EqualTo(1), "not retried");
            Assert.That(log.Warnings.Last(), Does.Contain("day's limit set in the app's settings"));
            Assert.That(SaveFiles(client), Is.Empty);
        }

        private static bool IsSave(string url)
        {
            return url.EndsWith("/save", StringComparison.Ordinal);
        }

        private List<string> Pictures()
        {
            return transport.Files.Where(f => f.ContentType == "image/jpeg").Select(f => f.Url).ToList();
        }

        /* Sends a message with a picture and answers its batch: the picture may go at the next tick. */
        private string SendPicture(HintDotClient client)
        {
            client.KeepScreenshot(ScreenshotTests.Jpeg());
            client.SendFeedback("And the boss froze", attachScreenshot: true);
            client.Tick();
            string id = (string)transport.Events(transport.Requests.Count - 1)
                .Last(e => (string)e["name"] == FeedbackRules.EventName)["event_id"];
            transport.Answer(new HttpResult(202));
            return id;
        }

        /* Scenario P32. */
        [Test]
        public void AFailingSaveDoesNotHoldALaterPicture()
        {
            HintDotClient client = Collecting();
            transport.FileAnswer = url => IsSave(url) ? new HttpResult(503) : (HttpResult?)null;
            client.SetFeedbackSaveProvider(() => HintDotSave.FromBytes("slot1.sav", Bytes("x")));
            Capture(client);
            SendAndStore(client);
            client.Tick();
            Assert.That(Saves(), Has.Count.EqualTo(1), "tried once");

            string id = SendPicture(client);
            client.Tick();

            Assert.That(Pictures(), Is.EqualTo(new[] { "http://localhost:8080/v1/feedback/" + id + "/screenshot" }),
                "the picture went during the save's backoff");
            Assert.That(Saves(), Has.Count.EqualTo(1), "the save keeps its own backoff");
        }

        /* Scenario P32. */
        [Test]
        public void ASaveOnTheWireDoesNotHoldAPicture()
        {
            HintDotClient client = Collecting();
            transport.HoldFile = IsSave;
            client.SetFeedbackSaveProvider(() => HintDotSave.FromBytes("slot1.sav", Bytes("x")));
            Capture(client);
            SendAndStore(client);
            client.Tick();
            Assert.That(Saves(), Has.Count.EqualTo(1), "the save is on the wire");

            SendPicture(client);
            client.Tick();

            Assert.That(Pictures(), Has.Count.EqualTo(1), "the picture did not wait for the save");
            transport.AnswerHeldFile(new HttpResult(201));
        }

        /* Scenario P32. */
        [Test]
        public void AnUnknownKeyOnASaveStopsThePicturesToo()
        {
            HintDotClient client = Collecting();
            transport.FileAnswer = url => IsSave(url) ? new HttpResult(401) : (HttpResult?)null;
            client.SetFeedbackSaveProvider(() => HintDotSave.FromBytes("slot1.sav", Bytes("x")));
            Capture(client);
            SendAndStore(client);
            client.Tick();

            SendPicture(client);
            clock.Advance(SendPolicy.MaxBackoff);
            client.Tick();

            Assert.That(Pictures(), Is.Empty, "nothing more until the next launch");
        }
    }
}

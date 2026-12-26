using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using HintDotSdk.Core;
using NUnit.Framework;

namespace HintDotSdk.Core.Tests
{
    /* A feedback message's screenshot: kept, uploaded after its message, retried, kept on disk with consent only. */
    public class ScreenshotTests
    {
        private TempDir temp;
        private FakeClock clock;
        private ListLog log;
        private FakeTransport transport;
        private bool online;

        [SetUp]
        public void SetUp()
        {
            temp = new TempDir();
            clock = new FakeClock();
            log = new ListLog();
            transport = new FakeTransport { Deferred = true };
            online = true;
        }

        [TearDown]
        public void TearDown()
        {
            temp.Dispose();
        }

        private HintDotClient Client(int diskMb = 200)
        {
            return TestClients.Create(temp, clock, log, transport, HintDotMode.Full, isOnline: () => online,
                feedbackFilesOnDiskMb: diskMb);
        }

        /* A started client with consent whose first batch is sent and answered. */
        private HintDotClient Collecting(int diskMb = 200)
        {
            HintDotClient client = Client(diskMb);
            client.Start();
            client.SetConsent(true);
            client.Tick();
            transport.Answer(new HttpResult(202));
            return client;
        }

        private HintDotClient WithoutConsent(FeedbackTests.NoConsent how)
        {
            HintDotClient client = Client();
            client.Start();
            if (how == FeedbackTests.NoConsent.AfterANo)
            {
                client.SetConsent(true);
                client.SetConsent(false);
            }
            else if (how == FeedbackTests.NoConsent.AfterAnOptOut)
            {
                client.SetConsent(true);
                client.SetOptOut(true);
            }

            return client;
        }

        /* Sends a message with the kept picture and answers its batch: the picture may go at the next tick. */
        private string SendAndStore(HintDotClient client, string text = "The boss froze", HttpResult? answer = null)
        {
            client.SendFeedback(text, attachScreenshot: true);
            client.Tick();
            string id = (string)transport.Events(transport.Requests.Count - 1)
                .Last(e => (string)e["name"] == FeedbackRules.EventName)["event_id"];
            transport.Answer(answer ?? new HttpResult(202));
            return id;
        }

        private string Folder(HintDotClient client)
        {
            return Path.Combine(client.Directory, "screenshots");
        }

        private string[] Files(HintDotClient client)
        {
            return Directory.Exists(Folder(client)) ? Directory.GetFiles(Folder(client)) : new string[0];
        }

        /* A JPEG header that declares `width` x `height`, padded to `size` bytes: the SDK reads only the header. */
        internal static byte[] Jpeg(int width = 1280, int height = 720, int size = 64, byte mark = 1)
        {
            var bytes = new List<byte> { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x04, mark, 0x00 };
            bytes.AddRange(new byte[]
            {
                0xFF, 0xC0, 0x00, 0x11, 0x08, (byte)(height >> 8), (byte)height, (byte)(width >> 8), (byte)width, 0x03,
                0x01, 0x22, 0x00, 0x02, 0x11, 0x01, 0x03, 0x11, 0x01,
            });
            while (bytes.Count < size - 2)
            {
                bytes.Add(0x00);
            }

            bytes.Add(0xFF);
            bytes.Add(0xD9);
            return bytes.ToArray();
        }

        /* Scenario P11. */
        [Test]
        public void ANewCaptureReplacesTheKeptOneAndASendTakesIt()
        {
            HintDotClient client = Collecting();
            client.KeepScreenshot(Jpeg(mark: 1));
            client.KeepScreenshot(Jpeg(mark: 2));
            string id = SendAndStore(client);
            client.Tick();

            Assert.That(transport.Uploads, Has.Count.EqualTo(1));
            Assert.That(transport.Uploads[0].Jpeg, Is.EqualTo(Jpeg(mark: 2)), "the newest capture");
            Assert.That(transport.Uploads[0].Url, Is.EqualTo("http://localhost:8080/v1/feedback/" + id + "/screenshot"));

            SendAndStore(client, "again");
            client.Tick();
            Assert.That(transport.Uploads, Has.Count.EqualTo(1), "the send took it: the next has none");
        }

        /* Scenario P12. */
        [Test]
        public void APictureGoesOnlyWhenTheSendAttachesIt()
        {
            HintDotClient client = Collecting();
            client.KeepScreenshot(Jpeg());
            client.SendFeedback("No picture");
            client.Tick();
            transport.Answer(new HttpResult(202));
            client.Tick();
            Assert.That(transport.Uploads, Is.Empty, "off by default");

            SendAndStore(client, "With the check but no capture");
            client.Tick();
            Assert.That(transport.Uploads, Is.Empty, "the send without the check dropped the kept picture");
            Assert.That(log.Warnings, Is.Empty, "no capture is no problem");
        }

        /* Scenario P13. */
        [Test]
        public void ThePictureGoesInItsOwnRequestAfterItsMessageWasStored()
        {
            HintDotClient client = Collecting();
            client.KeepScreenshot(Jpeg());
            client.SendFeedback("The boss froze", attachScreenshot: true);
            client.Tick();
            client.Tick();
            Assert.That(transport.Uploads, Is.Empty, "not while its message is on the wire");
            Assert.That(transport.Requests.Last().Body, Does.Not.Contain("screenshot"), "never inside the batch");

            transport.Answer(new HttpResult(202));
            client.Tick();
            Assert.That(transport.Uploads, Has.Count.EqualTo(1));
            Assert.That(transport.Uploads[0].ApiKey, Is.EqualTo("key"));
        }

        /* Scenario P13: a message refused or dropped takes its picture with it. */
        [Test]
        public void ARefusedOrDroppedMessageDropsItsPicture()
        {
            HintDotClient client = Collecting();
            client.KeepScreenshot(Jpeg());
            SendAndStore(client, "refused", new HttpResult(202, null,
                "{\"success\":true,\"data\":{\"accepted\":0,\"rejected\":1,\"refused\":[{\"index\":0,\"reason\":\"x\"}]}}"));
            client.KeepScreenshot(Jpeg());
            SendAndStore(client, "dropped", new HttpResult(400));
            client.Tick();

            Assert.That(transport.Uploads, Is.Empty);
            Assert.That(Files(client), Is.Empty, "their files are gone too");
        }

        /* Scenario P14. */
        [Test]
        public void AnUploadIsRetriedOn429And503AfterItsWait()
        {
            HintDotClient client = Collecting();
            transport.UploadResults.Enqueue(new HttpResult(503, TimeSpan.FromSeconds(60)));
            transport.UploadResults.Enqueue(new HttpResult(429));
            client.KeepScreenshot(Jpeg());
            SendAndStore(client);
            client.Tick();
            Assert.That(transport.Uploads, Has.Count.EqualTo(1));

            clock.Advance(TimeSpan.FromSeconds(59));
            client.Tick();
            Assert.That(transport.Uploads, Has.Count.EqualTo(1), "Retry-After holds");
            clock.Advance(TimeSpan.FromSeconds(2));
            client.Tick();
            Assert.That(transport.Uploads, Has.Count.EqualTo(2));

            clock.Advance(SendPolicy.MaxBackoff);
            client.Tick();
            Assert.That(transport.Uploads, Has.Count.EqualTo(3), "a 429 waits a backoff, then goes");
            clock.Advance(SendPolicy.MaxBackoff);
            client.Tick();
            Assert.That(transport.Uploads, Has.Count.EqualTo(3), "the 201 ended it");
        }

        /* Scenario P14: 409 (the app's settings or the player's day), 400, 404 and 413 drop it with a warning, 401 stops. */
        [TestCase(409, true)]
        [TestCase(400, true)]
        [TestCase(404, true)]
        [TestCase(413, true)]
        public void AnUploadEndsOnARefusal(int status, bool warns)
        {
            HintDotClient client = Collecting();
            transport.UploadResults.Enqueue(new HttpResult(status));
            client.KeepScreenshot(Jpeg());
            SendAndStore(client);
            client.Tick();
            clock.Advance(SendPolicy.MaxBackoff);
            client.Tick();

            Assert.That(transport.Uploads, Has.Count.EqualTo(1), "never retried");
            Assert.That(Files(client), Is.Empty);
            Assert.That(log.Warnings.Any(w => w.Contains("HTTP " + status)), Is.EqualTo(warns));
        }

        /* Scenario P14: 401. */
        [Test]
        public void AnUnknownKeyStopsUploads()
        {
            HintDotClient client = Collecting();
            transport.UploadResults.Enqueue(new HttpResult(401));
            client.KeepScreenshot(Jpeg());
            SendAndStore(client);
            client.Tick();
            clock.Advance(SendPolicy.MaxBackoff);
            client.Tick();

            Assert.That(transport.Uploads, Has.Count.EqualTo(1));
            Assert.That(log.Warnings, Has.Some.Contains("HTTP 401"));
            Assert.That(Files(client), Has.Length.EqualTo(1), "kept for the next launch");
        }

        /* Scenario P15. */
        [Test]
        public void WithConsentAPictureWaitsOnDiskForTheNextLaunch()
        {
            HintDotClient client = Collecting();
            online = false;
            client.KeepScreenshot(Jpeg());
            client.SendFeedback("Offline", attachScreenshot: true);
            client.Tick();
            Assert.That(Files(client), Has.Length.EqualTo(1));
            client.Quit();

            online = true;
            HintDotClient next = Client();
            next.Start();
            next.Tick();
            Assert.That(transport.Uploads, Is.Empty, "the message goes first");
            List<Dictionary<string, object>> sent = transport.Events(transport.Requests.Count - 1);
            transport.Answer(new HttpResult(202));
            next.Tick();

            Assert.That(sent.Select(e => e["name"]), Does.Contain(FeedbackRules.EventName));
            Assert.That(transport.Uploads, Has.Count.EqualTo(1));
            Assert.That(transport.Uploads[0].Jpeg, Is.EqualTo(Jpeg()));
            Assert.That(Files(next), Is.Empty, "deleted once uploaded");
        }

        /* Scenario P15: a message stored before the quit sends its picture at the next launch, before any batch. */
        [Test]
        public void AStoredMessagesPictureGoesAtTheNextLaunch()
        {
            HintDotClient client = Collecting();
            client.KeepScreenshot(Jpeg());
            online = true;
            SendAndStore(client);
            online = false;
            client.Tick();
            client.Quit();

            online = true;
            HintDotClient next = Client();
            next.Start();
            next.Tick();
            Assert.That(transport.Uploads, Has.Count.EqualTo(1));
        }

        private const int Mb = 1024 * 1024;

        /* Sends `count` messages offline, each with a picture of `size` bytes marked 1, 2, 3... */
        private void SendPictures(HintDotClient client, int count, int size)
        {
            for (byte i = 1; i <= count; i++)
            {
                clock.Advance(TimeSpan.FromSeconds(20));
                client.KeepScreenshot(Jpeg(size: size, mark: i));
                client.SendFeedback("message " + i, attachScreenshot: true);
            }
        }

        /* The marks of the pictures uploaded once the device is online again, in their order. */
        private List<byte> UploadedMarks(HintDotClient client)
        {
            online = true;
            for (int i = 0; i < 30; i++)
            {
                client.Tick();
                while (transport.Waiting)
                {
                    transport.Answer(new HttpResult(202));
                }
            }

            return transport.Uploads.Select(u => u.Jpeg[6]).ToList();
        }

        /* Scenario P15: no number of files is too many. */
        [Test]
        public void EveryPictureWaitsWhileTheirSizeFits()
        {
            HintDotClient client = Collecting();
            online = false;
            SendPictures(client, 10, 1000);

            Assert.That(Files(client), Has.Length.EqualTo(10));
            Assert.That(log.Warnings, Is.Empty);
        }

        /* Scenario P30: past the size on disk the oldest file goes, its text does not. */
        [Test]
        public void PastTheSizeOnDiskTheOldestFileGoesAndItsTextStays()
        {
            HintDotClient client = Collecting(diskMb: 1);
            online = false;
            SendPictures(client, 3, Mb * 2 / 5);

            Assert.That(Files(client), Has.Length.EqualTo(2));
            Assert.That(log.Warnings.Single(), Does.Contain("more than 1 MB"));
            Assert.That(UploadedMarks(client), Is.EqualTo(new byte[] { 2, 3 }));
            Assert.That(transport.Requests.Sum(r => Regex.Matches(r.Body, "\"text\":\"message ").Count), Is.EqualTo(3));
        }

        /* Scenario P30: the newest message's file is kept whatever its size, or it could never be sent. */
        [Test]
        public void TheNewestMessagesFileIsKeptWhateverItsSize()
        {
            HintDotClient client = Collecting(diskMb: 1);
            online = false;
            SendPictures(client, 2, Mb * 3);

            Assert.That(Files(client), Has.Length.EqualTo(1));
            Assert.That(UploadedMarks(client), Is.EqualTo(new byte[] { 2 }));
        }

        /* Scenario P30: the files an earlier launch left count too, the oldest first. */
        [Test]
        public void FilesOfAnEarlierLaunchCountToo()
        {
            HintDotClient client = Collecting();
            online = false;
            SendPictures(client, 3, Mb * 2 / 5);
            client.Quit();

            HintDotClient next = Client(diskMb: 1);
            next.Start();
            Assert.That(Files(next), Has.Length.EqualTo(2));
            Assert.That(UploadedMarks(next), Is.EqualTo(new byte[] { 2, 3 }));
        }

        /* Scenario P30: without consent the files are in memory, at most 25 MB of them, whatever the size on disk is. */
        [Test]
        public void WithoutConsentTheFilesInMemoryTakeAtMostTwentyFiveMegabytes()
        {
            HintDotClient client = WithoutConsent(FeedbackTests.NoConsent.BeforeTheAnswer);
            online = false;
            SendPictures(client, 3, Mb * 10);

            Assert.That(log.Warnings.Single(), Does.Contain("more than 25 MB"));
            Assert.That(UploadedMarks(client), Is.EqualTo(new byte[] { 2, 3 }));
            Assert.That(Files(client), Is.Empty);
        }

        /* Scenario P15: a "no" or an opt-out deletes them with the queue. */
        [TestCase(false)]
        [TestCase(true)]
        public void ANoOrAnOptOutDeletesThePicturesOnDisk(bool optOut)
        {
            HintDotClient client = Collecting();
            online = false;
            client.KeepScreenshot(Jpeg());
            client.SendFeedback("Offline", attachScreenshot: true);
            Assert.That(Files(client), Has.Length.EqualTo(1));

            if (optOut)
            {
                client.SetOptOut(true);
            }
            else
            {
                client.SetConsent(false);
            }

            Assert.That(Files(client), Is.Empty);
        }

        /* Scenario P15: a picture that could not be written waits in memory, and a "no" or an opt-out drops it too. */
        [TestCase(false)]
        [TestCase(true)]
        public void ANoOrAnOptOutDropsAPictureThatCouldNotBeWritten(bool optOut)
        {
            HintDotClient client = Collecting();
            File.WriteAllText(Folder(client), "a file where the folder goes");
            client.KeepScreenshot(Jpeg());
            transport.UploadResults.Enqueue(new HttpResult(503));
            SendAndStore(client);
            client.Tick();
            Assert.That(transport.Uploads, Has.Count.EqualTo(1), "it waits in memory for a retry");

            if (optOut)
            {
                client.SetOptOut(true);
            }
            else
            {
                client.SetConsent(false);
            }

            clock.Advance(SendPolicy.MaxBackoff);
            client.Tick();
            Assert.That(transport.Uploads, Has.Count.EqualTo(1), "nothing leaves after the player said no");
        }

        /*
         * Scenario X5: the app's data deleted on the server drops the queue but the players' messages, the one in the
         * refused batch and the one behind it, and keeps their pictures. They go again with the new epoch.
         */
        [Test]
        public void ARefusalForDeletedDataKeepsTheMessagesAndTheirPictures()
        {
            HintDotClient client = Collecting();
            client.Track("menu_open");
            client.Flush();
            client.Tick();
            transport.Answer(new HttpResult(202, null, "{\"success\":true,\"data\":{\"data_epoch\":1765000000000}}"));
            client.Track("map_open");
            client.KeepScreenshot(Jpeg());
            client.SendFeedback("In the refused batch", attachScreenshot: true);
            client.Flush();
            client.Tick();
            client.Track("shop_open");
            client.KeepScreenshot(Jpeg());
            client.SendFeedback("Behind the batch on the wire", attachScreenshot: true);
            Assert.That(Files(client), Has.Length.EqualTo(2));

            transport.Answer(new HttpResult(409, null, "{\"success\":false,\"code\":\"DATA_EPOCH_CHANGED\","
                + "\"args\":{\"dataEpoch\":1766000000000}}"));

            Assert.That(Files(client), Has.Length.EqualTo(2), "their messages go again");
            client.Flush();
            client.Tick();
            Dictionary<string, object> body = transport.Body(transport.Requests.Count - 1);
            Assert.That(body["data_epoch"], Is.EqualTo(1766000000000L));
            List<Dictionary<string, object>> sent = transport.Events(transport.Requests.Count - 1);
            Assert.That(sent.Where(e => (string)e["name"] == FeedbackRules.EventName).Select(e => e["text"]),
                Is.EqualTo(new[] { "In the refused batch", "Behind the batch on the wire" }));
            Assert.That(sent.Select(e => e["name"]), Has.No.Member("map_open").And.No.Member("shop_open"));

            transport.Answer(new HttpResult(202));
            client.Tick();
            client.Tick();
            Assert.That(transport.Uploads, Has.Count.EqualTo(2));
        }

        /* Scenario P16. */
        [TestCase(FeedbackTests.NoConsent.BeforeTheAnswer)]
        [TestCase(FeedbackTests.NoConsent.AfterANo)]
        [TestCase(FeedbackTests.NoConsent.AfterAnOptOut)]
        public void WithoutConsentThePictureLivesInMemoryOnly(FeedbackTests.NoConsent how)
        {
            HintDotClient client = WithoutConsent(how);
            client.KeepScreenshot(Jpeg());
            transport.UploadResults.Enqueue(new HttpResult(503));
            SendAndStore(client);
            client.Tick();
            Assert.That(transport.Uploads, Has.Count.EqualTo(1));
            Assert.That(Files(client), Is.Empty, "never on disk");
            if (how == FeedbackTests.NoConsent.BeforeTheAnswer)
            {
                Assert.That(Directory.Exists(client.Directory), Is.False, "nothing written at all");
            }

            clock.Advance(SendPolicy.MaxBackoff);
            client.Tick();
            Assert.That(transport.Uploads, Has.Count.EqualTo(2), "retried while the game runs");
        }

        /* Scenario P17. */
        [Test]
        public void AFailedCaptureSendsTheTextAlone()
        {
            HintDotClient client = Collecting();
            client.KeepScreenshot(Jpeg());
            client.KeepScreenshot(null);
            SendAndStore(client);
            client.Tick();

            Assert.That(transport.Uploads, Is.Empty);
            Assert.That(transport.Events(transport.Requests.Count - 1).Select(e => e["name"]),
                Does.Contain(FeedbackRules.EventName), "the message still went");
        }

        /* Scenario P18. */
        [Test]
        public void APictureThatIsNoJpegIsNotUploadedAndTheMessageGoes()
        {
            HintDotClient client = Collecting();
            client.KeepScreenshot(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A });
            SendAndStore(client);
            client.Tick();

            Assert.That(transport.Uploads, Is.Empty);
            Assert.That(log.Warnings.Single(), Does.Contain("not a JPEG"));
        }

        /* Scenario P18: how large a picture may be is the server's to say, and its reason reaches the developer. */
        [Test]
        public void TheServerDecidesHowLargeAPictureMayBe()
        {
            HintDotClient client = Collecting();
            client.KeepScreenshot(Jpeg(9000, 100, 12 * Mb));
            transport.UploadResults.Enqueue(new HttpResult(413, null,
                "{\"success\":false,\"message\":\"This file is at most 10 MB.\",\"code\":null}"));
            SendAndStore(client);
            client.Tick();

            Assert.That(transport.Uploads, Has.Count.EqualTo(1));
            Assert.That(log.Warnings.Single(), Does.Contain("HTTP 413").And.Contain("This file is at most 10 MB."));
            clock.Advance(SendPolicy.MaxBackoff);
            client.Tick();
            Assert.That(transport.Uploads, Has.Count.EqualTo(1), "not tried again");
        }

        /* Scenario P18: the size comes from the frame header, past the segments before it. */
        [Test]
        public void TheSizeIsReadFromTheFrameHeader()
        {
            Assert.That(ScreenshotRules.TrySize(Jpeg(720, 1280), out int width, out int height), Is.True);
            Assert.That((width, height), Is.EqualTo((720, 1280)));
            Assert.That(ScreenshotRules.Problem(Jpeg(4096, 4096)), Is.Null);
            Assert.That(ScreenshotRules.TrySize(new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 }, out _, out _), Is.False);
        }
    }
}

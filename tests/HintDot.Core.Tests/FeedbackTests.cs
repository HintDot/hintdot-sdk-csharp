using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using HintDotSdk.Core;
using NUnit.Framework;

namespace HintDotSdk.Core.Tests
{
    public class FeedbackTests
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

        private HintDotClient Client(HintDotMode mode)
        {
            return TestClients.Create(temp, clock, log, transport, mode, isOnline: () => online);
        }

        /* A started client whose first batch (session_start and the like) is sent and answered. */
        private HintDotClient Collecting(HintDotMode mode)
        {
            HintDotClient client = Client(mode);
            client.Start();
            if (mode == HintDotMode.Full)
            {
                client.SetConsent(true);
            }

            client.Tick();
            transport.Answer(new HttpResult(202));
            return client;
        }

        private List<Dictionary<string, object>> Queued(HintDotClient client)
        {
            client.Queue.Persist();
            return QueueFiles.Read(Path.Combine(client.Directory, "queue"));
        }

        private static Dictionary<string, object> Props(Dictionary<string, object> e)
        {
            return (Dictionary<string, object>)e["props"];
        }

        private Dictionary<string, object> LastSent(string name = FeedbackRules.EventName)
        {
            return transport.Events(transport.Requests.Count - 1).Last(e => (string)e["name"] == name);
        }

        /* Scenario P1. */
        [Test]
        public void AMessageGoesAtOnceWithItsTextAndCategory()
        {
            HintDotClient client = Collecting(HintDotMode.Full);
            client.SendFeedback("The boss froze\nafter the second phase", FeedbackRules.Bug,
                new Dictionary<string, object> { ["level"] = "4" });
            client.Tick();

            Assert.That(transport.Requests, Has.Count.EqualTo(2), "sent with the next tick, not at the interval");
            Dictionary<string, object> message = LastSent();
            Assert.That(message["text"], Is.EqualTo("The boss froze\nafter the second phase"));
            Assert.That(Props(message)["category"], Is.EqualTo("bug"));
            Assert.That(Props(message)["level"], Is.EqualTo("4"));
            Assert.That(message.ContainsKey("log"), Is.False, "no details unless the player ticks the check");
        }

        /* Scenario P1: offline. */
        [Test]
        public void AMessageWaitsInTheQueueOnDiskWhileOffline()
        {
            HintDotClient client = Collecting(HintDotMode.Full);
            online = false;
            client.SendFeedback("Saved game lost");
            client.Tick();

            Assert.That(transport.Requests, Has.Count.EqualTo(1));
            Assert.That(Queued(client).Select(e => e["name"]), Does.Contain(FeedbackRules.EventName));

            online = true;
            client.Tick();
            Assert.That(transport.Requests, Has.Count.EqualTo(2), "the next send takes it");
            Assert.That(LastSent()["text"], Is.EqualTo("Saved game lost"));
        }

        /* Scenario P2. */
        [TestCase(null)]
        [TestCase("")]
        [TestCase("  \n\t ")]
        public void ABlankMessageIsNotSent(string text)
        {
            HintDotClient client = Collecting(HintDotMode.Full);
            client.SendFeedback(text, FeedbackRules.Bug);
            client.Tick();

            Assert.That(transport.Requests, Has.Count.EqualTo(1));
            Assert.That(Queued(client).Any(e => (string)e["name"] == FeedbackRules.EventName), Is.False);
            Assert.That(log.Warnings, Has.Some.Contains("without text"));
        }

        /* Scenario P3. */
        [Test]
        public void ALongMessageIsCutOutsideASurrogatePair()
        {
            HintDotClient client = Collecting(HintDotMode.Full);
            string emoji = char.ConvertFromUtf32(0x1F600);
            string text = new string('a', FeedbackRules.MaxTextLength - 1) + emoji + "tail";
            client.SendFeedback(text);
            client.Tick();

            string sent = (string)LastSent()["text"];
            Assert.That(sent, Is.EqualTo(new string('a', FeedbackRules.MaxTextLength - 1)), "the pair is not split");
            Assert.That(log.Warnings, Has.Some.Contains("sent cut"));
        }

        /* Scenario P4. */
        [Test]
        public void AnUnknownCategoryIsLeftOutAndTheTextStillGoes()
        {
            HintDotClient client = Collecting(HintDotMode.Full);
            client.SendFeedback("Too hard", "crash", new Dictionary<string, object> { ["category"] = "bug" });
            client.Tick();

            Dictionary<string, object> message = LastSent();
            Assert.That(message["text"], Is.EqualTo("Too hard"));
            Assert.That(Props(message).ContainsKey("category"), Is.False, "nor the game's own category property");
            Assert.That(log.Warnings, Has.Some.Contains("'crash'"));
        }

        /* Scenario P4: each category of the server's list goes as given. */
        [TestCase(FeedbackRules.Bug)]
        [TestCase(FeedbackRules.Idea)]
        [TestCase(FeedbackRules.Other)]
        public void EachCategoryOfTheListGoesAsGiven(string category)
        {
            HintDotClient client = Collecting(HintDotMode.Full);
            client.SendFeedback("A message", category);
            client.Tick();

            Assert.That(Props(LastSent())["category"], Is.EqualTo(category));
            Assert.That(log.Warnings, Is.Empty);
        }

        /* Scenario P4: properties that break the rules are left out, the text still goes. */
        [Test]
        public void BadPropertiesAreLeftOutAndTheTextStillGoes()
        {
            HintDotClient client = Collecting(HintDotMode.Full);
            client.SendFeedback("Hi", FeedbackRules.Other, new Dictionary<string, object> { ["bad key"] = 1 });
            client.Tick();

            Dictionary<string, object> message = LastSent();
            Assert.That(message["text"], Is.EqualTo("Hi"));
            Assert.That(Props(message), Is.EqualTo(new Dictionary<string, object> { ["category"] = "other" }));
            Assert.That(log.Warnings, Has.Some.Contains("without its properties"));
        }

        /* Scenario P5. */
        [Test]
        public void TheLogGoesOnlyWhenThePlayerAttachesIt()
        {
            HintDotClient client = Collecting(HintDotMode.Full);
            for (int i = 0; i < 200; i++)
            {
                client.AddLogLine("line " + i + " of the game's log, padded to make it longer");
            }

            client.AddLogLine(@"Saving to C:\Users\Jane Doe\AppData\LocalLow\Studio\Game\save1.dat");
            client.SendFeedback("Without details");
            client.SendFeedback("With details", attachDetails: true);
            client.Tick();

            List<Dictionary<string, object>> messages = transport.Events(1)
                .Where(e => (string)e["name"] == FeedbackRules.EventName).ToList();
            Assert.That(messages[0].ContainsKey("log"), Is.False);
            string attached = (string)messages[1]["log"];
            Assert.That(attached.Length, Is.LessThanOrEqualTo(LogTail.MaxLength));
            Assert.That(attached, Does.EndWith("Saving to save1.dat"), "the newest kept, the path cut to its file name");
            Assert.That(attached, Does.Not.Contain("Jane"));
            Assert.That(attached, Does.Not.Contain("line 0 "), "the oldest dropped");
        }

        /* Scenario P6. */
        [Test]
        public void MoreThanFiveMessagesAMinuteAreDropped()
        {
            HintDotClient client = Collecting(HintDotMode.Full);
            for (int i = 0; i < FeedbackRules.MaxPerMinute + 2; i++)
            {
                client.SendFeedback("message " + i);
                clock.Advance(TimeSpan.FromSeconds(5));
            }

            Assert.That(Queued(client).Count(e => (string)e["name"] == FeedbackRules.EventName),
                Is.EqualTo(FeedbackRules.MaxPerMinute));
            Assert.That(log.Warnings.Count(w => w.Contains("in a minute")), Is.EqualTo(1), "one warning");

            clock.Advance(TimeSpan.FromMinutes(1));
            client.SendFeedback("next minute");
            Assert.That(Queued(client).Count(e => (string)e["name"] == FeedbackRules.EventName),
                Is.EqualTo(FeedbackRules.MaxPerMinute + 1));
        }

        public enum NoConsent
        {
            BeforeTheAnswer,
            AfterANo,
            AfterAnOptOut,
        }

        private HintDotClient WithoutConsent(NoConsent how)
        {
            HintDotClient client = Client(HintDotMode.Full);
            client.Start();
            if (how == NoConsent.AfterANo)
            {
                client.SetConsent(true);
                client.SetConsent(false);
            }
            else if (how == NoConsent.AfterAnOptOut)
            {
                client.SetConsent(true);
                client.SetOptOut(true);
            }

            return client;
        }

        /* Scenario P7. */
        [TestCase(NoConsent.BeforeTheAnswer)]
        [TestCase(NoConsent.AfterANo)]
        [TestCase(NoConsent.AfterAnOptOut)]
        public void WithoutConsentAMessageGoesAloneAndNothingIsWritten(NoConsent how)
        {
            HintDotClient client = WithoutConsent(how);
            client.AddLogLine("a log line");
            client.SendFeedback("Crashes on start", FeedbackRules.Bug, new Dictionary<string, object> { ["level"] = 2 });
            client.Tick();

            Assert.That(transport.Requests, Has.Count.EqualTo(1), "sent at once");
            List<Dictionary<string, object>> events = transport.Events(0);
            Assert.That(events, Has.Count.EqualTo(1), "nothing else is collected because of it");
            Dictionary<string, object> message = events[0];
            Assert.That(message["text"], Is.EqualTo("Crashes on start"));
            Assert.That(Props(message), Is.EqualTo(new Dictionary<string, object> { ["level"] = 2L, ["category"] = "bug" }));
            foreach (string field in new[]
                     {
                         "install_id", "anon_id", "session_id", "seq", "session_num", "app_version", "platform",
                         "engine", "engine_version", "log",
                     })
            {
                Assert.That(message.ContainsKey(field), Is.False, field);
            }

            Assert.That(Queued(client), Is.Empty, "never in the queue on disk");
            if (how == NoConsent.BeforeTheAnswer)
            {
                Assert.That(Directory.Exists(client.Directory), Is.False, "nothing written at all");
            }
        }

        /* The server's answer to an accepted batch: it names the app's data epoch every time. */
        private static HttpResult Accepted()
        {
            return new HttpResult(202, null,
                "{\"success\":true,\"data\":{\"accepted\":1,\"rejected\":0,\"refused\":[],\"data_epoch\":1765000000000}}");
        }

        private string StateFile(HintDotClient client)
        {
            string path = Path.Combine(client.Directory, "state.json");
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }

        /* Scenario P7: the answer to a message sent without consent writes nothing, its data epoch included. */
        [TestCase(NoConsent.BeforeTheAnswer)]
        [TestCase(NoConsent.AfterANo)]
        [TestCase(NoConsent.AfterAnOptOut)]
        public void WithoutConsentTheAnswersDataEpochIsNotWritten(NoConsent how)
        {
            HintDotClient client = WithoutConsent(how);
            string before = StateFile(client);
            client.SendFeedback("Crashes on start");
            client.Tick();
            transport.Answer(Accepted());

            Assert.That(StateFile(client), Is.EqualTo(before), "state.json untouched");
            if (how == NoConsent.BeforeTheAnswer)
            {
                Assert.That(Directory.Exists(client.Directory), Is.False, "nothing written at all");
            }
        }

        /* Scenario P7: a batch answered after a "no" leaves no data epoch behind. */
        [Test]
        public void ABatchAnsweredAfterANoLeavesNoDataEpoch()
        {
            HintDotClient client = Client(HintDotMode.Full);
            client.Start();
            client.SetConsent(true);
            client.Tick();
            client.SetConsent(false);
            transport.Answer(Accepted());

            Assert.That(StateFile(client), Does.Not.Contain("data_epoch"));
        }

        /* Scenario P7: the player attaches the details. */
        [Test]
        public void WithoutConsentAttachedDetailsAddTheVersionPlatformEngineAndLog()
        {
            HintDotClient client = WithoutConsent(NoConsent.BeforeTheAnswer);
            client.AddLogLine("a log line");
            client.SendFeedback("Crashes on start", attachDetails: true);
            client.Tick();

            Dictionary<string, object> message = transport.Events(0).Single();
            Assert.That(message["app_version"], Is.EqualTo("1.0.0"));
            Assert.That(message["platform"], Is.EqualTo("windows"));
            Assert.That(message["engine"], Is.EqualTo("unity"));
            Assert.That(message["engine_version"], Is.EqualTo("6000.6.8f1"));
            Assert.That(message["log"], Is.EqualTo("a log line"));
            Assert.That(message.ContainsKey("install_id") || message.ContainsKey("session_id"), Is.False);
        }

        /* Scenario P7: a failed send is retried while the game runs. */
        [Test]
        public void WithoutConsentAFailedSendIsRetried()
        {
            HintDotClient client = WithoutConsent(NoConsent.BeforeTheAnswer);
            client.SendFeedback("Crashes on start");
            client.Tick();
            transport.Answer(new HttpResult(0));

            clock.Advance(TimeSpan.FromHours(1));
            client.Tick();
            Assert.That(transport.Requests, Has.Count.EqualTo(2));
            Assert.That(transport.Events(1).Single()["event_id"], Is.EqualTo(transport.Events(0).Single()["event_id"]));
            transport.Answer(new HttpResult(202));

            clock.Advance(TimeSpan.FromHours(1));
            client.Tick();
            Assert.That(transport.Requests, Has.Count.EqualTo(2), "sent once it was taken");
            Assert.That(Directory.Exists(Path.Combine(client.Directory, "queue")), Is.False, "never on disk");
        }

        /* Scenario P8. */
        [TestCase(HintDotMode.Full, "install_id")]
        [TestCase(HintDotMode.Anonymous, "anon_id")]
        public void WithConsentOrAnonymousAMessageCarriesThePlayerAndTheSession(HintDotMode mode, string id)
        {
            HintDotClient client = Collecting(mode);
            client.SendFeedback("Nice game", FeedbackRules.Other);

            List<Dictionary<string, object>> events = Queued(client);
            Dictionary<string, object> message = events.Single(e => (string)e["name"] == FeedbackRules.EventName);
            Dictionary<string, object> start = transport.Events(0).First(e => (string)e["name"] == "session_start");
            Assert.That(message[id], Is.EqualTo(start[id]));
            Assert.That(message["session_id"], Is.EqualTo(start["session_id"]));
            Assert.That(message["app_version"], Is.EqualTo("1.0.0"));
        }

        /* Scenario P9. */
        [Test]
        public void AMessageTakesTheSessionsNextNumber()
        {
            HintDotClient client = Client(HintDotMode.Full);
            client.Start();
            client.SetConsent(true);
            client.SendFeedback("First");
            client.Track("after");

            List<Dictionary<string, object>> events = Queued(client);
            Assert.That(events.Select(e => e["name"]),
                Is.EqualTo(new[] { "session_start", "first_launch", FeedbackRules.EventName, "after" }));
            Assert.That(events.Select(e => e["seq"]), Is.EqualTo(new object[] { 0L, 1L, 2L, 3L }));
        }

        /* Scenario P7: a message the server refuses (4xx) or finds too large (413) is dropped, not tried for ever. */
        [TestCase(400, "rejected")]
        [TestCase(413, "larger than the server accepts")]
        public void WithoutConsentARefusedMessageIsDropped(int status, string warning)
        {
            HintDotClient client = WithoutConsent(NoConsent.BeforeTheAnswer);
            client.SendFeedback("Crashes on start");
            client.Tick();
            transport.Answer(new HttpResult(status));

            clock.Advance(TimeSpan.FromHours(1));
            client.Tick();
            Assert.That(transport.Requests, Has.Count.EqualTo(1), "not sent again");
            Assert.That(log.Warnings, Has.Some.Contains(warning));
        }

        /* Scenario P7: an unknown key stops sending, and the held message is not dropped for it. */
        [Test]
        public void WithoutConsentAnUnknownKeyStopsSendingAndKeepsTheMessage()
        {
            HintDotClient client = WithoutConsent(NoConsent.BeforeTheAnswer);
            client.SendFeedback("Crashes on start");
            client.Tick();
            transport.Answer(new HttpResult(401));

            clock.Advance(TimeSpan.FromHours(1));
            client.Tick();
            Assert.That(transport.Requests, Has.Count.EqualTo(1));
            Assert.That(client.Status().Sending.Stopped, Is.True);
            Assert.That(log.Warnings.Any(w => w.Contains("dropped")), Is.False);
        }

        /* Scenario P7: memory is capped, the oldest message goes first. */
        [Test]
        public void WithoutConsentMoreThanFiftyWaitingMessagesDropTheOldest()
        {
            HintDotClient client = WithoutConsent(NoConsent.BeforeTheAnswer);
            online = false;
            for (int i = 0; i <= Dispatcher.MaxHeld; i++)
            {
                client.SendFeedback("message " + i);
                clock.Advance(TimeSpan.FromSeconds(15));
            }

            Assert.That(log.Warnings.Count(w => w.Contains("oldest was dropped")), Is.EqualTo(1));
            online = true;
            transport.Deferred = false;
            for (int i = 0; i < Dispatcher.MaxHeld + 5; i++)
            {
                client.Tick();
            }

            List<string> texts = Enumerable.Range(0, transport.Requests.Count)
                .Select(i => (string)transport.Events(i).Single()["text"]).ToList();
            Assert.That(texts, Has.Count.EqualTo(Dispatcher.MaxHeld));
            Assert.That(texts.First(), Is.EqualTo("message 1"));
            Assert.That(texts.Last(), Is.EqualTo("message " + Dispatcher.MaxHeld));
        }

        /* Scenario P7: a message held before a yes goes first and alone, the yes's session after it. */
        [Test]
        public void AMessageHeldBeforeAYesGoesAloneBeforeTheQueue()
        {
            HintDotClient client = WithoutConsent(NoConsent.BeforeTheAnswer);
            online = false;
            client.SendFeedback("Written before the yes");
            client.SetConsent(true);
            online = true;
            transport.Deferred = false;
            client.Tick();
            client.Tick();

            Dictionary<string, object> held = transport.Events(0).Single();
            Assert.That(held["text"], Is.EqualTo("Written before the yes"));
            Assert.That(held.ContainsKey("install_id") || held.ContainsKey("session_id"), Is.False,
                "sent as it was written: without consent");
            Assert.That(transport.Events(1).Select(e => e["name"]), Does.Contain("session_start"));
        }

        /* Scenario P7: a "no" or an opt-out clears the queue, not a message the player asked to send. */
        [TestCase(NoConsent.AfterANo)]
        [TestCase(NoConsent.AfterAnOptOut)]
        public void AHeldMessageOutlivesALaterNoOrOptOut(NoConsent how)
        {
            HintDotClient client = Client(HintDotMode.Full);
            client.Start();
            online = false;
            client.SendFeedback("Written before the answer");
            client.SetConsent(true);
            if (how == NoConsent.AfterANo)
            {
                client.SetConsent(false);
            }
            else
            {
                client.SetOptOut(true);
            }

            online = true;
            client.Tick();
            Assert.That(transport.Events(0).Single()["text"], Is.EqualTo("Written before the answer"));
        }

        /* Scenario P4: the category takes one of the 30 places. */
        [Test]
        public void ThirtyPropertiesFitWithoutACategoryButNotBesideOne()
        {
            HintDotClient client = Collecting(HintDotMode.Full);
            var full = new Dictionary<string, object>();
            for (int i = 0; i < EventRules.MaxProps; i++)
            {
                full["p" + i] = i;
            }

            client.SendFeedback("Without a category", null, full);
            client.SendFeedback("With a category", FeedbackRules.Bug, full);
            client.Tick();

            List<Dictionary<string, object>> messages = transport.Events(1)
                .Where(e => (string)e["name"] == FeedbackRules.EventName).ToList();
            Assert.That(Props(messages[0]), Has.Count.EqualTo(EventRules.MaxProps));
            Assert.That(Props(messages[1]), Is.EqualTo(new Dictionary<string, object> { ["category"] = "bug" }));
            Assert.That(log.Warnings, Has.Some.Contains("beside its category"));
        }

        /* Scenario P6: a clock set back does not keep the limit closed. */
        [Test]
        public void AClockSetBackForgetsTheMessagesAfterIt()
        {
            HintDotClient client = Collecting(HintDotMode.Full);
            for (int i = 0; i < FeedbackRules.MaxPerMinute; i++)
            {
                client.SendFeedback("message " + i);
            }

            clock.Advance(TimeSpan.FromHours(-1));
            client.SendFeedback("after the clock moved back");
            Assert.That(Queued(client).Count(e => (string)e["name"] == FeedbackRules.EventName),
                Is.EqualTo(FeedbackRules.MaxPerMinute + 1));
            Assert.That(log.Warnings.Any(w => w.Contains("in a minute")), Is.False);
        }

        /* Scenario P1: the queue's size cap never drops a message. */
        [Test]
        public void AFullQueueKeepsAMessage()
        {
            Assert.That(EventQueue.IsEssential(FeedbackRules.EventName), Is.True);
            string dir = Path.Combine(temp.Path, "queue");
            const string message = "{\"name\":\"feedback\",\"n\":0}";
            const string ordinary = "{\"name\":\"shop_open\",\"n\":1}";
            var queue = new EventQueue(dir, clock, log, message.Length + 1 + ordinary.Length + 1);
            queue.Append(message, true);
            queue.Append(ordinary, false);
            queue.Seal();
            clock.Advance(TimeSpan.FromSeconds(1));
            queue.Append("{\"name\":\"shop_open\",\"n\":2}", false);
            queue.Persist();

            Assert.That(QueueFiles.Read(dir).Select(e => e["n"]), Is.EqualTo(new object[] { 0L, 2L }),
                "the ordinary event made room, the message stayed");
        }

        /* A tracked event of the same name is an ordinary event: no text, so the server keeps it in the reports. */
        [Test]
        public void ATrackedFeedbackEventCarriesNoText()
        {
            HintDotClient client = Collecting(HintDotMode.Full);
            client.Track(FeedbackRules.EventName);

            Assert.That(Queued(client).Single(e => (string)e["name"] == FeedbackRules.EventName).ContainsKey("text"),
                Is.False);
        }

        /* Scenario P5: the buffer. */
        [Test]
        public void TheLogTailKeepsTheNewestLinesAndTheEndOfALongOne()
        {
            var tail = new LogTail();
            tail.Add(null);
            tail.Add("");
            tail.Add("old");
            tail.Add(new string('x', LogTail.MaxLength + 10) + "end");

            string text = tail.Text();
            Assert.That(text.Length, Is.EqualTo(LogTail.MaxLength));
            Assert.That(text, Does.EndWith("end"));
            Assert.That(text, Does.Not.Contain("old"));

            tail.Add("new");
            Assert.That(tail.Text(), Is.EqualTo("new"), "a full line and the next one do not fit together");

            tail.Clear();
            Assert.That(tail.Text(), Is.Empty);
        }
    }
}

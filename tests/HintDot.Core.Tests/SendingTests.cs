using System;
using System.IO;
using System.Linq;
using HintDotSdk.Core;
using NUnit.Framework;

namespace HintDotSdk.Core.Tests
{
    public class SendingTests
    {
        private TempDir temp;
        private FakeClock clock;
        private ListLog log;
        private FakeTransport transport;
        private EventQueue queue;
        private bool online;
        private Dispatcher dispatcher;

        [SetUp]
        public void SetUp()
        {
            temp = new TempDir();
            clock = new FakeClock();
            log = new ListLog();
            transport = new FakeTransport();
            online = true;
            queue = new EventQueue(Path.Combine(temp.Path, "queue"), clock, log);
            dispatcher = Dispatcher(false);
        }

        private Dispatcher Dispatcher(bool verbose, TimeSpan? interval = null)
        {
            return new Dispatcher(queue, transport, clock, () => online, log, new Random(1), new DispatcherSettings
            {
                Url = "http://localhost:8080/v1/events",
                ApiKey = "key",
                Sdk = "unity/0.1.0",
                Interval = interval ?? TimeSpan.FromSeconds(30),
                Verbose = verbose,
            });
        }

        [TearDown]
        public void TearDown()
        {
            temp.Dispose();
        }

        private void Queue(int n)
        {
            queue.Append("{\"event_id\":\"id-" + n + "\",\"name\":\"e\"}", false);
        }

        [TestCase(200, SendAction.Delete)]
        [TestCase(202, SendAction.Delete)]
        [TestCase(401, SendAction.Stop)]
        [TestCase(413, SendAction.Split)]
        [TestCase(0, SendAction.Retry)]
        [TestCase(408, SendAction.Retry)]
        [TestCase(429, SendAction.Retry)]
        [TestCase(500, SendAction.Retry)]
        [TestCase(503, SendAction.Retry)]
        [TestCase(400, SendAction.Drop)]
        [TestCase(403, SendAction.Drop)]
        [TestCase(404, SendAction.Drop)]
        public void EachStatusHasOneAnswer(int status, SendAction expected)
        {
            Assert.That(SendPolicy.Decide(new HttpResult(status), 1, new Random(1)).Action, Is.EqualTo(expected));
        }

        [Test]
        public void BackoffDoublesFromThirtySecondsToFifteenMinutesWithJitter()
        {
            var random = new Random(7);
            double[] expected = { 30, 60, 120, 240, 480, 900, 900, 900 };
            for (int failures = 1; failures <= expected.Length; failures++)
            {
                double seconds = SendPolicy.Backoff(failures, random).TotalSeconds;
                Assert.That(seconds, Is.InRange(expected[failures - 1] * 0.8, Math.Min(expected[failures - 1] * 1.2, 900)),
                    "after " + failures + " failure(s)");
            }

            Assert.That(SendPolicy.Backoff(1000, random), Is.LessThanOrEqualTo(SendPolicy.MaxBackoff));
        }

        [Test]
        public void ALongerRetryAfterWins()
        {
            SendDecision decision = SendPolicy.Decide(new HttpResult(429, TimeSpan.FromMinutes(5)), 1, new Random(1));

            Assert.That(decision.Delay, Is.EqualTo(TimeSpan.FromMinutes(5)));
        }

        [Test]
        public void AStoredBatchIsDeletedAndTheBacklogDrainsOneRequestAtATime()
        {
            Queue(1);
            queue.Seal();
            clock.Advance(TimeSpan.FromSeconds(1));
            Queue(2);
            transport.Deferred = true;

            dispatcher.Tick();
            dispatcher.Tick();
            Assert.That(transport.Requests, Has.Count.EqualTo(1), "one request in flight at a time");
            Assert.That(transport.Events(0).Single()["event_id"], Is.EqualTo("id-1"), "oldest first");

            transport.Answer(new HttpResult(202));
            dispatcher.Tick();
            Assert.That(transport.Requests, Has.Count.EqualTo(2), "the next batch goes without waiting the interval");
            Assert.That(transport.Events(1).Single()["event_id"], Is.EqualTo("id-2"));
            transport.Answer(new HttpResult(202));

            Assert.That(queue.Oldest(), Is.Null);
        }

        [Test]
        public void TheEnvelopeIsBuiltAtEachAttemptWithThatAttemptsDeviceTime()
        {
            Queue(1);
            transport.Results.Enqueue(new HttpResult(503));
            DateTime firstAttempt = clock.UtcNow;
            dispatcher.Tick();

            clock.Advance(TimeSpan.FromMinutes(1));
            DateTime secondAttempt = clock.UtcNow;
            dispatcher.Tick();

            Assert.That(transport.Requests, Has.Count.EqualTo(2));
            Assert.That(transport.Body(0)["sent_at"], Is.EqualTo(HintDotEvent.Iso(firstAttempt)));
            Assert.That(transport.Body(1)["sent_at"], Is.EqualTo(HintDotEvent.Iso(secondAttempt)));
            Assert.That(transport.Events(1).Single()["event_id"], Is.EqualTo("id-1"), "the same event, so the server drops a repeat");
            Assert.That(transport.Body(1)["api_key"], Is.EqualTo("key"));
            Assert.That(transport.Body(1)["sdk"], Is.EqualTo("unity/0.1.0"));
            Assert.That(transport.Body(1).ContainsKey("debug"), Is.False, "builds are kept apart by key, not by a flag");
            Assert.That(transport.Requests[1].Url, Is.EqualTo("http://localhost:8080/v1/events"));
        }

        [Test]
        public void AFailureBacksOffAndFlushDoesNotCutTheBackoffShort()
        {
            Queue(1);
            transport.Results.Enqueue(new HttpResult(0));
            dispatcher.Tick();

            clock.Advance(TimeSpan.FromSeconds(20));
            dispatcher.Flush();
            dispatcher.Tick();
            Assert.That(transport.Requests, Has.Count.EqualTo(1), "inside the first backoff (at least 24 s)");

            clock.Advance(TimeSpan.FromSeconds(20));
            dispatcher.Tick();
            Assert.That(transport.Requests, Has.Count.EqualTo(2));
            Assert.That(queue.Oldest(), Is.Null, "the second attempt was answered 202");
        }

        /* Scenario N14: a flush during a request is not dropped by the answer's interval. */
        [Test]
        public void AFlushDuringARequestSendsRightAfterTheAnswer()
        {
            transport.Deferred = true;
            Queue(1);
            dispatcher.Tick();
            Queue(2);
            dispatcher.Flush();
            dispatcher.Tick();
            Assert.That(transport.Requests, Has.Count.EqualTo(1), "one request at a time");

            transport.Answer(new HttpResult(202));
            dispatcher.Tick();

            Assert.That(transport.Requests, Has.Count.EqualTo(2), "not 30 s after the answer");
            Assert.That(transport.Events(1).Select(e => (string)e["event_id"]), Is.EqualTo(new[] { "id-2" }));
        }

        /* Scenario N14: a flush during a backoff sends when the backoff ends, not at the longer interval. */
        [Test]
        public void AFlushDuringABackoffSendsWhenTheBackoffEnds()
        {
            dispatcher = Dispatcher(false, TimeSpan.FromMinutes(10));
            Queue(1);
            transport.Results.Enqueue(new HttpResult(0));
            dispatcher.Tick();
            dispatcher.Flush();
            DateTime retryAt = dispatcher.State.RetryAt.Value;

            clock.UtcNow = retryAt - TimeSpan.FromMilliseconds(1);
            dispatcher.Tick();
            Assert.That(transport.Requests, Has.Count.EqualTo(1), "the backoff holds");

            clock.UtcNow = retryAt;
            dispatcher.Tick();
            Assert.That(transport.Requests, Has.Count.EqualTo(2), "at the end of the backoff");
        }

        [Test]
        public void NothingIsTriedWhileOffline()
        {
            Queue(1);
            online = false;
            dispatcher.Tick();
            Assert.That(transport.Requests, Is.Empty);

            online = true;
            dispatcher.Tick();
            Assert.That(transport.Requests, Is.Empty, "the next look is after the interval");
            dispatcher.Flush();
            dispatcher.Tick();
            Assert.That(transport.Requests, Has.Count.EqualTo(1));
        }

        [Test]
        public void ARejectedBatchIsDroppedWithAWarning()
        {
            Queue(1);
            transport.Results.Enqueue(new HttpResult(400));

            dispatcher.Tick();

            Assert.That(queue.Oldest(), Is.Null);
            Assert.That(log.Warnings, Has.Some.Contains("HTTP 400"));
        }

        /* Scenario N11. */
        [Test]
        public void RefusedEventsInTheAnswerAreLoggedAndTheBatchIsDeleted()
        {
            queue.Append("{\"event_id\":\"a\",\"name\":\"level_start\"}", false);
            queue.Append("{\"event_id\":\"b\",\"name\":\"bad name\"}", false);
            transport.Results.Enqueue(new HttpResult(202, null,
                "{\"success\":true,\"data\":{\"accepted\":1,\"rejected\":1,"
                + "\"refused\":[{\"index\":1,\"reason\":\"bad_name\",\"field\":\"\"}]}}"));

            dispatcher.Tick();

            Assert.That(queue.Oldest(), Is.Null);
            Assert.That(log.Warnings, Has.Count.EqualTo(1));
            Assert.That(log.Warnings[0], Does.Contain("\"bad name\"").And.Contain("bad_name"));
        }

        /* Scenario N11. */
        [TestCase(null)]
        [TestCase("not json")]
        [TestCase("{\"success\":true,\"data\":{\"accepted\":1,\"rejected\":0}}")]
        public void AnAnswerWithoutRefusedEventsLogsNothing(string body)
        {
            Queue(1);
            transport.Results.Enqueue(new HttpResult(202, null, body));

            dispatcher.Tick();

            Assert.That(queue.Oldest(), Is.Null);
            Assert.That(log.Warnings, Is.Empty);
        }

        [Test]
        public void AnUnknownKeyStopsSendingButKeepsTheQueue()
        {
            Queue(1);
            transport.Results.Enqueue(new HttpResult(401));
            dispatcher.Tick();

            clock.Advance(TimeSpan.FromHours(1));
            dispatcher.Flush();
            dispatcher.Tick();

            Assert.That(dispatcher.Stopped, Is.True);
            Assert.That(transport.Requests, Has.Count.EqualTo(1));
            Assert.That(queue.Oldest(), Is.Not.Null);
        }

        [Test]
        public void ATooLargeBatchIsSentInHalves()
        {
            for (int i = 0; i < 4; i++)
            {
                Queue(i);
            }

            transport.Results.Enqueue(new HttpResult(413));
            dispatcher.Tick();
            dispatcher.Tick();
            dispatcher.Tick();

            Assert.That(transport.Requests, Has.Count.EqualTo(3));
            Assert.That(transport.Events(1).Select(e => e["event_id"]), Is.EqualTo(new[] { "id-0", "id-1" }));
            Assert.That(transport.Events(2).Select(e => e["event_id"]), Is.EqualTo(new[] { "id-2", "id-3" }));
            Assert.That(queue.Oldest(), Is.Null);
        }

        /* Scenario N12: a batch too large whose halves cannot be written stays, waits a backoff, and is split later. */
        [Test]
        public void ATooLargeBatchThatCannotBeSplitWaitsAndIsSplitLater()
        {
            for (int i = 0; i < 4; i++)
            {
                Queue(i);
            }

            queue.Seal();
            string queueDir = Path.Combine(temp.Path, "queue");
            string blocked = Path.Combine(queueDir, Path.GetFileNameWithoutExtension(queue.Oldest().Name) + "-b.ndjson");
            Directory.CreateDirectory(blocked);
            transport.Results.Enqueue(new HttpResult(413));
            transport.Results.Enqueue(new HttpResult(413));

            Assert.DoesNotThrow(() => dispatcher.Tick());
            Assert.That(queue.Oldest().Lines, Has.Count.EqualTo(4), "the batch is kept whole");
            Assert.That(QueueFiles.Sealed(queueDir), Has.Length.EqualTo(1), "and no half beside it");

            dispatcher.Flush();
            dispatcher.Tick();
            Assert.That(transport.Requests, Has.Count.EqualTo(1), "a pause before the next attempt, a flush included");

            Directory.Delete(blocked);
            clock.Advance(SendPolicy.MaxBackoff);
            dispatcher.Tick();
            dispatcher.Tick();
            dispatcher.Tick();

            Assert.That(transport.Requests, Has.Count.EqualTo(4));
            Assert.That(transport.Events(1), Has.Count.EqualTo(4), "sent whole again, split at its 413");
            Assert.That(transport.Events(2).Select(e => e["event_id"]), Is.EqualTo(new[] { "id-0", "id-1" }));
            Assert.That(transport.Events(3).Select(e => e["event_id"]), Is.EqualTo(new[] { "id-2", "id-3" }));
            Assert.That(queue.Oldest(), Is.Null);
        }

        [Test]
        public void ATooLargeSingleEventIsDropped()
        {
            Queue(1);
            transport.Results.Enqueue(new HttpResult(413));

            dispatcher.Tick();

            Assert.That(queue.Oldest(), Is.Null);
            Assert.That(log.Warnings, Has.Some.Contains("413"));
        }

        /* Scenario D1. */
        [Test]
        public void TheVerboseLogSaysOfflineOnce()
        {
            dispatcher = Dispatcher(true);
            Queue(1);
            online = false;
            for (int i = 0; i < 3; i++)
            {
                dispatcher.Flush();
                dispatcher.Tick();
            }

            Assert.That(log.Infos, Is.EqualTo(new[] { "The device is offline: sending waits for the network." }));

            online = true;
            transport.Results.Enqueue(new HttpResult(0));
            dispatcher.Flush();
            dispatcher.Tick();
            Assert.That(log.Infos[1], Does.StartWith("Sending 1 event(s) failed: no answer from http://localhost:8080. Next try in "));

            online = false;
            clock.Advance(SendPolicy.MaxBackoff);
            dispatcher.Tick();
            Assert.That(log.Infos, Has.Count.EqualTo(3), "offline again after a time online");
        }

        /* Scenario D2. */
        [Test]
        public void TheStatusTellsTheLastAnswerAndTheNextTry()
        {
            Assert.That(dispatcher.State.LastStatus, Is.Null);
            Assert.That(dispatcher.State.LastAnswerAt, Is.Null);

            Queue(1);
            transport.Results.Enqueue(new HttpResult(503));
            dispatcher.Tick();
            DateTime failedAt = clock.UtcNow;

            SendState failed = dispatcher.State;
            Assert.That(failed.LastStatus, Is.EqualTo(503));
            Assert.That(failed.LastAnswerAt, Is.EqualTo(failedAt));
            Assert.That(failed.RetryAt, Is.GreaterThan(failedAt));

            clock.Advance(SendPolicy.MaxBackoff);
            Assert.That(dispatcher.State.RetryAt, Is.Null, "the backoff is over");
            dispatcher.Tick();

            SendState sent = dispatcher.State;
            Assert.That(sent.LastStatus, Is.EqualTo(202));
            Assert.That(sent.LastAnswerAt, Is.EqualTo(clock.UtcNow));
            Assert.That(sent.RetryAt, Is.Null);
            Assert.That(sent.Stopped, Is.False);
        }

        /* Scenario D2. */
        [Test]
        public void TheStatusTellsAStoppedKey()
        {
            Queue(1);
            transport.Results.Enqueue(new HttpResult(401));
            dispatcher.Tick();

            Assert.That(dispatcher.State.Stopped, Is.True);
            Assert.That(dispatcher.State.LastStatus, Is.EqualTo(401));
        }

        private static string[] Ids(FakeTransport sent, int request)
        {
            return sent.Events(request).Select(e => (string)e["event_id"]).ToArray();
        }

        /* Scenario N15. */
        [Test]
        public void AQuitSendsTheQueueAndDeletesWhatWasStored()
        {
            for (int i = 0; i < EventQueue.MaxEventsPerFile + 20; i++)
            {
                Queue(i);
            }

            dispatcher.Hold("{\"event_id\":\"held\",\"name\":\"feedback\"}");
            var quit = new FakeTransport();
            dispatcher.SendOnQuit(quit, TimeSpan.FromSeconds(2));

            Assert.That(transport.Requests, Is.Empty, "the regular transport is not used");
            Assert.That(quit.Requests, Has.Count.EqualTo(3));
            Assert.That(Ids(quit, 0), Has.Length.EqualTo(20), "the batch being filled first: it holds the session's end");
            Assert.That(Ids(quit, 1), Is.EqualTo(new[] { "held" }), "then the held event, which lives in memory only");
            Assert.That(Ids(quit, 2), Has.Length.EqualTo(EventQueue.MaxEventsPerFile));
            Assert.That(Ids(quit, 2)[0], Is.EqualTo("id-0"), "then the others");
            Assert.That(queue.Count(), Is.Zero, "each stored batch is deleted");
        }

        /* Scenario N15. */
        [Test]
        public void AQuitSendsTheNewestBatchOnceThenTheOldest()
        {
            for (int i = 0; i < 2 * EventQueue.MaxEventsPerFile + 20; i++)
            {
                Queue(i);
            }

            var quit = new FakeTransport();
            dispatcher.SendOnQuit(quit, TimeSpan.FromSeconds(2));

            Assert.That(quit.Requests, Has.Count.EqualTo(3));
            Assert.That(Ids(quit, 0)[0], Is.EqualTo("id-200"), "the batch sealed at the quit first");
            Assert.That(Ids(quit, 1)[0], Is.EqualTo("id-0"), "then the oldest, not the next newest");
            Assert.That(Ids(quit, 2)[0], Is.EqualTo("id-100"));
        }

        /* Scenario N16. */
        [Test]
        public void AQuitWithoutConsentSendsOnlyTheHeldMessages()
        {
            Queue(1);
            dispatcher.Hold("{\"event_id\":\"held\",\"name\":\"feedback\"}");
            var quit = new FakeTransport();

            dispatcher.SendOnQuit(quit, TimeSpan.FromSeconds(2), heldOnly: true);

            Assert.That(quit.Requests, Has.Count.EqualTo(1));
            Assert.That(Ids(quit, 0), Is.EqualTo(new[] { "held" }));
            Assert.That(queue.Count(), Is.EqualTo(1), "the queue is left alone");

            var none = new FakeTransport { Deferred = true };
            var watch = System.Diagnostics.Stopwatch.StartNew();
            dispatcher.SendOnQuit(none, TimeSpan.FromSeconds(2), heldOnly: true);
            Assert.That(none.Requests, Is.Empty, "nothing held: nothing sent");
            Assert.That(watch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(1)), "nothing to wait for");
        }

        /* Scenario N15. */
        [Test]
        public void AQuitWaitsNoLongerThanTheBound()
        {
            for (int i = 0; i < EventQueue.MaxEventsPerFile + 20; i++)
            {
                Queue(i);
            }

            var quit = new FakeTransport { Deferred = true };
            var watch = System.Diagnostics.Stopwatch.StartNew();
            dispatcher.SendOnQuit(quit, TimeSpan.FromMilliseconds(200));
            watch.Stop();

            Assert.That(watch.Elapsed, Is.GreaterThanOrEqualTo(TimeSpan.FromMilliseconds(150)), "it waited");
            Assert.That(watch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(1.5)), "no longer than the bound");
            Assert.That(quit.Requests, Has.Count.EqualTo(1), "no further batch after the bound");
            Assert.That(queue.Count(), Is.EqualTo(EventQueue.MaxEventsPerFile + 20), "everything stays on disk");

            quit.Answer(new HttpResult(202));
            Assert.That(queue.Count(), Is.EqualTo(EventQueue.MaxEventsPerFile),
                "an answer after the bound still deletes its batch, the newest");
        }

        /* The address in the log shows a forgotten port, and never a password. */
        [TestCase(0, "http://192.0.2.10/v1/events", "no answer from http://192.0.2.10")]
        [TestCase(0, "http://me:secret@host:8080/v1/events", "no answer from http://host:8080")]
        [TestCase(503, "http://host/v1/events", "HTTP 503")]
        public void AFailureNamesTheServer(int status, string url, string expected)
        {
            Assert.That(SendPolicy.Failure(status, url), Is.EqualTo(expected));
        }

        /* Scenario N15. */
        [TestCase(0, "A quit's send went without waiting for its answer: the next launch sends the rest.")]
        [TestCase(200, "A quit's send got no answer within 200 ms: the next launch sends the rest.")]
        public void TheVerboseLogSaysWhetherAQuitWaited(int waitMs, string expected)
        {
            dispatcher = Dispatcher(true);
            Queue(1);

            dispatcher.SendOnQuit(new FakeTransport { Deferred = true }, TimeSpan.FromMilliseconds(waitMs));

            Assert.That(log.Infos, Is.EqualTo(new[] { expected }));
        }

        /* Scenario N15. */
        [TestCase(202, "Sent 1 event(s) on quit: HTTP 202.")]
        [TestCase(503, "Sending 1 event(s) on quit failed (HTTP 503): the next launch sends them.")]
        public void TheVerboseLogSaysHowAQuitsSendEnded(int status, string expected)
        {
            dispatcher = Dispatcher(true);
            Queue(1);
            var quit = new FakeTransport();
            quit.Results.Enqueue(new HttpResult(status));

            dispatcher.SendOnQuit(quit, TimeSpan.FromSeconds(2));

            Assert.That(log.Infos, Is.EqualTo(new[] { expected }));
        }

        /* Scenario N15. */
        [Test]
        public void AQuitSkipsTheBatchOnTheWire()
        {
            transport.Deferred = true;
            Queue(1);
            dispatcher.Flush();
            dispatcher.Tick();
            Assert.That(transport.Requests, Has.Count.EqualTo(1));

            Queue(2);
            var quit = new FakeTransport();
            dispatcher.SendOnQuit(quit, TimeSpan.FromSeconds(2));

            Assert.That(quit.Requests, Has.Count.EqualTo(1));
            Assert.That(Ids(quit, 0), Is.EqualTo(new[] { "id-2" }), "the batch on the wire is not sent twice");
            Assert.That(queue.Count(), Is.EqualTo(1), "the batch on the wire waits for its own answer");
        }

        /* Scenario N15. */
        [Test]
        public void AFailedQuitSendKeepsTheBatchAndStops()
        {
            for (int i = 0; i < EventQueue.MaxEventsPerFile + 20; i++)
            {
                Queue(i);
            }

            var quit = new FakeTransport();
            quit.Results.Enqueue(new HttpResult(503));
            dispatcher.SendOnQuit(quit, TimeSpan.FromSeconds(2));

            Assert.That(quit.Requests, Has.Count.EqualTo(1), "no further batch after a failure");
            Assert.That(queue.Count(), Is.EqualTo(EventQueue.MaxEventsPerFile + 20));
        }

        /* Scenario N16. */
        [TestCase("offline")]
        [TestCase("backoff")]
        [TestCase("stopped")]
        public void AQuitOfflineDuringABackoffOrAfterA401SendsNothing(string why)
        {
            Queue(1);
            if (why == "offline")
            {
                online = false;
            }
            else
            {
                transport.Results.Enqueue(new HttpResult(why == "backoff" ? 503 : 401));
                dispatcher.Tick();
            }

            Queue(2);
            var quit = new FakeTransport { Deferred = true };
            var watch = System.Diagnostics.Stopwatch.StartNew();
            dispatcher.SendOnQuit(quit, TimeSpan.FromSeconds(2));
            watch.Stop();

            Assert.That(quit.Requests, Is.Empty);
            Assert.That(watch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(1)), "nothing to wait for");
        }
    }
}

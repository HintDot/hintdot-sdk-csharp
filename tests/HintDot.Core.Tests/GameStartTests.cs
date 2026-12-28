using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using HintDotSdk.Core;
using NUnit.Framework;

namespace HintDotSdk.Core.Tests
{
    public class GameStartTests
    {
        private TempDir temp;
        private FakeClock clock;
        private ListLog log;
        private FakeTransport transport;

        [SetUp]
        public void SetUp()
        {
            temp = new TempDir();
            clock = new FakeClock();
            log = new ListLog();
            transport = new FakeTransport { Deferred = true };
        }

        [TearDown]
        public void TearDown()
        {
            temp.Dispose();
        }

        private HintDotClient Client(HintDotMode mode = HintDotMode.Anonymous, string build = null, bool collectStartup = true)
        {
            return TestClients.Create(temp, clock, log, transport, mode, build: build, collectStartup: collectStartup);
        }

        private static List<Dictionary<string, object>> Queued(HintDotClient client)
        {
            client.Queue.Persist();
            return QueueFiles.Read(Path.Combine(client.Directory, "queue"));
        }

        /* The start_ properties of the last session_end, as "key=value" in the order of the keys. */
        private static string LastStart(HintDotClient client)
        {
            var props = (Dictionary<string, object>)Queued(client).Last(e => (string)e["name"] == "session_end")["props"];
            return string.Join(" ", props.Where(p => p.Key.StartsWith("start_")).OrderBy(p => p.Key, StringComparer.Ordinal)
                .Select(p => p.Key + "=" + p.Value));
        }

        /* A launch of `build` that reaches both marks and quits. */
        private string Launch(string build)
        {
            HintDotClient client = Client(build: build);
            client.Start();
            client.FirstFrame(2000);
            client.GameReady(5000);
            client.Quit();
            return LastStart(client);
        }

        private static string StateOf(HintDotClient client)
        {
            return File.ReadAllText(Path.Combine(client.Directory, "state.json"));
        }

        /* Scenarios B1, B2 and B8: both times, the first calls only, and the first launch of a build only once. */
        [Test]
        public void SessionEndCarriesTheFirstMarksAndTheFirstLaunch()
        {
            HintDotClient client = Client();
            client.Start();
            client.FirstFrame(2000);
            client.FirstFrame(9000);
            client.GameReady(5000);
            client.GameReady(60000);
            client.Quit();
            Assert.That(LastStart(client), Is.EqualTo("start_first=1 start_ms=2000 start_ready_ms=5000 start_stage=3"));
            Assert.That(log.Warnings, Is.Empty, "a second call is no mistake");

            Assert.That(Launch(null), Is.EqualTo("start_ms=2000 start_ready_ms=5000 start_stage=3"));
        }

        /* Scenario B8: an update is a first launch again. */
        [Test]
        public void AnotherBuildIsAFirstLaunchAgain()
        {
            Assert.That(Launch("a"), Does.Contain("start_first=1"));
            Assert.That(Launch("a"), Does.Not.Contain("start_first"));
            Assert.That(Launch("b"), Does.Contain("start_first=1"));
        }

        /* Scenario B8: the launch after one that crashed while loading is not the first. The crashed one is. */
        [Test]
        public void AFirstLaunchThatCrashedWhileLoadingIsTheFirstOne()
        {
            Client().Start();
            HintDotClient next = Client();
            next.Start();
            Assert.That(LastStart(next), Is.EqualTo("start_first=1 start_stage=1"));
            next.Quit();
            Assert.That(LastStart(next), Is.EqualTo("start_stage=1"));
        }

        /* Scenario B9: an unnamed build neither is a first launch nor hides the next one's. */
        [Test]
        public void AnUnnamedBuildIsNoFirstLaunch()
        {
            Launch("a");
            Assert.That(Launch(""), Does.Not.Contain("start_first"));
            Assert.That(Launch("a"), Does.Not.Contain("start_first"));
        }

        /* Scenario B3: ready before the first frame stays the furthest stage, and the frame is still timed. */
        [Test]
        public void TheStageNeverGoesBack()
        {
            Launch(null);
            HintDotClient client = Client();
            client.Start();
            client.GameReady(1500);
            client.FirstFrame(2000);
            client.Quit();

            Assert.That(LastStart(client), Is.EqualTo("start_ms=2000 start_ready_ms=1500 start_stage=3"));
        }

        /* Scenario B4. */
        [Test]
        public void AQuitWhileLoadingSendsTheStageReached()
        {
            Launch(null);
            HintDotClient early = Client();
            early.Start();
            early.Quit();
            Assert.That(LastStart(early), Is.EqualTo("start_stage=1"));

            HintDotClient later = Client();
            later.Start();
            later.FirstFrame(2000);
            later.Quit();
            Assert.That(LastStart(later), Is.EqualTo("start_ms=2000 start_stage=2"));
        }

        /* Scenarios B5 and B6: a crash right after a mark loses nothing, and the next launch keeps its own start. */
        [Test]
        public void ARecoveredSessionSendsItsOwnStart()
        {
            Launch(null);
            HintDotClient killed = Client();
            killed.Start();
            killed.FirstFrame(2000);
            killed.GameReady(5000);

            HintDotClient next = Client();
            next.Start();
            Assert.That(LastStart(next), Is.EqualTo("start_ms=2000 start_ready_ms=5000 start_stage=3"));
            next.FirstFrame(700);
            next.Quit();
            Assert.That(LastStart(next), Is.EqualTo("start_ms=700 start_stage=2"));
        }

        /* Scenario B7: a session after the inactivity timeout is no start. */
        [Test]
        public void ALaterSessionOfTheProcessCarriesNoStart()
        {
            HintDotClient client = Client();
            client.Start();
            client.FirstFrame(2000);
            client.OnFocus(false);
            clock.Advance(TimeSpan.FromMinutes(31));
            client.OnFocus(true);
            Assert.That(LastStart(client), Does.Contain("start_ms=2000"));

            client.GameReady(2000000);
            client.Quit();
            Assert.That(LastStart(client), Is.Empty);
        }

        /* Scenario B7: the same after the app's data was deleted on the server. */
        [Test]
        public void ASessionAfterTheDataWasDeletedCarriesNoStart()
        {
            HintDotClient client = Client();
            client.Start();
            client.Tick();
            Assert.That(transport.Requests, Is.Not.Empty);
            transport.Answer(new HttpResult(202, null, "{\"success\":true,\"data\":{\"accepted\":1,\"rejected\":0,\"refused\":[],\"data_epoch\":1}}"));
            client.Track("shop_opened");
            client.Flush();
            client.Tick();
            transport.Answer(new HttpResult(409, null, "{\"success\":false,\"code\":\"DATA_EPOCH_CHANGED\",\"args\":{\"dataEpoch\":2},\"data\":null}"));
            client.Tick();
            client.FirstFrame(2000);
            client.Quit();

            Assert.That(LastStart(client), Is.Empty);
        }

        /* Scenario B10. */
        [TestCase(0L)]
        [TestCase(-5L)]
        [TestCase(600001L)]
        public void ATimeOutOfRangeIsNotSentAndTheStageIs(long ms)
        {
            Launch(null);
            HintDotClient client = Client();
            client.Start();
            client.FirstFrame(2000);
            client.GameReady(ms);
            client.Quit();

            Assert.That(LastStart(client), Is.EqualTo("start_ms=2000 start_stage=3"));
        }

        /* Scenario B11. */
        [Test]
        public void WithoutTheProcessStartOnlyTheStageAndTheFirstLaunchGo()
        {
            HintDotClient client = Client();
            client.Start();
            client.FirstFrame(null);
            client.GameReady(null);
            client.FirstFrame(2000);
            client.Quit();

            Assert.That(LastStart(client), Is.EqualTo("start_first=1 start_stage=3"));
        }

        /* Scenario B12: nothing in the process of the yes, everything in the next one. */
        [Test]
        public void TheProcessOfTheYesSendsNoStart()
        {
            HintDotClient client = Client(HintDotMode.Full);
            client.Start();
            client.FirstFrame(2000);
            client.SetConsent(true);
            client.GameReady(5000);
            client.Quit();
            Assert.That(LastStart(client), Is.Empty);

            HintDotClient next = Client(HintDotMode.Full);
            next.Start();
            next.FirstFrame(2000);
            next.Quit();
            Assert.That(LastStart(next), Is.EqualTo("start_ms=2000 start_stage=2"));
        }

        /* Scenario B13. */
        [Test]
        public void AnOptOutDeletesTheStart()
        {
            HintDotClient client = Client();
            client.Start();
            client.FirstFrame(2000);
            Assert.That(StateOf(client), Does.Contain("first_frame_ms"));

            client.SetOptOut(true);
            Assert.That(StateOf(client), Does.Not.Contain("first_frame_ms"));
            client.SetOptOut(false);
            client.GameReady(5000);
            client.Quit();
            Assert.That(LastStart(client), Is.Empty);
        }

        /* Scenario B13: a no after a yes. */
        [Test]
        public void ANoDeletesTheStart()
        {
            HintDotClient first = Client(HintDotMode.Full);
            first.Start();
            first.SetConsent(true);
            first.Quit();

            HintDotClient client = Client(HintDotMode.Full);
            client.Start();
            client.FirstFrame(2000);
            client.SetConsent(false);
            Assert.That(StateOf(client), Does.Not.Contain("first_frame_ms"));
            client.SetConsent(true);
            client.GameReady(5000);
            client.Quit();
            Assert.That(LastStart(client), Is.Empty);
        }

        /* Scenario B14: off sends nothing and still remembers the build. */
        [Test]
        public void CollectStartupOffSendsNoStart()
        {
            HintDotClient client = Client(collectStartup: false);
            client.Start();
            client.FirstFrame(2000);
            client.GameReady(5000);
            Assert.That(StateOf(client), Does.Not.Contain("\"start\""));
            client.Quit();
            Assert.That(LastStart(client), Is.Empty);

            Assert.That(Launch(null), Does.Not.Contain("start_first"));
        }

        /* Scenario B15: the age goes on by the forward clock from the one reading of the system. */
        [Test]
        public void TheProcessAgeIsReadOnceAndCountedForward()
        {
            long forward = 50;
            var age = new ProcessAge(300, () => forward);
            Assert.That(age.Ms, Is.EqualTo(300));
            forward += 1200;
            Assert.That(age.Ms, Is.EqualTo(1500));

            Assert.That(new ProcessAge(null).Ms, Is.Null);
            Assert.That(new ProcessAge(-1).Ms, Is.Null, "a clock set back since the process started");
            Assert.That(new ProcessAge(300).Ms, Is.InRange(300, 5000));
        }

        /* Scenario B19: Linux, with a program name that holds spaces and a bracket. */
        [Test]
        public void TheProcessAgeIsReadFromLinux()
        {
            const string stat = "4242 (My Game (x64)) S 1 4242 4242 0 -1 4194304 100 0 0 0 5 3 0 0 20 0 30 0 123450 1000 200 18446744073709551615";
            Assert.That(ProcessAge.FromLinux(stat, "1236.75 9000.10\n", 100), Is.EqualTo(2250));

            Assert.That(ProcessAge.FromLinux(stat, "1000.00 9000.10", 100), Is.Null, "started after now");
            Assert.That(ProcessAge.FromLinux("4242 (game) S 1", "1236.75 1", 100), Is.Null);
            Assert.That(ProcessAge.FromLinux("", "", 100), Is.Null);
            Assert.That(ProcessAge.FromLinux(null, null, 100), Is.Null);
        }

        /* Scenario B16. */
        [Test]
        public void MarksOutsideTheRunDoNothing()
        {
            HintDotClient client = Client();
            client.GameReady(1);
            client.FirstFrame(1);
            client.Start();
            client.Quit();
            client.GameReady(2);

            Assert.That(LastStart(client), Is.EqualTo("start_first=1 start_stage=1"));
        }

        /* Scenario B17: a session left by an older SDK, and one whose start is damaged. */
        [TestCase("")]
        [TestCase(",\"start\":{\"stage\":9}")]
        [TestCase(",\"start\":7")]
        public void ASessionWithoutAReadableStartIsRecoveredWithoutIt(string start)
        {
            HintDotClient client = Client();
            Directory.CreateDirectory(client.Directory);
            File.WriteAllText(Path.Combine(client.Directory, "state.json"),
                "{\"consent\":\"unknown\",\"session\":{\"id\":\"0199d3a0-0000-7000-8000-000000000001\","
                + "\"started_at\":\"2026-11-21T11:00:00.000Z\",\"last_activity\":\"2026-11-21T11:10:00.000Z\","
                + "\"engaged_ms\":600000,\"next_seq\":5" + start + "}}");
            client.Start();

            Assert.That(LastStart(client), Is.Empty);
        }
    }
}

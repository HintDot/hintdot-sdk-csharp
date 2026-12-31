using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using HintDotSdk.Core;
using NUnit.Framework;

namespace HintDotSdk.Core.Tests
{
    public class HintDotClientTests
    {
        /* A consumer of the released filter can still ask whether to send an error or a log line. */
        [Test]
        public void ReleasedFilterSignaturesStillAdmitEachKeyOnce()
        {
            var filter = new ErrorFilter();
            Assert.That(filter.Admit("Fault", "first", null), Is.True);
            Assert.That(filter.Admit("Fault", "first", null), Is.False);
            Assert.That(filter.AdmitLogged("Log", "second"), Is.True);
            Assert.That(filter.AdmitLogged("Log", "second"), Is.False);
        }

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

        private HintDotClient Client(HintDotMode mode, string version = "1.0.0", Func<bool> isOnline = null,
            string build = null, string crashFolder = null, bool watchHangs = false, bool verbose = false,
            bool collectFps = true, HintDotReportLevel level = HintDotReportLevel.Warnings,
            FakeTransport quitTransport = null, Func<string, EventQueue> makeQueue = null)
        {
            return TestClients.Create(temp, clock, log, transport, mode, version, isOnline, build, crashFolder,
                watchHangs, verbose, collectFps, level, quitTransport, makeQueue);
        }

        /* Queue files another process holds open: deleting and emptying them fails. */
        private readonly HashSet<string> blocked = new HashSet<string>(StringComparer.Ordinal);

        private void FailIfBlocked(string path)
        {
            if (blocked.Contains(Path.GetFileName(path)))
            {
                throw new IOException("The file is used by another process.");
            }
        }

        /* A queue whose files in `blocked` can be neither deleted nor emptied. */
        private Func<string, EventQueue> Blockable()
        {
            return folder => new EventQueue(folder, clock, log, EventQueue.DefaultMaxBytes,
                path =>
                {
                    FailIfBlocked(path);
                    File.Delete(path);
                },
                path =>
                {
                    FailIfBlocked(path);
                    File.WriteAllText(path, "");
                });
        }

        private List<Dictionary<string, object>> Queued(HintDotClient client)
        {
            client.Queue.Persist();
            return QueueFiles.Read(Path.Combine(client.Directory, "queue"));
        }

        private static List<string> Names(IEnumerable<Dictionary<string, object>> events)
        {
            return events.Select(e => (string)e["name"]).ToList();
        }

        private static Dictionary<string, object> Props(Dictionary<string, object> e)
        {
            return (Dictionary<string, object>)e["props"];
        }

        /* Scenario C1. */
        [Test]
        public void FullModeCollectsNothingBeforeTheYesAndTheSessionStartsAtIt()
        {
            HintDotClient client = Client(HintDotMode.Full);
            client.Start();
            client.Track("level_start");
            client.OnFocus(false);
            client.OnFocus(true);
            clock.Advance(TimeSpan.FromMinutes(2));
            client.Tick();

            Assert.That(client.Consent, Is.EqualTo(HintDotConsent.Unknown));
            Assert.That(Queued(client), Is.Empty, "nothing queued before the answer");
            Assert.That(client.Status().Queued, Is.Zero);
            Assert.That(transport.Requests, Is.Empty, "nothing sent");
            Assert.That(File.Exists(Path.Combine(client.Directory, "state.json")), Is.False, "nothing on disk");

            DateTime yes = clock.UtcNow;
            client.SetConsent(true);
            client.Track("level_complete");

            List<Dictionary<string, object>> events = Queued(client);
            Assert.That(Names(events), Is.EqualTo(new[] { "session_start", "first_launch", "level_complete" }),
                "nothing from before the answer");
            Assert.That(events[0]["client_timestamp"], Is.EqualTo(HintDotEvent.Iso(yes)), "the session starts at the yes");
            string installId = (string)events[0]["install_id"];
            Assert.That(Guid.TryParse(installId, out _), Is.True);
            Assert.That(events.Select(e => e["install_id"]), Is.All.EqualTo(installId));
            Assert.That(events.Any(e => e.ContainsKey("anon_id")), Is.False);
            Assert.That(events.Select(e => e["seq"]), Is.EqualTo(new object[] { 0L, 1L, 2L }));
            Assert.That(events.Select(e => e["session_id"]).Distinct().Count(), Is.EqualTo(1), "one session");
            Assert.That(events.Select(e => e["session_num"]), Is.All.EqualTo(1L), "on every event, not a property");
            Assert.That(events.Select(e => e["engine"]), Is.All.EqualTo("unity"));
            Assert.That(events.Select(e => e["engine_version"]), Is.All.EqualTo("6000.6.8f1"));
            Assert.That(Props(events[0]).ContainsKey("session_num"), Is.False);
            Assert.That(Props(events[0])["cpu"], Is.EqualTo("Ryzen"));
            Assert.That(events[0]["app_version"], Is.EqualTo("1.0.0"));
            Assert.That(events[0]["platform"], Is.EqualTo("windows"));
        }

        /* Scenario C1: the next launch keeps the id and counts its sessions. */
        [Test]
        public void AYesIsKeptByTheNextLaunch()
        {
            HintDotClient first = Client(HintDotMode.Full);
            first.Start();
            first.SetConsent(true);
            string installId = (string)Queued(first).Last()["install_id"];
            first.Quit();

            HintDotClient next = Client(HintDotMode.Full);
            next.Start();
            Dictionary<string, object> start = Queued(next).Last();
            Assert.That(start["name"], Is.EqualTo("session_start"));
            Assert.That(start["install_id"], Is.EqualTo(installId));
            Assert.That(start["session_num"], Is.EqualTo(2L));
            Assert.That(Names(Queued(next)).Count(n => n == "first_launch"), Is.EqualTo(1));
        }

        [Test]
        public void AnonymousModeCollectsAtOnceWithoutAnIdentifier()
        {
            HintDotClient client = Client(HintDotMode.Anonymous);
            client.Start();
            client.Track("level_start", new Dictionary<string, object> { ["level"] = "1" });

            List<Dictionary<string, object>> events = Queued(client);
            Assert.That(Names(events), Is.EqualTo(new[] { "session_start", "level_start" }), "no first_launch");
            Assert.That(events.Any(e => e.ContainsKey("install_id")), Is.False);
            Assert.That(events.Any(e => e.ContainsKey("session_num")), Is.False, "no count of an anonymous player's sessions");
            Assert.That(events.Select(e => e["engine"]), Is.All.EqualTo("unity"));
        }

        /* Scenario C7. */
        [Test]
        public void AnAnonymousIdLastsTheUtcWeekAndTheNextLaunchKeepsIt()
        {
            clock.UtcNow = new DateTime(2026, 11, 29, 23, 0, 0, DateTimeKind.Utc); /* a Sunday */
            HintDotClient first = Client(HintDotMode.Anonymous);
            first.Start();
            first.Track("level_start");
            string sunday = (string)Queued(first).Last()["anon_id"];
            Assert.That(Guid.TryParse(sunday, out _), Is.True);
            Assert.That(Queued(first).Select(e => e["anon_id"]), Is.All.EqualTo(sunday));
            first.Quit();

            HintDotClient next = Client(HintDotMode.Anonymous);
            next.Start();
            Assert.That(Queued(next).Last()["anon_id"], Is.EqualTo(sunday), "kept by the next launch");

            clock.Advance(TimeSpan.FromHours(1)); /* Monday 00:00 UTC */
            next.Track("level_complete");
            string monday = (string)Queued(next).Last()["anon_id"];
            Assert.That(monday, Is.Not.EqualTo(sunday), "a new week, a new id");

            clock.UtcNow = new DateTime(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc);
            next.Track("level_fail");
            Assert.That(Queued(next).Last()["anon_id"], Is.EqualTo(monday), "a clock set back keeps the current id");
        }

        /* Scenario C8. */
        [Test]
        public void AnOptOutDeletesTheAnonymousId()
        {
            HintDotClient client = Client(HintDotMode.Anonymous);
            client.Start();
            string before = (string)Queued(client).Last()["anon_id"];
            Assert.That(before, Is.Not.Null.And.Not.Empty);

            client.SetOptOut(true);
            Assert.That(File.ReadAllText(Path.Combine(client.Directory, "state.json")), Does.Not.Contain(before));
            client.SetOptOut(false);
            client.Track("a");
            Assert.That(Queued(client).Last()["anon_id"], Is.Not.EqualTo(before), "a new one, never the old one back");
        }

        /* Scenario C3. */
        [Test]
        public void AWithdrawalDeletesTheIdAndItsEventsAndStopsCollecting()
        {
            HintDotClient client = Client(HintDotMode.Full);
            client.Start();
            client.SetConsent(true);
            client.Track("level_start");
            client.Queue.Seal();

            client.SetConsent(false);
            client.Track("level_complete");
            clock.Advance(TimeSpan.FromMinutes(2));
            client.Tick();
            client.Quit();

            Assert.That(client.Queue.Count(), Is.Zero, "the queue went with the id, no session_end, nothing new");
            Assert.That(transport.Requests, Is.Empty);
            Assert.That(File.ReadAllText(Path.Combine(client.Directory, "state.json")), Does.Contain("\"denied\"")
                .And.Not.Contain("install_id\":\""));

            HintDotClient next = Client(HintDotMode.Full);
            next.Start();
            next.Track("level_start");
            next.Tick();
            Assert.That(next.Consent, Is.EqualTo(HintDotConsent.Denied));
            Assert.That(next.Queue.Count(), Is.Zero, "the next launch collects nothing either");
            Assert.That(transport.Requests, Is.Empty);
        }

        /* Scenario C3: a "no" before any answer sends nothing. */
        [Test]
        public void ANoBeforeAnyYesSendsNothing()
        {
            HintDotClient client = Client(HintDotMode.Full);
            client.Start();
            client.Track("a");
            client.SetConsent(false);
            client.Track("b");
            clock.Advance(TimeSpan.FromMinutes(2));
            client.Tick();
            client.Quit();

            Assert.That(client.Queue.Count(), Is.Zero);
            Assert.That(transport.Requests, Is.Empty);
            Assert.That(client.Consent, Is.EqualTo(HintDotConsent.Denied));
        }

        /* Scenario C9: quitting before the answer leaves nothing behind. */
        [Test]
        public void QuittingBeforeTheAnswerLeavesNothingAndTheNextLaunchWaitsAgain()
        {
            HintDotClient first = Client(HintDotMode.Full);
            first.Start();
            first.Track("a");
            first.Quit();
            Assert.That(first.Queue.Count(), Is.Zero);
            Assert.That(File.Exists(Path.Combine(first.Directory, "state.json")), Is.False);

            HintDotClient next = Client(HintDotMode.Full);
            next.Start();
            next.SetConsent(true);
            List<Dictionary<string, object>> events = Queued(next);
            Assert.That(Names(events), Is.EqualTo(new[] { "session_start", "first_launch" }),
                "no recovered session from the first run");
            Assert.That(events.Select(e => e["session_num"]), Is.All.EqualTo(1L));
        }

        /* Scenario C6. */
        [Test]
        public void AnOptOutDeletesEverythingAndLaterLaunchesStaySilent()
        {
            HintDotClient client = Client(HintDotMode.Full);
            client.Start();
            client.SetConsent(true);
            client.Track("level_start");
            client.Queue.Seal();

            client.SetOptOut(true);
            client.Track("level_complete");
            client.ReportError("Exception", "boom", "");
            client.SetConsent(true);
            clock.Advance(TimeSpan.FromMinutes(2));
            client.Tick();

            Assert.That(client.OptedOut, Is.True);
            Assert.That(client.Queue.Count(), Is.Zero, "no session_end either");
            Assert.That(client.Consent, Is.EqualTo(HintDotConsent.Unknown), "the answer went, and a yes was ignored");
            Assert.That(File.ReadAllText(Path.Combine(client.Directory, "state.json")), Does.Contain("\"opted_out\":true")
                .And.Not.Contain("install_id\":\""));
            client.Quit();

            HintDotClient next = Client(HintDotMode.Full);
            next.Start();
            next.Track("level_start");
            next.Tick();
            Assert.That(next.OptedOut, Is.True);
            Assert.That(next.Queue.Count(), Is.Zero);
            Assert.That(transport.Requests, Is.Empty);
        }

        /* Scenario C6: opting back in. */
        [Test]
        public void OptingBackInStartsANewSessionAsAFirstLaunch()
        {
            HintDotClient anonymous = Client(HintDotMode.Anonymous);
            anonymous.Start();
            anonymous.SetOptOut(true);
            anonymous.SetOptOut(false);
            anonymous.Track("a");
            List<Dictionary<string, object>> events = Queued(anonymous);
            Assert.That(Names(events), Is.EqualTo(new[] { "session_start", "a" }));
            Assert.That(events.Any(e => e.ContainsKey("install_id")), Is.False);
            Assert.That(anonymous.OptedOut, Is.False);
            anonymous.Quit();

            temp.Dispose();
            temp = new TempDir();
            HintDotClient full = Client(HintDotMode.Full);
            full.Start();
            full.SetConsent(true);
            full.SetOptOut(true);
            full.SetOptOut(false);
            full.Track("a");
            Assert.That(full.Consent, Is.EqualTo(HintDotConsent.Unknown), "the dialog may be shown again");
            Assert.That(full.Queue.Count(), Is.Zero, "full mode waits for the answer again");
            full.Quit();

            HintDotClient next = Client(HintDotMode.Full);
            next.Start();
            Assert.That(next.OptedOut, Is.False, "opting back in is kept by the next launch");
        }

        /* Scenario C4. */
        [Test]
        public void ConsentChangedBackGivesANewInstall()
        {
            HintDotClient client = Client(HintDotMode.Full);
            client.Start();
            client.SetConsent(true);
            string first = (string)Queued(client)[1]["install_id"];
            client.SetConsent(false);
            client.SetConsent(true);

            List<Dictionary<string, object>> events = Queued(client);
            Assert.That(Names(events), Is.EqualTo(new[] { "session_start", "first_launch" }));
            Assert.That(events[1]["install_id"], Is.Not.EqualTo(first));
            Assert.That(events[1]["install_id"], Is.Not.Null);
            Assert.That(events.Select(e => e["session_num"]), Is.All.EqualTo(1L));
        }

        /*
         * Scenario C11: the process dies after the new id and session count are stored and first_launch is
         * queued, before the state that says so. The state put back is the one the SDK wrote at that point.
         */
        [Test]
        public void AFirstLaunchRepeatedAfterAKillIsInSessionTwo()
        {
            HintDotClient killed = Client(HintDotMode.Full);
            killed.Start();
            killed.SetConsent(false);
            string path = Path.Combine(killed.Directory, "state.json");
            string stored = null;
            clock.OnRead = () =>
            {
                string state = File.ReadAllText(path);
                if (JsonReader.TryParseObject(state)["install_id"] != null)
                {
                    stored ??= state;
                }
            };
            killed.SetConsent(true);
            clock.OnRead = null;
            Assert.That(stored, Is.Not.Null, "the id is stored before first_launch is queued");
            Assert.That(JsonReader.TryParseObject(stored)["first_launch_sent"], Is.False);
            Assert.That(Names(Queued(killed)), Is.EqualTo(new[] { "session_start", "first_launch" }));
            File.WriteAllText(path, stored);
            clock.Advance(TimeSpan.FromMinutes(3));

            HintDotClient next = Client(HintDotMode.Full);
            next.Start();

            List<Dictionary<string, object>> events = Queued(next);
            Assert.That(events.Select(e => e["install_id"]).Distinct().Count(), Is.EqualTo(1), "the same install");
            Assert.That(events.Where(e => (string)e["name"] == "first_launch").Select(e => e["session_num"]),
                Is.EqualTo(new[] { 1L, 2L }));
            Assert.That(events.Where(e => (string)e["name"] == "session_start").Select(e => e["session_num"]),
                Is.EqualTo(new[] { 1L, 2L }), "one first session");
        }

        [Test]
        public void DurationIsTheWholeSpanAndEngagedTimeOnlyFocusedAndNotPaused()
        {
            HintDotClient client = Client(HintDotMode.Anonymous);
            client.Start();
            clock.Advance(TimeSpan.FromMinutes(10));
            client.Tick();
            client.OnFocus(false);
            clock.Advance(TimeSpan.FromMinutes(5));
            client.OnFocus(true);
            clock.Advance(TimeSpan.FromMinutes(2));
            client.OnPause(true);
            clock.Advance(TimeSpan.FromMinutes(4));
            client.OnPause(false);
            clock.Advance(TimeSpan.FromMinutes(1));
            client.Quit();

            Dictionary<string, object> end = Queued(client).Last();
            Assert.That(end["name"], Is.EqualTo("session_end"));
            Assert.That(Props(end)["reason"], Is.EqualTo("quit"));
            Assert.That(Props(end)["duration_ms"], Is.EqualTo((long)TimeSpan.FromMinutes(22).TotalMilliseconds));
            Assert.That(Props(end)["engaged_ms"], Is.EqualTo((long)TimeSpan.FromMinutes(13).TotalMilliseconds));
        }

        /* Scenario S9: a game ticks every frame, 16.67 ms apart at 60 FPS. */
        [Test]
        public void EngagedTimeKeepsTheFractionsOfAMillisecondBetweenFrames()
        {
            HintDotClient client = Client(HintDotMode.Anonymous);
            client.Start();
            for (int frame = 0; frame < 60; frame++)
            {
                clock.Advance(TimeSpan.FromTicks(166667));
                client.Tick();
            }

            client.Quit();

            Dictionary<string, object> end = Queued(client).Last();
            Assert.That(Props(end)["duration_ms"], Is.EqualTo(1000L));
            Assert.That(Props(end)["engaged_ms"], Is.EqualTo(1000L));
        }

        [Test]
        public void AGameEventWhileUnfocusedMarksTheGameActiveAgain()
        {
            HintDotClient client = Client(HintDotMode.Anonymous);
            client.Start();
            client.OnFocus(false);
            clock.Advance(TimeSpan.FromMinutes(2));
            client.Track("level_start");
            clock.Advance(TimeSpan.FromMinutes(3));
            client.Quit();

            List<Dictionary<string, object>> events = Queued(client);
            Assert.That(Names(events),
                Is.EqualTo(new[] { "session_start", "heartbeat", "heartbeat", "level_start", "session_end" }));
            Assert.That(Props(events[2])["focused"], Is.EqualTo(true), "the engine never reported the return");
            Dictionary<string, object> end = events.Last();
            Assert.That(Props(end)["duration_ms"], Is.EqualTo((long)TimeSpan.FromMinutes(5).TotalMilliseconds));
            Assert.That(Props(end)["engaged_ms"], Is.EqualTo((long)TimeSpan.FromMinutes(3).TotalMilliseconds));
        }

        [Test]
        public void ThirtyMinutesUnfocusedEndsTheSessionAndComingBackStartsANewOne()
        {
            HintDotClient client = Client(HintDotMode.Anonymous);
            client.Start();
            clock.Advance(TimeSpan.FromMinutes(3));
            client.OnFocus(false);
            DateTime leftAt = clock.UtcNow;

            clock.Advance(TimeSpan.FromMinutes(29));
            client.Tick();
            Assert.That(Names(Queued(client)), Does.Not.Contain("session_end"), "29 minutes is still the session");

            clock.Advance(TimeSpan.FromMinutes(2));
            client.Tick();
            clock.Advance(TimeSpan.FromMinutes(10));
            client.OnFocus(true);

            List<Dictionary<string, object>> events = Queued(client);
            Assert.That(Names(events), Is.EqualTo(new[] { "session_start", "heartbeat", "session_end", "session_start" }));
            Assert.That(Props(events[1])["focused"], Is.EqualTo(false), "the player stepped away");
            Assert.That(Props(events[2])["reason"], Is.EqualTo("timeout"));
            Assert.That(events[2]["client_timestamp"], Is.EqualTo(HintDotEvent.Iso(leftAt)), "ended when the player left");
            Assert.That(Props(events[2])["duration_ms"], Is.EqualTo((long)TimeSpan.FromMinutes(3).TotalMilliseconds));
            Assert.That(Props(events[2])["engaged_ms"], Is.EqualTo((long)TimeSpan.FromMinutes(3).TotalMilliseconds));
            Assert.That(events[2]["session_id"], Is.EqualTo(events[0]["session_id"]));
            Assert.That(events[3]["session_id"], Is.Not.EqualTo(events[0]["session_id"]));
            Assert.That(events[3]["seq"], Is.EqualTo(0L));
        }

        [Test]
        public void AnUnfocusedGameThatStoppedTickingTimesOutWhenItComesBack()
        {
            HintDotClient client = Client(HintDotMode.Anonymous);
            client.Start();
            client.OnFocus(false);
            clock.Advance(TimeSpan.FromHours(2));
            client.OnFocus(true);

            Assert.That(Names(Queued(client)),
                Is.EqualTo(new[] { "session_start", "heartbeat", "session_end", "session_start" }));
        }

        [Test]
        public void ALaptopAsleepForAnHourIsNotPlayTime()
        {
            HintDotClient client = Client(HintDotMode.Anonymous);
            client.Start();
            clock.Advance(TimeSpan.FromMinutes(5));
            client.Tick();
            DateTime lastTick = clock.UtcNow;

            clock.Advance(TimeSpan.FromHours(1));
            client.Tick();
            client.Track("level_start");

            List<Dictionary<string, object>> events = Queued(client);
            Assert.That(Names(events),
                Is.EqualTo(new[] { "session_start", "heartbeat", "session_end", "session_start", "level_start" }));
            Assert.That(events[2]["client_timestamp"], Is.EqualTo(HintDotEvent.Iso(lastTick)));
            Assert.That(Props(events[2])["duration_ms"], Is.EqualTo((long)TimeSpan.FromMinutes(5).TotalMilliseconds));
            Assert.That(Props(events[2])["engaged_ms"], Is.EqualTo((long)TimeSpan.FromMinutes(5).TotalMilliseconds));
        }

        [Test]
        public void AKilledGamesSessionIsEndedOnTheNextLaunchAsLastSaved()
        {
            HintDotClient killed = Client(HintDotMode.Full);
            killed.Start();
            killed.SetConsent(true);
            for (int i = 0; i < 25; i++)
            {
                clock.Advance(TimeSpan.FromSeconds(1));
                killed.Tick();
            }

            /* Saved at 10 s and 20 s. The last 5 seconds are lost with the process. No Quit. */
            string killedSession = (string)Queued(killed)[0]["session_id"];
            clock.Advance(TimeSpan.FromMinutes(3));

            HintDotClient next = Client(HintDotMode.Full);
            next.Start();

            List<Dictionary<string, object>> events = Queued(next);
            Dictionary<string, object> recovered = events.Single(e => (string)e["name"] == "session_end");
            Assert.That(recovered["session_id"], Is.EqualTo(killedSession));
            Assert.That(Props(recovered)["reason"], Is.EqualTo("recovered"));
            Assert.That(Props(recovered)["duration_ms"], Is.EqualTo(20_000L));
            Assert.That(Props(recovered)["engaged_ms"], Is.EqualTo(20_000L));
            Assert.That(recovered["client_timestamp"], Is.EqualTo(HintDotEvent.Iso(clock.UtcNow - TimeSpan.FromMinutes(3)
                                                                               - TimeSpan.FromSeconds(5))));
            Assert.That(recovered["seq"], Is.EqualTo(2L), "after session_start and first_launch");
            Dictionary<string, object> newStart = events.Last();
            Assert.That(newStart["name"], Is.EqualTo("session_start"));
            Assert.That(newStart["session_id"], Is.Not.EqualTo(killedSession));
            Assert.That(recovered["session_num"], Is.EqualTo(1L), "the killed session's own number");
            Assert.That(newStart["session_num"], Is.EqualTo(2L));
            Assert.That(newStart["install_id"], Is.EqualTo(recovered["install_id"]), "the same install");
        }

        private Dictionary<string, object> RecoveredEnd(HintDotClient next)
        {
            next.Start();
            return Queued(next).Single(e => (string)e["name"] == "session_end");
        }

        [Test]
        public void AKilledSessionWithNoCrashReportOrFreezeHasAnUnknownCause()
        {
            HintDotClient killed = Client(HintDotMode.Anonymous, crashFolder: Path.Combine(temp.Path, "Crashes", "Crash_now"));
            killed.Start();
            clock.Advance(TimeSpan.FromMinutes(1));

            Dictionary<string, object> end = RecoveredEnd(Client(HintDotMode.Anonymous));

            Assert.That(Props(end)["reason"], Is.EqualTo("recovered"));
            Assert.That(Props(end)["cause"], Is.EqualTo("unknown"));
            Assert.That(Props(end).Keys.Where(k => k.StartsWith("crash_")), Is.Empty);
        }

        [Test]
        public void ACrashReportWrittenDuringTheSessionDescribesTheCrash()
        {
            string crashes = Path.Combine(temp.Path, "Crashes");
            HintDotClient crashed = Client(HintDotMode.Anonymous);
            crashed.Start();
            DateTime crashAt = clock.UtcNow.AddSeconds(37);
            DumpFile.Write(Path.Combine(crashes, "Crash_1", "crash.dmp"), crashAt, Minidump.AccessViolation,
                DumpFile.D3dBase + 0x2F41A, new[] { 1UL, 0x18UL });
            File.WriteAllText(Path.Combine(crashes, "Crash_1", "Player.log"), CrashLogTests.Sample);
            clock.Advance(TimeSpan.FromMinutes(12));

            HintDotClient next = Client(HintDotMode.Anonymous, crashFolder: Path.Combine(crashes, "Crash_2"));
            Dictionary<string, object> end = RecoveredEnd(next);
            Dictionary<string, object> crash = Queued(next).Single(e => (string)e["name"] == "crash");

            Assert.That(Props(end)["cause"], Is.EqualTo("crash"));
            Assert.That(Props(end).Keys.Where(k => k.StartsWith("crash_")), Is.Empty, "the crash event holds the details");
            Assert.That(crash["session_id"], Is.EqualTo(end["session_id"]));
            Assert.That((long)crash["seq"], Is.EqualTo((long)end["seq"] + 1), "after the session's end");
            Assert.That(crash["client_timestamp"], Is.EqualTo(HintDotEvent.Iso(crashAt)));
            Dictionary<string, object> props = Props(crash);
            Assert.That(props["code"], Is.EqualTo("0xC0000005"));
            Assert.That(props["module"], Is.EqualTo("d3d11.dll"));
            Assert.That(props["offset"], Is.EqualTo("0x2F41A"));
            Assert.That(props["access"], Is.EqualTo("write"));
            Assert.That(props["address"], Is.EqualTo("0x18"));
            Assert.That((string)crash["stack"], Does.StartWith("KERNELBASE RaiseException"));
            Assert.That((string)crash["log"], Does.EndWith("Forcing a crash -- Intentionally Dereferencing NULL pointer"));
        }

        [Test]
        public void ACrashReportWithoutItsLogStillDescribesTheCrash()
        {
            string crashes = Path.Combine(temp.Path, "Crashes");
            HintDotClient crashed = Client(HintDotMode.Anonymous);
            crashed.Start();
            DumpFile.Write(Path.Combine(crashes, "Crash_1", "crash.dmp"), clock.UtcNow.AddSeconds(5), 0xC00000FD, 1,
                new ulong[0]);
            clock.Advance(TimeSpan.FromMinutes(1));

            HintDotClient next = Client(HintDotMode.Anonymous, crashFolder: crashes);
            next.Start();
            Dictionary<string, object> crash = Queued(next).Single(e => (string)e["name"] == "crash");

            Assert.That(Props(crash)["code"], Is.EqualTo("0xC00000FD"));
            Assert.That(crash.ContainsKey("stack"), Is.False);
            Assert.That(crash.ContainsKey("log"), Is.False);
        }

        [Test]
        public void ASessionKilledWhileFrozenEndsAsAHangFromTheLastTick()
        {
            HintDotClient frozen = Client(HintDotMode.Anonymous, watchHangs: true);
            frozen.Start();
            clock.Advance(TimeSpan.FromSeconds(3));
            frozen.Tick();
            DateTime lastTick = clock.UtcNow;
            for (int i = 0; i < 6; i++)
            {
                clock.Advance(TimeSpan.FromSeconds(1));
                frozen.Hangs.Check();
            }

            clock.Advance(TimeSpan.FromMinutes(5));
            Dictionary<string, object> end = RecoveredEnd(Client(HintDotMode.Anonymous));

            Assert.That(Props(end)["cause"], Is.EqualTo("hang"));
            Assert.That(Props(end)["stalled_at"], Is.EqualTo(HintDotEvent.Iso(lastTick)));
        }

        [Test]
        public void AFreezeTheGameCameBackFromIsForgotten()
        {
            HintDotClient game = Client(HintDotMode.Anonymous, watchHangs: true);
            game.Start();
            for (int i = 0; i < 6; i++)
            {
                clock.Advance(TimeSpan.FromSeconds(1));
                game.Hangs.Check();
            }

            clock.Advance(TimeSpan.FromSeconds(1));
            game.Tick();
            clock.Advance(TimeSpan.FromSeconds(1));

            Assert.That(Props(RecoveredEnd(Client(HintDotMode.Anonymous)))["cause"], Is.EqualTo("unknown"));
        }

        [Test]
        public void TheEditorWatchesNoFreezes()
        {
            HintDotClient editor = Client(HintDotMode.Anonymous);
            editor.Start();

            Assert.That(editor.Hangs, Is.Null);
        }

        [Test]
        public void AProperQuitLeavesNothingToRecover()
        {
            HintDotClient first = Client(HintDotMode.Anonymous);
            first.Start();
            first.Quit();

            HintDotClient next = Client(HintDotMode.Anonymous);
            next.Start();

            Assert.That(Names(Queued(next)), Is.EqualTo(new[] { "session_start", "session_end", "session_start" }));
        }

        /* Scenario U1. */
        [Test]
        public void ANewVersionIsReportedOnceWithThePreviousOne()
        {
            HintDotClient old = Client(HintDotMode.Anonymous, "1.0.0");
            old.Start();
            old.Quit();

            HintDotClient updated = Client(HintDotMode.Anonymous, "1.1.0");
            updated.Start();
            updated.Quit();
            HintDotClient again = Client(HintDotMode.Anonymous, "1.1.0");
            again.Start();

            List<Dictionary<string, object>> updates = Queued(again).Where(e => (string)e["name"] == "app_update").ToList();
            Assert.That(updates, Has.Count.EqualTo(1));
            Assert.That(Props(updates[0])["previous_version"], Is.EqualTo("1.0.0"));
            Assert.That(Props(updates[0])["changed"], Is.EqualTo("version"));
            Assert.That(updates[0]["app_version"], Is.EqualTo("1.1.0"));
        }

        /* Scenario U2. */
        [Test]
        public void ANewBuildOfTheSameVersionIsAnUpdate()
        {
            HintDotClient old = Client(HintDotMode.Anonymous, "1.0.0", build: "a");
            old.Start();
            old.Quit();

            HintDotClient rebuilt = Client(HintDotMode.Anonymous, "1.0.0", build: "b");
            rebuilt.Start();

            List<Dictionary<string, object>> updates = Queued(rebuilt).Where(e => (string)e["name"] == "app_update").ToList();
            Assert.That(updates, Has.Count.EqualTo(1));
            Assert.That(Props(updates[0])["previous_version"], Is.EqualTo("1.0.0"));
            Assert.That(Props(updates[0])["changed"], Is.EqualTo("rebuild"));
        }

        [Test]
        public void TheEditorBetweenTwoRunsOfOneBuildIsNoUpdate()
        {
            foreach (string build in new[] { "a", string.Empty, "a", string.Empty })
            {
                HintDotClient run = Client(HintDotMode.Anonymous, build: build);
                run.Start();
                run.Quit();
            }
            HintDotClient last = Client(HintDotMode.Anonymous, build: "a");
            last.Start();

            Assert.That(Names(Queued(last)), Has.No.Member("app_update"));
        }

        [Test]
        public void TheEditorStillReportsANewVersion()
        {
            HintDotClient old = Client(HintDotMode.Anonymous, "1.0.0", build: string.Empty);
            old.Start();
            old.Quit();

            HintDotClient updated = Client(HintDotMode.Anonymous, "1.1.0", build: string.Empty);
            updated.Start();

            Assert.That(Names(Queued(updated)).Count(name => name == "app_update"), Is.EqualTo(1));
        }

        [Test]
        public void AnErrorIsReportedOncePerSession()
        {
            HintDotClient client = Client(HintDotMode.Anonymous);
            client.Start();
            for (int i = 0; i < 3; i++)
            {
                client.ReportError("NullReferenceException", "Object reference not set", "at Player.Update ()");
            }

            for (int i = 0; i < 60; i++)
            {
                client.ReportError("Exception" + i, "distinct", "");
            }

            List<Dictionary<string, object>> errors = Queued(client).Where(e => (string)e["name"] == "error").ToList();
            Assert.That(errors, Has.Count.EqualTo(ErrorFilter.MaxPerSession));
            Assert.That(Props(errors[0])["type"], Is.EqualTo("NullReferenceException"));
            Assert.That(errors[0]["stack"], Is.EqualTo("at Player.Update ()"), "the stack has its own field");
            Assert.That(Props(errors[0]), Does.Not.ContainKey("stack"));
            Assert.That(errors[1], Does.Not.ContainKey("stack"), "an empty stack is not sent");
            var frame = (Dictionary<string, object>)((List<object>)errors[0]["frames"]).Single();
            Assert.That(frame["function"], Is.EqualTo("Player.Update"));
            Assert.That(frame["in_app"], Is.EqualTo(true), "the server groups by the frames");
            Assert.That(errors[1], Does.Not.ContainKey("frames"), "no stack, no frames");

            client.OnFocus(false);
            clock.Advance(TimeSpan.FromMinutes(31));
            client.OnFocus(true);
            client.ReportError("NullReferenceException", "Object reference not set", "at Player.Update ()");
            Assert.That(Queued(client).Count(e => (string)e["name"] == "error"), Is.EqualTo(ErrorFilter.MaxPerSession + 1),
                "a new session reports it again");
        }

        [Test]
        public void AnErrorIsToldApartByItsGameFrameNotItsMessage()
        {
            HintDotClient client = Client(HintDotMode.Anonymous);
            client.Start();
            string equip = "Game.Inventory.Equip (Game.Item item) (at Assets/Inventory.cs:118)";
            client.ReportError("IndexOutOfRangeException", "Index 5 out of range", equip);
            client.ReportError("IndexOutOfRangeException", "Index 6 out of range", equip);
            client.ReportError("IndexOutOfRangeException", "Index 5 out of range", "Game.Shop.Buy ()");
            client.ReportError("ArgumentException", "Index 5 out of range", equip);
            client.ReportError("Exception", "no game frame in slot 3", "UnityEngine.Object.Instantiate ()");
            client.ReportError("Exception", "no game frame in slot 4", "UnityEngine.Object.Instantiate ()");
            client.ReportError("Exception", "another without one", "UnityEngine.Object.Instantiate ()");

            List<Dictionary<string, object>> errors = Queued(client).Where(e => (string)e["name"] == "error").ToList();
            Assert.That(errors.Select(e => Props(e)["message"]), Is.EqualTo(new[]
            {
                "Index 5 out of range", "Index 5 out of range", "Index 5 out of range", "no game frame in slot 3",
                "another without one",
            }), "the same frame is one error, another frame or type is another, no frame falls back to the masked message");
        }

        [Test]
        public void ALongStackIsKeptUpToItsOwnLimit()
        {
            HintDotClient client = Client(HintDotMode.Anonymous);
            client.Start();
            string frame = "at Inventory.Equip (Item item) (at Assets/Inventory.cs:118)\n";
            string stack = string.Concat(Enumerable.Repeat(frame, 400));
            client.ReportError("NullReferenceException", "Object reference not set", stack);

            Dictionary<string, object> error = Queued(client).Single(e => (string)e["name"] == "error");
            Assert.That(((string)error["stack"]).Length, Is.EqualTo(EventRules.MaxStackLength));
            Assert.That(stack, Does.StartWith((string)error["stack"]));
        }

        [Test]
        public void ErrorsCanBeSwitchedOff()
        {
            HintDotClient client = Client(HintDotMode.Anonymous, level: HintDotReportLevel.None);
            client.Start();
            client.ReportError("Exception", "boom", "");
            client.ReportLog(HintDotLogType.Warning, "careful", "");

            Assert.That(Names(Queued(client)), Has.None.AnyOf("error", "warning", "log"));
        }

        /* Scenario E8: each level sends what the ones before it send, exceptions from Exceptions up. */
        [TestCase(HintDotReportLevel.Exceptions, new string[0])]
        [TestCase(HintDotReportLevel.Errors, new[] { "error:LogError", "error:LogAssert" })]
        [TestCase(HintDotReportLevel.Warnings, new[] { "error:LogError", "error:LogAssert", "warning:Warning" })]
        [TestCase(HintDotReportLevel.Logs, new[] { "error:LogError", "error:LogAssert", "warning:Warning", "log:Log" })]
        public void TheReportLevelPicksTheLogLinesSent(HintDotReportLevel level, string[] expected)
        {
            HintDotClient client = Client(HintDotMode.Anonymous, level: level);
            client.Start();
            client.ReportLog(HintDotLogType.Error, "Item missing from the catalog", "Game.Save.Load ()");
            client.ReportLog(HintDotLogType.Assert, "Assertion failed", "");
            client.ReportLog(HintDotLogType.Warning, "BoxCollider does not support negative scale or size.", "");
            client.ReportLog(HintDotLogType.Log, "Level 3 loaded", "");
            client.ReportError("NullReferenceException", "Object reference not set", "");

            List<string> sent = Queued(client)
                .Where(e => new[] { "error", "warning", "log" }.Contains((string)e["name"]))
                .Select(e => e["name"] + ":" + Props(e)["type"]).ToList();
            Assert.That(sent, Is.EqualTo(expected.Concat(new[] { "error:NullReferenceException" })));
        }

        /* Scenario E9: a logged line is told apart by its masked message, not its frame. */
        [Test]
        public void ALogLineIsToldApartByItsMessageNotItsFrame()
        {
            HintDotClient client = Client(HintDotMode.Anonymous, level: HintDotReportLevel.Logs);
            client.Start();
            string update = "UnityEngine.Debug:LogWarning (object)\nGame.Player:Update () (at Assets/Player.cs:40)";
            for (int frame = 0; frame < 60; frame++)
            {
                client.ReportLog(HintDotLogType.Warning, "Speed " + frame + " over the limit", update);
            }

            client.ReportLog(HintDotLogType.Warning, "Jump without ground", update);
            client.ReportLog(HintDotLogType.Error, "Jump without ground", update);

            List<Dictionary<string, object>> sent = Queued(client)
                .Where(e => (string)e["name"] == "warning" || (string)e["name"] == "error").ToList();
            Assert.That(sent.Select(e => e["name"] + ":" + Props(e)["message"]), Is.EqualTo(new[]
            {
                "warning:Speed 0 over the limit", "warning:Jump without ground", "error:Jump without ground",
            }), "a line logged every frame goes once, another line of the same method goes too");
            Assert.That(sent[0]["stack"], Is.EqualTo(update), "the stack has its own field");
        }

        private static List<string> Repeats(IEnumerable<Dictionary<string, object>> events)
        {
            return events.Where(e => (string)e["name"] == HintDotClient.ErrorRepeatEvent)
                .Select(e => e["error_event_id"] + " " + e["repeats"]).ToList();
        }

        private static string IdOf(IEnumerable<Dictionary<string, object>> events, string name)
        {
            return (string)events.First(e => (string)e["name"] == name)["event_id"];
        }

        /* Scenario E14: the total goes once a minute, only for errors that came again since. */
        [Test]
        public void AnErrorThatComesAgainIsCountedOnceAMinute()
        {
            HintDotClient client = Client(HintDotMode.Anonymous);
            client.Start();
            client.ReportError("OnceException", "once", "");
            for (int frame = 0; frame < 200; frame++)
            {
                client.ReportError("NullReferenceException", "boom", "at Player.Update ()");
                client.ReportLog(HintDotLogType.Warning, "Speed " + frame, "");
            }

            DateTime last = clock.UtcNow;
            client.Tick();
            Assert.That(Repeats(Queued(client)), Is.Empty, "not before the minute");

            clock.Advance(HintDotClient.RepeatInterval);
            client.Tick();
            List<Dictionary<string, object>> events = Queued(client);
            string error = (string)events.Single(e => (string)e["name"] == "error"
                && (string)Props(e)["type"] == "NullReferenceException")["event_id"];
            string warning = IdOf(events, "warning");
            Assert.That(Repeats(events), Is.EqualTo(new[] { error + " 199", warning + " 199" }));
            Dictionary<string, object> repeat = events.First(e => (string)e["name"] == HintDotClient.ErrorRepeatEvent);
            Assert.That(repeat["client_timestamp"], Is.EqualTo(HintDotEvent.Iso(last)), "when it last came");

            clock.Advance(HintDotClient.RepeatInterval);
            client.Tick();
            Assert.That(Repeats(Queued(client)), Has.Count.EqualTo(2), "nothing came again");

            client.ReportError("NullReferenceException", "boom", "at Player.Update ()");
            clock.Advance(HintDotClient.RepeatInterval);
            client.Tick();
            Assert.That(Repeats(Queued(client)).Last(), Is.EqualTo(error + " 200"), "the session's total, not what was added");
        }

        /* Scenario E15: past the cap a known error is still counted. */
        [Test]
        public void AKnownErrorIsCountedPastTheCap()
        {
            HintDotClient client = Client(HintDotMode.Anonymous);
            client.Start();
            for (int i = 0; i < 60; i++)
            {
                client.ReportError("Error" + i, "boom", "");
            }

            client.ReportError("Error0", "boom", "");
            client.ReportError("Error59", "boom", "");
            client.OnFocus(false);

            List<Dictionary<string, object>> events = Queued(client);
            Assert.That(Repeats(events), Is.EqualTo(new[] { IdOf(events, "error") + " 1" }));
        }

        /* Scenario E16: stepping away, a timeout and a quit send the count, and a new session starts from none. */
        [Test]
        public void TheCountGoesWhenThePlayerLeavesAndBeforeTheSessionsEnd()
        {
            HintDotClient client = Client(HintDotMode.Anonymous);
            client.Start();
            client.ReportError("Error", "boom", "");
            client.ReportError("Error", "boom", "");
            client.OnFocus(false);
            string first = IdOf(Queued(client), "error");
            Assert.That(Repeats(Queued(client)), Is.EqualTo(new[] { first + " 1" }));

            client.ReportError("Error", "boom", "");
            clock.Advance(TimeSpan.FromMinutes(31));
            client.OnFocus(true);
            client.ReportError("Error", "boom", "");
            client.ReportError("Error", "boom", "");
            client.Quit();

            List<Dictionary<string, object>> events = Queued(client);
            string second = (string)events.Last(e => (string)e["name"] == "error")["event_id"];
            Assert.That(Repeats(events), Is.EqualTo(new[] { first + " 1", first + " 2", second + " 1" }));
            List<string> names = Names(events);
            Assert.That(names[names.IndexOf("session_end") - 1], Is.EqualTo(HintDotClient.ErrorRepeatEvent));
            Assert.That(names.Skip(names.Count - 2), Is.EqualTo(new[] { HintDotClient.ErrorRepeatEvent, "session_end" }));
        }

        /* Scenario E17: the count is no event of the session: no number, and the heartbeat comes as without it. */
        [Test]
        public void ACountTakesNoNumberAndPutsNoHeartbeatOff()
        {
            HintDotClient client = Client(HintDotMode.Anonymous);
            client.Start();
            client.ReportError("Error", "boom", "");
            for (int second = 0; second < 95; second++)
            {
                clock.Advance(TimeSpan.FromSeconds(1));
                client.ReportError("Error", "boom", "");
                client.Tick();
            }

            List<Dictionary<string, object>> events = Queued(client);
            Assert.That(Repeats(events), Has.Count.EqualTo(1));
            Assert.That(Names(events).Count(n => n == "heartbeat"), Is.EqualTo(3), "at 30, 60 and 90 seconds");
            Assert.That(events.Where(e => (string)e["name"] != HintDotClient.ErrorRepeatEvent)
                .Select(e => Convert.ToInt64(e["seq"])), Is.EqualTo(new long[] { 0, 1, 2, 3, 4 }));
        }

        /* Scenario E18: a "no" and an opt-out drop the count with everything else. */
        [Test]
        public void ANoOrAnOptOutDropsTheCount()
        {
            HintDotClient client = Client(HintDotMode.Full);
            client.Start();
            client.SetConsent(true);
            client.ReportError("Error", "boom", "");
            client.ReportError("Error", "boom", "");
            client.SetConsent(false);
            clock.Advance(HintDotClient.RepeatInterval);
            client.Tick();
            client.OnFocus(false);
            Assert.That(Queued(client), Is.Empty);

            client.OnFocus(true);
            client.SetConsent(true);
            client.ReportError("Error", "boom", "");
            client.SetOptOut(true);
            client.Quit();
            Assert.That(Queued(client), Is.Empty);
        }

        /* Scenario E10: warnings and other lines have caps of their own, logged errors share the exceptions'. */
        [Test]
        public void WarningsAndLogsHaveCapsOfTheirOwn()
        {
            HintDotClient client = Client(HintDotMode.Anonymous, level: HintDotReportLevel.Logs);
            client.Start();
            for (int i = 0; i < 60; i++)
            {
                client.ReportLog(HintDotLogType.Warning, "warning " + (char)('a' + i % 26) + (char)('a' + i / 26), "");
                client.ReportLog(HintDotLogType.Log, "line " + (char)('a' + i % 26) + (char)('a' + i / 26), "");
            }

            for (int i = 0; i < 40; i++)
            {
                client.ReportError("Exception" + i, "boom", "");
            }

            for (int i = 0; i < 20; i++)
            {
                client.ReportLog(HintDotLogType.Error, "error " + (char)('a' + i), "");
            }

            List<string> names = Names(Queued(client));
            Assert.That(names.Count(n => n == "warning"), Is.EqualTo(ErrorFilter.MaxPerSession));
            Assert.That(names.Count(n => n == "log"), Is.EqualTo(ErrorFilter.MaxPerSession));
            Assert.That(names.Count(n => n == "error"), Is.EqualTo(ErrorFilter.MaxPerSession));
        }

        [Test]
        public void AnInvalidEventIsDroppedWithAWarning()
        {
            HintDotClient client = Client(HintDotMode.Anonymous);
            client.Start();
            client.Track("boss defeated");

            Assert.That(Names(Queued(client)), Is.EqualTo(new[] { "session_start" }));
            Assert.That(log.Warnings, Has.Some.Contains("boss defeated"));
        }

        [Test]
        public void TheQueueIsSentAtStartAndOnFocusLoss()
        {
            HintDotClient client = Client(HintDotMode.Anonymous);
            client.Start();
            client.Tick();
            Assert.That(transport.Requests, Has.Count.EqualTo(1), "leftovers and the new session go at once");
            transport.Answer(new HttpResult(202));

            client.Track("shop_open");
            client.Tick();
            Assert.That(transport.Requests, Has.Count.EqualTo(1), "the interval has not passed");

            client.OnFocus(false);
            Assert.That(transport.Requests, Has.Count.EqualTo(2), "focus loss sends without a tick");
            Assert.That(transport.Requests[1].Url, Is.EqualTo("http://localhost:8080/v1/events"));
            Assert.That(Names(transport.Events(1)), Is.EqualTo(new[] { "shop_open", "heartbeat" }));
        }

        [Test]
        public void AFocusedSessionThatSendsNothingSendsAHeartbeatEveryInterval()
        {
            HintDotClient client = Client(HintDotMode.Anonymous);
            client.Start();
            clock.Advance(HintDotClient.HeartbeatInterval - TimeSpan.FromSeconds(1));
            client.Tick();
            Assert.That(Names(Queued(client)), Is.EqualTo(new[] { "session_start" }));

            clock.Advance(TimeSpan.FromSeconds(1));
            client.Tick();
            clock.Advance(TimeSpan.FromSeconds(10));
            client.Track("level_start");
            clock.Advance(HintDotClient.HeartbeatInterval - TimeSpan.FromSeconds(1));
            client.Tick();
            Assert.That(Names(Queued(client)), Is.EqualTo(new[] { "session_start", "heartbeat", "level_start" }),
                "an event resets the interval");

            clock.Advance(TimeSpan.FromSeconds(1));
            client.Tick();
            List<Dictionary<string, object>> events = Queued(client);
            Assert.That(Names(events), Is.EqualTo(new[] { "session_start", "heartbeat", "level_start", "heartbeat" }));
            Assert.That(Props(events[1])["focused"], Is.EqualTo(true));
            Assert.That(events[3]["session_id"], Is.EqualTo(events[0]["session_id"]));
            Assert.That(events[3]["seq"], Is.EqualTo(3L));
        }

        [Test]
        public void AHeartbeatIsSentAtOnceNotAtTheNextInterval()
        {
            HintDotClient client = Client(HintDotMode.Anonymous);
            client.Start();
            client.Tick();
            transport.Answer(new HttpResult(202));
            int before = transport.Requests.Count;

            clock.Advance(HintDotClient.HeartbeatInterval);
            client.Tick();
            Assert.That(transport.Requests, Has.Count.EqualTo(before + 1));
            Assert.That(Names(transport.Events(before)), Is.EqualTo(new[] { "heartbeat" }));
        }

        [Test]
        public void StepsAwayOnceAndComesBackAtOnce()
        {
            HintDotClient client = Client(HintDotMode.Anonymous);
            client.Start();
            client.OnFocus(false);
            client.OnPause(true);
            clock.Advance(TimeSpan.FromMinutes(5));
            client.Tick();
            client.OnFocus(true);
            Assert.That(Names(Queued(client)), Is.EqualTo(new[] { "session_start", "heartbeat" }),
                "losing focus and pausing is one absence, and a paused game sends no keep-alive");

            client.OnPause(false);
            List<Dictionary<string, object>> events = Queued(client);
            Assert.That(Names(events), Is.EqualTo(new[] { "session_start", "heartbeat", "heartbeat" }));
            Assert.That(Props(events[1])["focused"], Is.EqualTo(false));
            Assert.That(Props(events[2])["focused"], Is.EqualTo(true), "back: said at once");
        }

        /* Scenario C1: the focus reported before the answer holds for the session the yes starts. */
        [Test]
        public void AGameUnfocusedBeforeTheYesStartsItsSessionInactive()
        {
            HintDotClient client = Client(HintDotMode.Full);
            client.Start();
            client.OnFocus(false);
            client.SetConsent(true);
            clock.Advance(TimeSpan.FromMinutes(2));
            client.Tick();
            client.Quit();

            List<Dictionary<string, object>> events = Queued(client);
            Assert.That(Names(events), Is.EqualTo(new[] { "session_start", "first_launch", "session_end" }), "no heartbeat while unfocused");
            Assert.That(Props(events.Last())["engaged_ms"], Is.EqualTo(0L), "unfocused the whole time");
        }

        [Test]
        public void SendsNoHeartbeatOfflineOrBeforeConsent()
        {
            bool online = false;
            HintDotClient offline = Client(HintDotMode.Anonymous, isOnline: () => online);
            offline.Start();
            clock.Advance(TimeSpan.FromMinutes(2));
            offline.Tick();
            Assert.That(Names(Queued(offline)), Is.EqualTo(new[] { "session_start" }), "it would arrive late");
            online = true;
            offline.Tick();
            Assert.That(Names(Queued(offline)), Is.EqualTo(new[] { "session_start", "heartbeat" }));
            offline.Quit();

            temp.Dispose();
            temp = new TempDir();
            HintDotClient waiting = Client(HintDotMode.Full);
            waiting.Start();
            clock.Advance(TimeSpan.FromMinutes(2));
            waiting.Tick();
            waiting.SetConsent(true);
            Assert.That(Names(Queued(waiting)), Is.EqualTo(new[] { "session_start", "first_launch" }),
                "no session before the answer, so no heartbeat of it");
        }

        [Test]
        public void EachKeyHasItsOwnFolder()
        {
            HintDotClient one = Client(HintDotMode.Anonymous);
            var other = new HintDotClient(new HintDotConfig { ApiKey = "other", Endpoint = "http://localhost:8080" },
                new HintDotHost { Transport = transport, DataDirectory = temp.Path, BackgroundWrites = false });

            Assert.That(one.Directory, Is.Not.EqualTo(other.Directory));
            Assert.That(one.Directory, Does.StartWith(Path.Combine(temp.Path, "hintdot")));
        }

        [Test]
        public void TheBackgroundWriterPutsEventsOnDisk()
        {
            var client = new HintDotClient(
                new HintDotConfig { ApiKey = "key", Endpoint = "http://localhost:8080", Mode = HintDotMode.Anonymous },
                new HintDotHost { Clock = clock, Transport = transport, DataDirectory = temp.Path, BackgroundWrites = true });
            client.Start();
            client.Track("level_start");
            string current = Path.Combine(client.Directory, "queue", "current.ndjson");

            DateTime deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline && (!File.Exists(current) || File.ReadAllLines(current).Length < 2))
            {
                System.Threading.Thread.Sleep(20);
            }

            Assert.That(File.ReadAllLines(current), Has.Length.EqualTo(2));
            client.Quit();
            Assert.That(File.ReadAllLines(current), Has.Length.EqualTo(3), "session_end written at quit");
        }

        /* Scenario A2. */
        [Test]
        public void TheConstructorRefusesAMissingKeyEndpointTransportOrFolder()
        {
            var host = new HintDotHost { Transport = transport, DataDirectory = temp.Path };
            Assert.Throws<ArgumentException>(() => new HintDotClient(new HintDotConfig { Endpoint = "http://x" }, host));
            Assert.Throws<ArgumentException>(() => new HintDotClient(new HintDotConfig { ApiKey = "key" }, host));
            Assert.Throws<ArgumentException>(() => new HintDotClient(
                new HintDotConfig { ApiKey = "key", Endpoint = "http://x" }, new HintDotHost { DataDirectory = temp.Path }));
            Assert.Throws<ArgumentException>(() => new HintDotClient(
                new HintDotConfig { ApiKey = "key", Endpoint = "http://x" }, new HintDotHost { Transport = transport }));
        }

        /* Scenario A3. */
        [Test]
        public void QuitEndsTheSessionAndLaterCallsAreIgnored()
        {
            HintDotClient first = Client(HintDotMode.Anonymous);
            first.Start();
            clock.Advance(TimeSpan.FromSeconds(3));
            first.Quit();
            first.Track("after");
            first.ReportError("Exception", "after", "");
            first.SetConsent(false);
            first.Tick();
            first.Quit();

            HintDotClient next = Client(HintDotMode.Anonymous);
            next.Start();
            List<Dictionary<string, object>> events = Queued(next);
            Assert.That(Names(events), Is.EqualTo(new[] { "session_start", "session_end", "session_start" }),
                "one end, nothing after the quit, the refusal ignored");
            Dictionary<string, object> end = Props(events[1]);
            Assert.That(end["reason"], Is.EqualTo("quit"));
            Assert.That(end["duration_ms"], Is.EqualTo(3000L));
        }

        /* Scenario N15. */
        [Test]
        public void AQuitSendsTheSessionEndThroughTheQuitTransport()
        {
            var quit = new FakeTransport();
            HintDotClient first = Client(HintDotMode.Anonymous, quitTransport: quit);
            first.Start();
            first.Track("shop_open");
            clock.Advance(TimeSpan.FromSeconds(3));
            first.Quit();

            Assert.That(transport.Requests, Is.Empty, "the regular transport is not used");
            Assert.That(quit.Requests, Has.Count.EqualTo(1));
            Assert.That(Names(quit.Events(0)), Is.EqualTo(new[] { "session_start", "shop_open", "session_end" }));

            HintDotClient next = Client(HintDotMode.Anonymous);
            next.Start();
            Assert.That(Names(Queued(next)), Is.EqualTo(new[] { "session_start" }), "the stored batch is not sent again");
        }

        /* Scenario N15. */
        [Test]
        public void AQuitWithoutAQuitTransportSendsNothing()
        {
            HintDotClient first = Client(HintDotMode.Anonymous);
            first.Start();
            first.Quit();

            Assert.That(transport.Requests, Is.Empty);
            HintDotClient next = Client(HintDotMode.Anonymous);
            next.Start();
            Assert.That(Names(Queued(next)), Is.EqualTo(new[] { "session_start", "session_end", "session_start" }),
                "the next launch sends the end");
        }

        /* Scenario N15. */
        [Test]
        public void AQuitSendsTheSessionEndFirst()
        {
            var quit = new FakeTransport();
            HintDotClient client = Client(HintDotMode.Anonymous, quitTransport: quit);
            client.Start();
            for (int i = 0; i < EventQueue.MaxEventsPerFile + 50; i++)
            {
                client.Track("click");
            }

            client.Quit();

            Assert.That(quit.Requests, Has.Count.EqualTo(2));
            Assert.That(Names(quit.Events(0)).Last(), Is.EqualTo("session_end"), "the batch with the end goes first");
            Assert.That(Names(quit.Events(1)).First(), Is.EqualTo("session_start"), "then the oldest");
        }

        /* Scenario N16. */
        [Test]
        public void AQuitAfterANoSendsNothingQueued()
        {
            var quit = new FakeTransport();
            HintDotClient client = Client(HintDotMode.Full, quitTransport: quit, makeQueue: Blockable());
            client.Start();
            client.SetConsent(true);
            client.Track("before_no");
            client.Queue.Persist();
            blocked.Add("current.ndjson");
            client.SetConsent(false);
            blocked.Clear();
            client.SendFeedback("The door does not open.");

            client.Quit();

            Assert.That(quit.Requests, Has.Count.EqualTo(1), "only the player's message");
            Assert.That(Names(quit.Events(0)), Is.EqualTo(new[] { "feedback" }));
        }

        /* Scenario Q9g. */
        [Test]
        public void AYesAfterANoThatCouldNotEmptyTheQueueSendsNothingOld()
        {
            HintDotClient client = Client(HintDotMode.Full, makeQueue: Blockable());
            client.Start();
            client.SetConsent(true);
            client.Track("before_no");
            client.Queue.Persist();
            blocked.Add("current.ndjson");
            client.SetConsent(false);
            blocked.Clear();

            client.SetConsent(true);
            client.Track("after_yes");

            Assert.That(Names(Queued(client)), Is.EqualTo(new[] { "session_start", "first_launch", "after_yes" }));
        }

        /* Scenario Q9g. */
        [Test]
        public void AYesStoredAfterANoThatCouldNotEmptyTheQueueSendsNothingOldAfterARestart()
        {
            HintDotClient first = Client(HintDotMode.Full, makeQueue: Blockable());
            first.Start();
            first.SetConsent(true);
            first.Track("before_no");
            first.Queue.Persist();
            string oldInstall = (string)Queued(first)[0]["install_id"];
            blocked.Add("current.ndjson");
            first.SetConsent(false);
            first.SetConsent(true);
            first.Track("after_yes");
            first.Quit();
            blocked.Clear();

            HintDotClient next = Client(HintDotMode.Full);
            next.Start();

            List<Dictionary<string, object>> events = Queued(next);
            Assert.That(Names(events), Does.Not.Contain("before_no"));
            Assert.That(events.Select(e => e.TryGetValue("install_id", out object id) ? id : null),
                Has.None.EqualTo(oldInstall), "nothing of the withdrawn install");
        }

        /* Scenario N13. */
        [TestCase("level_start")]
        [TestCase("level_complete")]
        [TestCase("level_fail")]
        public void ALevelEventIsSentWithTheNextTick(string level)
        {
            HintDotClient client = Client(HintDotMode.Anonymous);
            client.Start();
            client.Tick();
            transport.Answer(new HttpResult(202));

            client.Track("shop_open");
            client.Tick();
            Assert.That(transport.Requests, Has.Count.EqualTo(1), "an ordinary event waits for the interval");

            client.Track(level, new Dictionary<string, object> { ["level"] = "1" });
            client.Tick();
            Assert.That(transport.Requests, Has.Count.EqualTo(2));
            Assert.That(Names(transport.Events(1)), Is.EqualTo(new[] { "shop_open", level }));
        }

        /* Scenario C5. */
        [Test]
        public void AnonymousConsentKeepsTheOpenSession()
        {
            HintDotClient client = Client(HintDotMode.Anonymous);
            client.Start();
            client.SetConsent(true);
            client.Track("a");

            List<Dictionary<string, object>> events = Queued(client);
            Assert.That(Names(events), Is.EqualTo(new[] { "session_start", "a" }));
            Assert.That(events.Select(e => e["session_id"]).Distinct().Count(), Is.EqualTo(1));
            Assert.That(events.Any(e => e.ContainsKey("install_id")), Is.False, "anonymous stays anonymous");
        }

        /* Scenario E4. */
        [Test]
        public void MoreThanFiftyDistinctErrorsInASessionAreCapped()
        {
            HintDotClient client = Client(HintDotMode.Anonymous);
            client.Start();
            for (int i = 0; i < 60; i++)
            {
                client.ReportError("Error" + i, "boom", "");
            }

            Assert.That(Names(Queued(client)).Count(n => n == "error"), Is.EqualTo(ErrorFilter.MaxPerSession));
        }

        /* Scenario H1. */
        [Test]
        public void AnUnreadableStateFileIsResetWithAWarning()
        {
            HintDotClient first = Client(HintDotMode.Full);
            first.Start();
            first.SetConsent(true);
            first.Quit();
            File.WriteAllText(Path.Combine(first.Directory, "state.json"), "{not json");

            HintDotClient next = Client(HintDotMode.Full);
            next.Start();

            Assert.That(next.Consent, Is.EqualTo(HintDotConsent.Unknown), "asks the player again");
            Assert.That(log.Warnings, Has.Some.Contains("unreadable"));
        }

        /* Scenario H2: analytics never breaks the game, even when nothing can be written. */
        [Test]
        public void AnUnwritableDataFolderNeverThrowsAndSaysWhy()
        {
            Directory.CreateDirectory(temp.Path);
            string blocker = Path.Combine(temp.Path, "not-a-folder");
            File.WriteAllText(blocker, "a file where the data folder should be");
            var client = new HintDotClient(
                new HintDotConfig { ApiKey = "key", Endpoint = "http://localhost:8080", Mode = HintDotMode.Anonymous },
                new HintDotHost { Clock = clock, Transport = transport, DataDirectory = blocker, Log = log, BackgroundWrites = false });

            Assert.DoesNotThrow(() =>
            {
                client.Start();
                client.Track("level_start");
                client.ReportError("Exception", "boom", "Game.Inventory.Equip ()");
                clock.Advance(TimeSpan.FromMinutes(1));
                client.Tick();
                client.Flush();
                client.Tick();
                client.Quit();
            });
            Assert.That(log.Warnings, Is.Not.Empty, "the developer sees why nothing is stored");
        }

        /* Scenario S7: the player moves the system clock back during a session. */
        [Test]
        public void TheDeviceClockGoingBackNeitherEndsTheSessionNorCountsNegativeTime()
        {
            HintDotClient first = Client(HintDotMode.Anonymous);
            first.Start();
            clock.Advance(TimeSpan.FromSeconds(10));
            first.Tick();
            clock.Advance(TimeSpan.FromHours(-1));
            first.Tick();
            first.Track("after_the_jump");
            clock.Advance(TimeSpan.FromSeconds(5));
            first.Tick();
            first.Quit();

            HintDotClient next = Client(HintDotMode.Anonymous);
            next.Start();
            List<Dictionary<string, object>> events = Queued(next);
            Assert.That(Names(events), Is.EqualTo(new[] { "session_start", "after_the_jump", "session_end", "session_start" }),
                "one session: the jump is not a timeout");
            Assert.That(events.Take(3).Select(e => e["session_id"]).Distinct().Count(), Is.EqualTo(1));
            Assert.That(events.Take(3).Select(e => e["seq"]), Is.EqualTo(new object[] { 0L, 1L, 2L }), "the order survives the jump");
            Dictionary<string, object> end = Props(events[2]);
            Assert.That((long)end["engaged_ms"], Is.GreaterThanOrEqualTo(0L));
            Assert.That((long)end["duration_ms"], Is.GreaterThanOrEqualTo(0L));
        }

        /* Scenario D1. */
        [Test]
        public void TheVerboseLogIsQuietByDefault()
        {
            transport.Deferred = false;
            HintDotClient client = Client(HintDotMode.Anonymous);
            client.Start();
            client.Track("level_start");
            client.Flush();
            client.Tick();
            client.SetOptOut(true);
            client.Track("level_complete");

            Assert.That(transport.Requests, Has.Count.EqualTo(1), "a send happened");
            Assert.That(log.Infos, Is.Empty);
        }

        /* Scenario D1. */
        [Test]
        public void TheVerboseLogNamesEachEventAndEachSend()
        {
            transport.Deferred = false;
            HintDotClient client = Client(HintDotMode.Full, verbose: true);
            client.Start();
            client.Track("level_start");
            Assert.That(log.Infos, Has.Some.EqualTo("Dropped \"level_start\": the player has not answered yet."));

            client.SetConsent(true);
            client.Track("shop_open");
            Assert.That(log.Infos, Has.Some.EqualTo("Queued \"shop_open\"."));

            client.Tick();
            Assert.That(log.Infos, Has.Some.EqualTo("Sent 3 event(s): HTTP 202."), "session_start, first_launch, shop_open");

            client.SetConsent(false);
            client.Track("level_fail");
            Assert.That(log.Infos, Has.Some.EqualTo("Dropped \"level_fail\": the player said no."));
            Assert.That(log.Warnings, Is.Empty);
        }

        /* Scenario D2. */
        [Test]
        public void TheStatusTellsQueuedEvents()
        {
            HintDotClient client = Client(HintDotMode.Full);
            client.Start();
            client.Track("level_start");
            Assert.That(client.Status().Queued, Is.EqualTo(0), "nothing before the answer");

            client.SetConsent(true);
            client.Track("level_start");
            HintDotStatus granted = client.Status();
            Assert.That(granted.Queued, Is.EqualTo(3), "session_start, first_launch, level_start");
            Assert.That(granted.Sending.LastStatus, Is.Null, "nothing answered yet");
        }
        /* Frames at `fps` a second for `seconds` seconds, a tick after each, as the Unity layer calls them. */
        private void Play(HintDotClient client, int fps, int seconds)
        {
            var step = TimeSpan.FromTicks(TimeSpan.TicksPerSecond / fps);
            for (int i = 0; i < fps * seconds; i++)
            {
                client.Frame();
                client.Tick();
                clock.Advance(step);
            }
        }

        private Dictionary<string, object> EndOf(HintDotClient client)
        {
            return Props(Queued(client).Last(e => (string)e["name"] == "session_end"));
        }

        /* Scenarios F1 and F2: the played seconds reach session_end, the unfocused and the loading ones do not. */
        [Test]
        public void SessionEndCarriesTheFrameRateOfActiveSecondsOnly()
        {
            HintDotClient client = Client(HintDotMode.Anonymous);
            client.Start();
            Play(client, 50, 5);
            client.OnFocus(false);
            Play(client, 20, 3);
            client.OnFocus(true);
            client.SetLoading(true);
            Play(client, 10, 3);
            client.SetLoading(false);
            Play(client, 50, 5);
            client.Quit();

            Dictionary<string, object> end = EndOf(client);
            Assert.That(end["fps_median"], Is.EqualTo(50L));
            Assert.That(end["fps_low"], Is.EqualTo(50L), "no unfocused or loading second");
            Assert.That(end["fps_slow_seconds"], Is.EqualTo(0L));
            Assert.That((long)end["fps_seconds"], Is.InRange(6L, 9L));
        }

        /* Scenarios F3 and F5: no measured second, no frame rate, and the quality level all the same. */
        [Test]
        public void ASessionWithoutAMeasuredSecondSendsOnlyTheQuality()
        {
            HintDotClient client = Client(HintDotMode.Anonymous);
            client.SetQuality("High");
            client.Start();
            client.Frame();
            client.Quit();

            Dictionary<string, object> end = EndOf(client);
            Assert.That(end.Keys.Where(k => k.StartsWith("fps_")), Is.Empty);
            Assert.That(end["quality"], Is.EqualTo("High"));
        }

        /* Scenario F5: the level handed in last is sent. */
        [Test]
        public void TheLastQualityLevelIsSent()
        {
            HintDotClient client = Client(HintDotMode.Anonymous);
            client.Start();
            client.SetQuality("Ultra");
            Play(client, 50, 2);
            client.SetQuality("Low");
            client.Quit();

            Assert.That(EndOf(client)["quality"], Is.EqualTo("Low"));
        }

        /* Scenario F4: a killed game's session sends the frames and quality saved with it. */
        [Test]
        public void ARecoveredSessionSendsTheSavedFrameRateAndQuality()
        {
            HintDotClient killed = Client(HintDotMode.Anonymous);
            killed.SetQuality("Medium");
            killed.Start();
            Play(killed, 25, 25);

            /* Saved at 10 s and 20 s. The last 5 seconds are lost with the process. No Quit. */
            clock.Advance(TimeSpan.FromMinutes(3));
            HintDotClient next = Client(HintDotMode.Anonymous);
            next.Start();

            Dictionary<string, object> end = Props(Queued(next).Single(e => (string)e["name"] == "session_end"));
            Assert.That(end["reason"], Is.EqualTo("recovered"));
            Assert.That(end["fps_median"], Is.EqualTo(25L));
            Assert.That((long)end["fps_seconds"], Is.InRange(18L, 20L), "the seconds counted by the last save");
            Assert.That(end["quality"], Is.EqualTo("Medium"));
        }

        /* Scenario F6: off by the setting, nothing counted or sent. */
        [Test]
        public void CollectFpsOffSendsNoFrameRate()
        {
            HintDotClient client = Client(HintDotMode.Anonymous, collectFps: false);
            client.Start();
            Play(client, 50, 5);
            client.Quit();

            Assert.That(EndOf(client).Keys.Where(k => k.StartsWith("fps_")), Is.Empty);
            Assert.That(File.ReadAllText(Path.Combine(client.Directory, "state.json")), Does.Not.Contain("frame_seconds"));
        }

        private static void Level(HintDotClient client, string name, object level, Dictionary<string, object> more = null)
        {
            var props = new Dictionary<string, object> { ["level"] = level };
            if (more != null)
            {
                foreach (KeyValuePair<string, object> entry in more)
                {
                    props[entry.Key] = entry.Value;
                }
            }

            client.Track(name, props);
        }

        /* The (attempt, passes) of the queued level events, in order. Null for an event without them. */
        private List<string> Counts(HintDotClient client)
        {
            return Queued(client).Where(e => ((string)e["name"]).StartsWith("level_")).Select(e =>
            {
                Dictionary<string, object> props = Props(e);
                return props.ContainsKey("attempt") ? props["attempt"] + "/" + props["passes"] : null;
            }).ToList();
        }

        /* Scenario L1: two tries to the first pass, then a replay. Another level counts on its own. */
        [Test]
        public void LevelEventsCarryTheAttemptAndThePassesBeforeIt()
        {
            HintDotClient client = Client(HintDotMode.Anonymous);
            client.Start();
            Level(client, "level_start", 1);
            Level(client, "level_fail", 1);
            Level(client, "level_start", 1);
            Level(client, "level_complete", 1);
            Level(client, "level_start", 1);
            Level(client, "level_complete", 1);
            Level(client, "level_start", "2");

            Assert.That(Counts(client), Is.EqualTo(new[] { "1/0", "1/0", "2/0", "2/0", "3/1", "3/1", "1/0" }));
            Assert.That(Props(Queued(client)[Queued(client).Count - 2])["attempt"], Is.EqualTo(3L),
                "a number, so the server can count it");
        }

        /*
         * Scenario L5: a complete that does not follow a start of its level is no win to the server, so it raises
         * no pass: without a start, a second one, after another level's start. Each is warned about.
         */
        [Test]
        public void ACompleteWithoutAnOpenStartRaisesNoPass()
        {
            HintDotClient client = Client(HintDotMode.Anonymous);
            client.Start();
            Level(client, "level_complete", 1);
            Level(client, "level_start", 1);
            Level(client, "level_complete", 1);
            Level(client, "level_complete", 1);
            Level(client, "level_fail", 1);
            Level(client, "level_start", 2);
            Level(client, "level_complete", 1);
            Level(client, "level_start", 1);

            Assert.That(Counts(client), Is.EqualTo(new[] { "0/0", "1/0", "1/0", "1/1", "1/1", "1/0", "1/1", "2/1" }));
            Assert.That(log.Warnings.Count(w => w.Contains("no open 'level_start'")), Is.EqualTo(4));
        }

        /* Scenario L5: a new session closes the open start, as the server pairs a session's events only. */
        [Test]
        public void ANewSessionClosesTheOpenStart()
        {
            HintDotClient client = Client(HintDotMode.Anonymous);
            client.Start();
            Level(client, "level_start", 1);
            client.OnFocus(false);
            clock.Advance(TimeSpan.FromMinutes(31));
            client.OnFocus(true);
            Level(client, "level_complete", 1);
            client.Quit();

            HintDotClient next = Client(HintDotMode.Anonymous);
            next.Start();
            Level(next, "level_start", 1);
            Level(next, "level_complete", 1);
            next.Quit();

            HintDotClient third = Client(HintDotMode.Anonymous);
            third.Start();
            Level(third, "level_complete", 1);
            Level(third, "level_start", 1);

            Assert.That(Counts(third), Is.EqualTo(new[] { "1/0", "1/0", "2/0", "2/0", "2/1", "3/1" }),
                "one pass, from the second launch");
        }

        /* Scenario L5: a session that timed out without a tick (a laptop asleep) ends before the outcome is judged. */
        [Test]
        public void AnOutcomeAfterATimeoutWithoutATickClosesNoStart()
        {
            HintDotClient client = Client(HintDotMode.Anonymous);
            client.Start();
            Level(client, "level_start", 1);
            clock.Advance(TimeSpan.FromMinutes(31));
            Level(client, "level_complete", 1);
            Level(client, "level_start", 1);

            Assert.That(Counts(client), Is.EqualTo(new[] { "1/0", "1/0", "2/0" }),
                "the start of the ended session is not won by the next session's complete");
        }

        /* Scenario L1: the SDK's counts win over the game's own. */
        [Test]
        public void TheGamesOwnAttemptAndPassesAreReplaced()
        {
            HintDotClient client = Client(HintDotMode.Anonymous);
            client.Start();
            Level(client, "level_start", "boss", new Dictionary<string, object> { ["attempt"] = 9, ["passes"] = "x" });

            Assert.That(Counts(client), Is.EqualTo(new[] { "1/0" }));
        }

        /* Scenario L2: a relaunch goes on counting. */
        [Test]
        public void LevelCountsSurviveARelaunch()
        {
            HintDotClient first = Client(HintDotMode.Anonymous);
            first.Start();
            Level(first, "level_start", 1);
            Level(first, "level_complete", 1);
            first.Quit();

            HintDotClient next = Client(HintDotMode.Anonymous);
            next.Start();
            Level(next, "level_start", 1);

            Assert.That(Counts(next).Last(), Is.EqualTo("2/1"));
        }

        /* Scenario L2: nothing counted before the yes, deleted by a no. */
        [Test]
        public void LevelCountsWaitForTheYesAndGoWithANo()
        {
            HintDotClient client = Client(HintDotMode.Full);
            client.Start();
            Level(client, "level_start", 1);
            Assert.That(File.Exists(Path.Combine(client.Directory, "state.json")), Is.False, "nothing on disk before the answer");

            client.SetConsent(true);
            Level(client, "level_start", 1);
            Assert.That(Counts(client), Is.EqualTo(new[] { "1/0" }), "the start before the answer was dropped, not counted");
            Assert.That(File.ReadAllText(Path.Combine(client.Directory, "state.json")), Does.Contain("\"levels\""));

            client.SetConsent(false);
            Assert.That(File.ReadAllText(Path.Combine(client.Directory, "state.json")), Does.Not.Contain("\"levels\""));
            client.SetConsent(true);
            Level(client, "level_start", 1);
            Assert.That(Counts(client).Last(), Is.EqualTo("1/0"), "a new install counts from zero");
        }

        /* Sends what is queued and answers it as the server does, naming the app's data epoch when given. */
        private void SendAndAnswer(HintDotClient client, long? epoch)
        {
            client.Flush();
            client.Tick();
            string named = epoch.HasValue ? ",\"data_epoch\":" + epoch.Value : "";
            transport.Answer(new HttpResult(202, null,
                "{\"success\":true,\"data\":{\"accepted\":1,\"rejected\":0,\"refused\":[]" + named + "}}"));
        }

        /* Sends what is queued, the server refusing it as made for another data epoch than its `epoch`. */
        private void SendAndRefuseAsDeleted(HintDotClient client, long epoch)
        {
            client.Flush();
            client.Tick();
            transport.Answer(new HttpResult(409, null, "{\"success\":false,\"message\":\"The app's data was deleted.\","
                + "\"code\":\"DATA_EPOCH_CHANGED\",\"args\":{\"dataEpoch\":" + epoch + "},\"data\":null}"));
        }

        private static object Epoch(Dictionary<string, object> e)
        {
            return e.TryGetValue("data_epoch", out object epoch) ? epoch : null;
        }

        /*
         * Scenario L6: no epoch before the first answer names one, then each counted level event carries it, and a
         * relaunch keeps it. An event without counts carries none.
         */
        [Test]
        public void CountedLevelEventsCarryTheDataEpochTheServerNamed()
        {
            HintDotClient first = Client(HintDotMode.Anonymous);
            first.Start();
            Level(first, "level_start", 1);
            Assert.That(Epoch(Queued(first).Last()), Is.Null, "none known yet");

            SendAndAnswer(first, 1765000000000);
            Level(first, "level_complete", 1);
            Level(first, "level_start", null);
            first.Track("shop_buy");
            List<Dictionary<string, object>> queued = Queued(first);
            Assert.That(queued.Select(Epoch), Is.EqualTo(new object[] { 1765000000000L, null, null }),
                "the complete counted, the start without a level and the custom event not");
            first.Quit();

            HintDotClient next = Client(HintDotMode.Anonymous);
            next.Start();
            Level(next, "level_start", 1);
            Assert.That(Epoch(Queued(next).Last()), Is.EqualTo(1765000000000L), "kept in state.json");
        }

        /*
         * Scenario L7: the first epoch keeps the counts, another one clears them, and an answer without one changes
         * nothing.
         */
        [Test]
        public void AnotherDataEpochClearsTheLevelCounts()
        {
            HintDotClient client = Client(HintDotMode.Anonymous);
            client.Start();
            Level(client, "level_start", 1);
            Level(client, "level_complete", 1);
            SendAndAnswer(client, 1765000000000);
            Level(client, "level_start", 1);
            Assert.That(Counts(client).Last(), Is.EqualTo("2/1"), "the first epoch learned keeps the counts");

            SendAndAnswer(client, null);
            Level(client, "level_start", 1);
            Assert.That(Counts(client).Last(), Is.EqualTo("3/1"), "an answer without an epoch changes nothing");

            SendAndAnswer(client, 1766000000000);
            Level(client, "level_start", 1);
            Dictionary<string, object> start = Queued(client).Last();
            Assert.That(Props(start)["attempt"] + "/" + Props(start)["passes"], Is.EqualTo("1/0"),
                "the app's data was deleted: counted as a new install");
            Assert.That(Epoch(start), Is.EqualTo(1766000000000L));
        }

        /*
         * Scenario X1: the app's data was deleted on the server, the open session's start with it. The session ends
         * without a session_end and the next tick starts the install's first session again, with first_launch, under
         * the same install id. Killed before that tick, the next launch recovers nothing.
         */
        [Test]
        public void AnotherDataEpochStartsTheSessionAndFirstLaunchAgain()
        {
            HintDotClient client = Client(HintDotMode.Full);
            client.Start();
            client.SetConsent(true);
            Dictionary<string, object> before = Queued(client)[1];
            SendAndAnswer(client, 1765000000000);
            clock.Advance(TimeSpan.FromSeconds(5));
            client.Track("menu_open");
            SendAndRefuseAsDeleted(client, 1766000000000);

            var stored = JsonReader.TryParseObject(File.ReadAllText(Path.Combine(client.Directory, "state.json")));
            Assert.That(stored.ContainsKey("session"), Is.False, "a kill now leaves no session to recover");
            Assert.That(stored["first_launch_sent"], Is.False);

            client.Tick();
            List<Dictionary<string, object>> events = Queued(client).Where(e => (string)e["name"] != "heartbeat").ToList();
            Assert.That(Names(events), Is.EqualTo(new[] { "session_start", "first_launch" }));
            Assert.That(events.Select(e => e["session_num"]), Is.All.EqualTo(1L));
            Assert.That(events.Select(e => e["install_id"]), Is.All.EqualTo(before["install_id"]));
            Assert.That(events[0]["session_id"], Is.Not.EqualTo(before["session_id"]));
        }

        /* Scenario X1: anonymous mode has no first_launch, so the new session is its session_start alone. */
        [Test]
        public void AnotherDataEpochInAnonymousModeStartsASessionWithoutFirstLaunch()
        {
            HintDotClient client = Client(HintDotMode.Anonymous);
            client.Start();
            string before = (string)Queued(client)[0]["session_id"];
            SendAndAnswer(client, 1765000000000);
            client.Track("menu_open");
            SendAndRefuseAsDeleted(client, 1766000000000);
            client.Tick();

            List<Dictionary<string, object>> events = Queued(client);
            Assert.That(Names(events), Is.EqualTo(new[] { "session_start" }));
            Assert.That(events[0]["session_id"], Is.Not.EqualTo(before));
        }

        /* Scenario X2: nobody is playing, so no session opens until the game is in front again. */
        [Test]
        public void AnotherDataEpochWithNoSessionOpenWaitsForTheNext()
        {
            HintDotClient client = Client(HintDotMode.Full);
            client.Start();
            client.SetConsent(true);
            SendAndAnswer(client, 1765000000000);
            client.OnFocus(false);
            transport.Answer(new HttpResult(409, null, "{\"success\":false,\"code\":\"DATA_EPOCH_CHANGED\","
                + "\"args\":{\"dataEpoch\":1766000000000}}"));
            clock.Advance(SessionTracker.Timeout + TimeSpan.FromMinutes(1));
            client.Tick();
            Assert.That(Queued(client), Is.Empty, "no session opens while the game is in the background");

            client.OnFocus(true);

            List<Dictionary<string, object>> events = Queued(client).Where(e => (string)e["name"] != "heartbeat").ToList();
            Assert.That(Names(events), Is.EqualTo(new[] { "session_start", "first_launch" }));
            Assert.That(events.Select(e => e["session_num"]), Is.All.EqualTo(1L));
        }

        /*
         * Scenario X4: once an install knows the epoch every batch names it, so the server can refuse one made for
         * deleted data. Before the first answer that names one, a batch names none.
         */
        [Test]
        public void EveryBatchNamesTheDataEpochOnceKnown()
        {
            HintDotClient client = Client(HintDotMode.Anonymous);
            client.Start();
            SendAndAnswer(client, 1765000000000);
            client.Track("menu_open");
            SendAndAnswer(client, 1765000000000);
            client.Quit();

            Assert.That(transport.Body(0).ContainsKey("data_epoch"), Is.False);
            Assert.That(transport.Body(1)["data_epoch"], Is.EqualTo(1765000000000L));
        }

        /*
         * Scenario X4: after a "no" or an opt-out a message goes on its own, without the epoch the install kept while it
         * collected. Named, a reset since would refuse every such message, and the install, not collecting, would never
         * keep the new epoch.
         */
        [TestCase(false)]
        [TestCase(true)]
        public void ABatchNamesNoEpochOnceCollectingStops(bool optOut)
        {
            HintDotClient client = Client(HintDotMode.Full);
            client.Start();
            client.SetConsent(true);
            SendAndAnswer(client, 1765000000000);
            if (optOut)
            {
                client.SetOptOut(true);
            }
            else
            {
                client.SetConsent(false);
            }

            client.SendFeedback("Sent without consent");
            client.Tick();

            Dictionary<string, object> body = transport.Body(transport.Requests.Count - 1);
            Assert.That(((List<object>)body["events"]).Cast<Dictionary<string, object>>().Select(e => e["name"]),
                Is.EqualTo(new[] { FeedbackRules.EventName }));
            Assert.That(body.ContainsKey("data_epoch"), Is.False);
        }

        /*
         * Scenario X5 on quit: a message in the batch a quit sends outlives its refusal. The quit sends it again with the
         * new epoch while it has time, else the next launch does.
         */
        [TestCase(true)]
        [TestCase(false)]
        public void ARefusalForDeletedDataOnQuitKeepsTheMessages(bool online)
        {
            var quit = new FakeTransport();
            HintDotClient first = Client(HintDotMode.Full, quitTransport: quit);
            first.Start();
            first.SetConsent(true);
            SendAndAnswer(first, 1765000000000);
            first.Track("shop_open");
            first.SendFeedback("Written offline after the reset");
            quit.Results.Enqueue(new HttpResult(409, null, "{\"success\":false,\"code\":\"DATA_EPOCH_CHANGED\","
                + "\"args\":{\"dataEpoch\":1766000000000}}"));
            /* The second request is stored, or gets no answer and the message waits for the next launch. */
            quit.Results.Enqueue(online ? new HttpResult(202) : new HttpResult(0));
            first.Quit();

            Assert.That(quit.Requests, Has.Count.EqualTo(2));
            Assert.That(quit.Body(1)["data_epoch"], Is.EqualTo(1766000000000L));
            Assert.That(quit.Events(1).Select(e => e["text"]), Is.EqualTo(new[] { "Written offline after the reset" }));

            HintDotClient next = Client(HintDotMode.Full);
            next.Start();
            List<string> names = Names(Queued(next));
            Assert.That(names, Is.EqualTo(online
                ? new[] { "session_start", "first_launch" }
                : new[] { FeedbackRules.EventName, "session_start", "first_launch" }));
        }

        /*
         * Scenario X1: the refusal is the news. What was queued for the deleted data is not sent, and a refusal of
         * another kind stays a dropped batch with a warning.
         */
        [Test]
        public void ARefusalForDeletedDataDropsTheQueueWithoutAWarning()
        {
            HintDotClient client = Client(HintDotMode.Anonymous);
            client.Start();
            SendAndAnswer(client, 1765000000000);
            client.Track("menu_open");
            client.Flush();
            client.Tick();
            client.Track("map_open");
            client.Queue.Persist();
            transport.Answer(new HttpResult(409, null, "{\"success\":false,\"code\":\"DATA_EPOCH_CHANGED\","
                + "\"args\":{\"dataEpoch\":1766000000000}}"));

            Assert.That(Names(Queued(client)), Has.No.Member("map_open"), "made for the deleted data");
            Assert.That(log.Warnings, Is.Empty);

            client.Track("shop_open");
            client.Flush();
            client.Tick();
            transport.Answer(new HttpResult(409, null, "{\"success\":false,\"message\":\"Something else.\"}"));
            Assert.That(log.Warnings, Has.Some.Contains("HTTP 409"));
        }

        /* Scenario X1 on quit: the refusal of the quit's batch is the news too, and the next launch starts from it. */
        [Test]
        public void ARefusalForDeletedDataOnQuitKeepsTheNewEpochForTheNextLaunch()
        {
            var quit = new FakeTransport();
            HintDotClient first = Client(HintDotMode.Full, quitTransport: quit);
            first.Start();
            first.SetConsent(true);
            SendAndAnswer(first, 1765000000000);
            first.Track("shop_open");
            quit.Results.Enqueue(new HttpResult(409, null, "{\"success\":false,\"code\":\"DATA_EPOCH_CHANGED\","
                + "\"args\":{\"dataEpoch\":1766000000000}}"));
            first.Quit();

            Assert.That(log.Warnings, Is.Empty);
            var stored = JsonReader.TryParseObject(File.ReadAllText(Path.Combine(first.Directory, "state.json")));
            Assert.That(stored["data_epoch"], Is.EqualTo(1766000000000L));

            HintDotClient next = Client(HintDotMode.Full);
            next.Start();
            List<Dictionary<string, object>> events = Queued(next);
            Assert.That(Names(events), Is.EqualTo(new[] { "session_start", "first_launch" }), "nothing of the old data");
            Assert.That(events.Select(e => e["session_num"]), Is.All.EqualTo(1L));
        }

        /*
         * Scenario X1: an accepted batch whose answer names another epoch (the reset came while it was on its way) starts
         * again too. Its batch was stored, so the queue stays.
         */
        [Test]
        public void AnAcceptedAnswerWithAnotherEpochStartsTheSessionAgainAndKeepsTheQueue()
        {
            HintDotClient client = Client(HintDotMode.Full);
            client.Start();
            client.SetConsent(true);
            SendAndAnswer(client, 1765000000000);
            string before = (string)transport.Events(0)[0]["session_id"];
            client.Track("menu_open");
            client.Flush();
            client.Tick();
            client.Track("map_open");
            transport.Answer(new HttpResult(202, null,
                "{\"success\":true,\"data\":{\"accepted\":1,\"rejected\":0,\"refused\":[],\"data_epoch\":1766000000000}}"));
            client.Tick();

            List<Dictionary<string, object>> events = Queued(client).Where(e => (string)e["name"] != "heartbeat").ToList();
            Assert.That(Names(events), Is.EqualTo(new[] { "map_open", "session_start", "first_launch" }));
            Assert.That(events[1]["session_id"], Is.Not.EqualTo(before));
            Assert.That(events[1]["session_num"], Is.EqualTo(1L));
        }

        /* Scenario X3: the first epoch an install reads may be older than its data: nothing starts again. */
        [Test]
        public void TheFirstDataEpochKeepsTheSession()
        {
            HintDotClient client = Client(HintDotMode.Full);
            client.Start();
            client.SetConsent(true);
            string before = (string)Queued(client)[0]["session_id"];
            SendAndAnswer(client, 1765000000000);
            client.Track("menu_open");
            SendAndAnswer(client, 1765000000000);
            client.Track("map_open");

            List<Dictionary<string, object>> events = Queued(client);
            Assert.That(Names(events), Is.EqualTo(new[] { "map_open" }));
            Assert.That(events[0]["session_id"], Is.EqualTo(before));
            Assert.That(events[0]["session_num"], Is.EqualTo(1L));
        }

        /* Scenario L7: every answer names the epoch, and the same one again clears nothing. */
        [Test]
        public void TheSameDataEpochAgainKeepsTheLevelCounts()
        {
            HintDotClient client = Client(HintDotMode.Anonymous);
            client.Start();
            SendAndAnswer(client, 1765000000000);
            Level(client, "level_start", 1);
            Level(client, "level_complete", 1);
            SendAndAnswer(client, 1765000000000);
            Level(client, "level_start", 1);

            Assert.That(Counts(client).Last(), Is.EqualTo("2/1"));
        }

        /* Scenario L6: a level event the SDK could not count carries no epoch, so the game's own numbers stay its own. */
        [Test]
        public void ALevelEventWithoutRoomForTheCountsCarriesNoEpoch()
        {
            HintDotClient client = Client(HintDotMode.Anonymous);
            client.Start();
            SendAndAnswer(client, 1765000000000);
            var full = new Dictionary<string, object>();
            for (int i = 0; i < EventRules.MaxProps - 1; i++)
            {
                full["p" + i] = i;
            }

            Level(client, "level_start", 1, full);

            Assert.That(Epoch(Queued(client).Last()), Is.Null);
        }

        /* Scenario L7: an epoch that is not a whole number is no epoch: the counts and the kept one stay. */
        [Test]
        public void AnUnreadableDataEpochIsIgnored()
        {
            HintDotClient client = Client(HintDotMode.Anonymous);
            client.Start();
            Level(client, "level_start", 1);
            Level(client, "level_complete", 1);
            SendAndAnswer(client, 1765000000000);
            foreach (string named in new[] { "\"1766000000000\"", "1.5", "null", "{}" })
            {
                client.Track("ping");
                client.Flush();
                client.Tick();
                transport.Answer(new HttpResult(202, null, "{\"success\":true,\"data\":{\"data_epoch\":" + named + "}}"));
            }

            Level(client, "level_start", 1);
            Dictionary<string, object> start = Queued(client).Last();
            Assert.That(Props(start)["attempt"] + "/" + Props(start)["passes"], Is.EqualTo("2/1"));
            Assert.That(Epoch(start), Is.EqualTo(1765000000000L));
        }

        /* Scenario L3: the anonymous id changes on Monday, the counts do not. */
        [Test]
        public void AnonymousLevelCountsOutliveTheWeeklyId()
        {
            clock.UtcNow = new DateTime(2026, 11, 29, 23, 0, 0, DateTimeKind.Utc); /* a Sunday */
            HintDotClient client = Client(HintDotMode.Anonymous);
            client.Start();
            Level(client, "level_start", 1);
            Level(client, "level_complete", 1);
            string sunday = (string)Queued(client).Last()["anon_id"];

            clock.Advance(TimeSpan.FromHours(2));
            Level(client, "level_start", 1);

            Assert.That(Queued(client).Last()["anon_id"], Is.Not.EqualTo(sunday));
            Assert.That(Counts(client).Last(), Is.EqualTo("2/1"), "a replay the server could not see");
        }

        /* Scenario L4: no level, or no room under the cap: sent as the game gave it, with a warning for the room. */
        [Test]
        public void ALevelEventWithoutRoomOrLevelIsSentWithoutCounts()
        {
            HintDotClient client = Client(HintDotMode.Anonymous);
            client.Start();
            client.Track("level_start");
            var full = new Dictionary<string, object>();
            for (int i = 0; i < EventRules.MaxProps - 1; i++)
            {
                full["p" + i] = i;
            }

            Level(client, "level_start", 1, full);
            Level(client, "level_start", 1);

            Assert.That(Counts(client), Is.EqualTo(new[] { null, null, "1/0" }), "the full start was not counted");
            Assert.That(log.Warnings, Has.Exactly(1).Contains("no room"));
        }

        /* Scenario L4: levels past the cap are sent without counts, with one warning; counted ones go on. */
        [Test]
        public void LevelsPastTheCapAreNotCounted()
        {
            HintDotClient client = Client(HintDotMode.Anonymous);
            client.Start();
            for (int i = 0; i < HintDotClient.MaxCountedLevels; i++)
            {
                Level(client, "level_start", i);
            }

            Level(client, "level_start", "one more");
            Level(client, "level_start", "and another");
            Level(client, "level_start", 0);

            List<string> counts = Counts(client);
            Assert.That(counts.Skip(HintDotClient.MaxCountedLevels), Is.EqualTo(new[] { null, null, "2/0" }));
            Assert.That(log.Warnings.Count(w => w.Contains("levels are counted")), Is.EqualTo(1));

            HintDotClient next = Client(HintDotMode.Anonymous);
            client.Quit();
            next.Start();
            Level(next, "level_start", "one more");
            Assert.That(Counts(next).Last(), Is.Null, "the saved counts keep the cap");
        }
    }
}

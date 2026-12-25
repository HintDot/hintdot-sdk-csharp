using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using HintDotSdk.Core;
using NUnit.Framework;

namespace HintDotSdk.Core.Tests
{
    /* What Android's records of ended runs (ApplicationExitInfo) say of a session the game never closed. */
    public class ExitCauseTests
    {
        private const int Pid = 4242;

        private TempDir temp;
        private FakeClock clock;
        private ListLog log;

        [SetUp]
        public void SetUp()
        {
            temp = new TempDir();
            clock = new FakeClock();
            log = new ListLog();
        }

        [TearDown]
        public void TearDown()
        {
            temp.Dispose();
        }

        private HintDotClient Client(int processId, Func<IReadOnlyList<ProcessExit>> exits, bool watchHangs = false)
        {
            return TestClients.Create(temp, clock, log, new FakeTransport { Deferred = true }, HintDotMode.Anonymous,
                watchHangs: watchHangs, processId: processId, recentExits: exits);
        }

        private static ProcessExit Exit(int reason, DateTime at, int importance = 100, int pid = Pid)
        {
            return new ProcessExit { ProcessId = pid, At = at, Reason = reason, Importance = importance };
        }

        /* Leaves a session of process Pid open for a minute, optionally frozen at its end, and returns its end as the next launch sends it. */
        private Dictionary<string, object> EndAfter(Func<IReadOnlyList<ProcessExit>> exits, int pid = Pid, bool frozen = false)
        {
            HintDotClient killed = Client(pid, () => new ProcessExit[0], frozen);
            killed.Start();
            killed.Tick();
            clock.Advance(TimeSpan.FromMinutes(1));
            killed.Tick();
            for (int i = 0; frozen && i < 6; i++)
            {
                clock.Advance(TimeSpan.FromSeconds(1));
                killed.Hangs.Check();
            }

            clock.Advance(TimeSpan.FromMinutes(1));
            HintDotClient next = Client(Pid + 1, exits);
            next.Start();
            next.Queue.Persist();
            return (Dictionary<string, object>)QueueFiles.Read(Path.Combine(next.Directory, "queue"))
                .Single(e => (string)e["name"] == "session_end")["props"];
        }

        /* Scenario K11. 2 is SIGNALED, which some devices give a low-memory kill too: it stays unknown. */
        [TestCase(4, false, "crash", false)]
        [TestCase(5, true, "crash", false)]
        [TestCase(6, false, "hang", true)]
        [TestCase(3, true, "memory", false)]
        [TestCase(10, false, "user", false)]
        [TestCase(11, false, "user", false)]
        [TestCase(10, true, "hang", false)]
        [TestCase(2, false, "unknown", false)]
        [TestCase(2, true, "hang", false)]
        public void EachReasonGivesItsCause(int reason, bool stalled, string cause, bool anr)
        {
            ExitCause result = ExitCause.Of(false, Exit(reason, clock.UtcNow), stalled);

            Assert.That(result.Cause, Is.EqualTo(cause));
            Assert.That(result.Anr, Is.EqualTo(anr));
        }

        /* Scenario K11: a run the player saw is in the foreground or visible, a cached one (400) is not. */
        [TestCase(100, true)]
        [TestCase(200, true)]
        [TestCase(125, false)]
        [TestCase(400, false)]
        public void TheImportanceSaysWhetherThePlayerSawIt(int importance, bool foreground)
        {
            Assert.That(ExitCause.Of(false, Exit(6, clock.UtcNow, importance), false).Foreground, Is.EqualTo(foreground));
            Assert.That(ExitCause.Of(false, null, true).Foreground, Is.Null);
        }

        /* Scenario K11. */
        [Test]
        public void AnAnrEndsTheSessionAsAHangAndroidConfirmed()
        {
            Dictionary<string, object> end = EndAfter(() => new[] { Exit(6, clock.UtcNow) }, frozen: true);

            Assert.That(end["reason"], Is.EqualTo("recovered"));
            Assert.That(end["cause"], Is.EqualTo("hang"));
            Assert.That(end["anr"], Is.EqualTo(true));
            Assert.That(end["foreground"], Is.EqualTo(true));
            Assert.That(end.ContainsKey("stalled_at"), Is.True, "our own watch says from when");
        }

        /* Scenario K12. */
        [Test]
        public void ARecordOfAnotherRunIsIgnored()
        {
            DateTime start = clock.UtcNow;
            Dictionary<string, object> end = EndAfter(() => new[]
            {
                Exit(6, clock.UtcNow, pid: 7),
                Exit(4, start - TimeSpan.FromDays(3)),
            });

            Assert.That(end["cause"], Is.EqualTo("unknown"));
            Assert.That(end.ContainsKey("anr") || end.ContainsKey("foreground"), Is.False);
        }

        /* Scenario K13: an older SDK, or a system that keeps no records. */
        [Test]
        public void AStateWithoutAProcessIdAsksForNoRecords()
        {
            bool asked = false;
            Dictionary<string, object> end = EndAfter(() =>
            {
                asked = true;
                return new[] { Exit(6, clock.UtcNow, pid: 0) };
            }, pid: 0);

            Assert.That(end["cause"], Is.EqualTo("unknown"));
            Assert.That(asked, Is.False);
        }

        /* Scenario K14. */
        [TestCase(true)]
        [TestCase(false)]
        public void RecordsThatCannotBeReadChangeNothing(bool fails)
        {
            Dictionary<string, object> end = EndAfter(
                () => fails ? throw new InvalidOperationException("no service") : (IReadOnlyList<ProcessExit>)null, frozen: true);

            Assert.That(end["cause"], Is.EqualTo("hang"));
            Assert.That(end.ContainsKey("anr"), Is.False);
            Assert.That(log.Warnings.Any(w => w.Contains("no service")), Is.EqualTo(fails));
        }
    }
}

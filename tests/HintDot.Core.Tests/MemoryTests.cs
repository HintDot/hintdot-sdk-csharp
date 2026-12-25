using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using HintDotSdk.Core;
using NUnit.Framework;

namespace HintDotSdk.Core.Tests
{
    public class MemoryTests
    {
        private const long Mb = 1024 * 1024;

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

        private HintDotClient Client(HintDotMode mode = HintDotMode.Anonymous, bool collectMemory = true)
        {
            return TestClients.Create(temp, clock, log, transport, mode, collectMemory: collectMemory);
        }

        private static List<Dictionary<string, object>> Queued(HintDotClient client)
        {
            client.Queue.Persist();
            return QueueFiles.Read(Path.Combine(client.Directory, "queue"));
        }

        private static Dictionary<string, object> LastEnd(HintDotClient client)
        {
            return (Dictionary<string, object>)Queued(client).Last(e => (string)e["name"] == "session_end")["props"];
        }

        private static string StateOf(HintDotClient client)
        {
            return File.ReadAllText(Path.Combine(client.Directory, "state.json"));
        }

        private static IEnumerable<string> MemoryKeys(Dictionary<string, object> props)
        {
            return props.Keys.Where(k => k.StartsWith("mem_"));
        }

        /* `seconds` seconds at 50 frames each, the memory handed in on every frame. */
        private void Play(HintDotClient client, int seconds, long usedMb, long committedMb = 0)
        {
            for (int i = 0; i < seconds * 50; i++)
            {
                client.Memory(usedMb * Mb, committedMb * Mb);
                client.Tick();
                clock.Advance(TimeSpan.FromMilliseconds(20));
            }
        }

        /* Scenario M1: one reading a second, whatever the frame rate, and nothing filled in for a gap. */
        [Test]
        public void OneReadingASecondCountsAndAGapIsNotFilledIn()
        {
            var stats = new MemoryStats();
            DateTime at = clock.UtcNow;
            for (int frame = 0; frame < 700; frame++)
            {
                stats.Add(at + TimeSpan.FromMilliseconds(frame * 100 / 7.0), 100 * Mb, 0);
            }

            Assert.That(stats.Snapshot().Steps.Values.Sum(), Is.EqualTo(10), "ten seconds at 70 frames");
            stats.Add(at + TimeSpan.FromMinutes(5), 100 * Mb, 0);
            Assert.That(stats.Snapshot().Steps.Values.Sum(), Is.EqualTo(11), "the five minutes without a frame are not counted");
        }

        /* Scenario M1: a clock set back does not stop the counting. */
        [Test]
        public void AClockSetBackGoesOnCounting()
        {
            var stats = new MemoryStats();
            stats.Add(clock.UtcNow, 100 * Mb, 0);

            Assert.That(stats.Add(clock.UtcNow - TimeSpan.FromHours(1), 100 * Mb, 0), Is.True);
        }

        /* Scenarios M1 and M2: loading and unfocused seconds are in, the peak is exact, the median within a step. */
        [Test]
        public void SessionEndCarriesThePeakTheMedianAndTheSeconds()
        {
            HintDotClient client = Client();
            client.Start();
            client.SetLoading(true);
            Play(client, 2, 3001, 5000);
            client.SetLoading(false);
            Play(client, 6, 1000, 4000);
            client.OnFocus(false);
            Play(client, 3, 500, 4000);
            client.Quit();

            Dictionary<string, object> end = LastEnd(client);
            Assert.That(end["mem_peak_mb"], Is.EqualTo(3001L), "the load's peak");
            Assert.That((long)end["mem_median_mb"], Is.InRange(984L, 1016L));
            Assert.That(end["mem_seconds"], Is.EqualTo(11L));
            Assert.That(end["mem_committed_peak_mb"], Is.EqualTo(5000L));
        }

        /* Scenario M2: the median is never above the peak, though its step's middle may be. */
        [Test]
        public void TheMedianIsNotAboveThePeak()
        {
            var stats = new MemoryStats();
            stats.Add(clock.UtcNow, 97 * Mb, 0);
            var props = new Dictionary<string, object>();
            MemoryStats.AddProps(stats.Snapshot(), props);

            Assert.That(props["mem_median_mb"], Is.EqualTo(97L));
        }

        /* Scenario M3. */
        [Test]
        public void WithoutTheCommittedCounterTheRestIsSent()
        {
            HintDotClient client = Client();
            client.Start();
            Play(client, 3, 800);
            client.Quit();

            Assert.That(MemoryKeys(LastEnd(client)), Is.EquivalentTo(new[] { "mem_peak_mb", "mem_median_mb", "mem_seconds" }));
        }

        /* Scenario M4. */
        [Test]
        public void AReadingOfZeroIsNoReading()
        {
            HintDotClient client = Client();
            client.Start();
            Play(client, 3, 0, 4000);
            client.Memory(-1, -1);
            client.Quit();

            Assert.That(MemoryKeys(LastEnd(client)), Is.Empty);
        }

        /* Scenarios M5 and M6: a jump right before a crash is saved at once and sent by the next launch. */
        [Test]
        public void ARecoveredSessionSendsTheJumpRightBeforeTheCrash()
        {
            HintDotClient killed = Client();
            killed.Start();
            Play(killed, 3, 1000, 2000);
            clock.Advance(TimeSpan.FromSeconds(1));
            killed.Memory(6000 * Mb, 9000 * Mb);

            /* No tick and no quit: the process is gone. */
            HintDotClient next = Client();
            next.Start();
            Dictionary<string, object> end = LastEnd(next);
            Assert.That(end["reason"], Is.EqualTo("recovered"));
            Assert.That(end["mem_peak_mb"], Is.EqualTo(6000L));
            Assert.That(end["mem_committed_peak_mb"], Is.EqualTo(9000L));
            Assert.That((long)end["mem_median_mb"], Is.InRange(984L, 1016L));
            Assert.That(end["mem_seconds"], Is.EqualTo(4L));
        }

        /* Scenario M6: a slow rise waits for the save every 10 s. */
        [Test]
        public void ASmallRiseDoesNotWriteTheFile()
        {
            HintDotClient client = Client();
            client.Start();
            client.Memory(1000 * Mb, 0);
            string saved = StateOf(client);
            clock.Advance(TimeSpan.FromSeconds(1));
            client.Memory(1063 * Mb, 0);
            Assert.That(StateOf(client), Is.EqualTo(saved), "63 MB more");

            clock.Advance(TimeSpan.FromSeconds(1));
            client.Memory(1064 * Mb, 0);
            Assert.That(StateOf(client), Is.Not.EqualTo(saved), "64 MB more");
        }

        /* Scenario M7. */
        [Test]
        public void ANewSessionStartsWithEmptyMemory()
        {
            HintDotClient client = Client();
            client.Start();
            Play(client, 3, 6000);
            client.OnFocus(false);
            clock.Advance(TimeSpan.FromMinutes(31));
            client.OnFocus(true);
            Play(client, 3, 700);
            client.Quit();

            Assert.That(LastEnd(client)["mem_peak_mb"], Is.EqualTo(700L));
        }

        /* Scenario M8. */
        [Test]
        public void CollectMemoryOffSendsNoMemory()
        {
            HintDotClient client = Client(collectMemory: false);
            client.Start();
            Play(client, 12, 1000);
            Assert.That(StateOf(client), Does.Not.Contain("memory"));
            client.Quit();

            Assert.That(MemoryKeys(LastEnd(client)), Is.Empty);
        }

        /* Scenario M9: nothing from before a yes, and a no deletes what was saved. */
        [Test]
        public void MemoryFollowsConsent()
        {
            HintDotClient client = Client(HintDotMode.Full);
            client.Start();
            Play(client, 3, 6000);
            Assert.That(File.Exists(Path.Combine(client.Directory, "state.json")), Is.False);

            client.SetConsent(true);
            Play(client, 3, 700);
            Assert.That(StateOf(client), Does.Contain("\"peak_mb\":700"));

            client.SetConsent(false);
            Play(client, 3, 800);
            Assert.That(StateOf(client), Does.Not.Contain("memory"));
        }

        /* Scenario M10: a session left by an older SDK, and one whose memory is damaged. */
        [TestCase("")]
        [TestCase(",\"memory\":{\"peak_mb\":900,\"committed_peak_mb\":0,\"steps\":{\"x\":1}}")]
        [TestCase(",\"memory\":{\"peak_mb\":900,\"committed_peak_mb\":0,\"steps\":{\"5\":-1}}")]
        [TestCase(",\"memory\":7")]
        public void ASessionWithoutReadableMemoryIsRecoveredWithoutIt(string memory)
        {
            HintDotClient client = Client();
            Directory.CreateDirectory(client.Directory);
            File.WriteAllText(Path.Combine(client.Directory, "state.json"),
                "{\"consent\":\"unknown\",\"session\":{\"id\":\"0199d3a0-0000-7000-8000-000000000001\","
                + "\"started_at\":\"2026-11-21T11:00:00.000Z\",\"last_activity\":\"2026-11-21T11:10:00.000Z\","
                + "\"engaged_ms\":600000,\"next_seq\":5" + memory + "}}");
            client.Start();

            Dictionary<string, object> end = LastEnd(client);
            Assert.That(end["reason"], Is.EqualTo("recovered"));
            Assert.That(MemoryKeys(end), Is.Empty);
        }
    }
}

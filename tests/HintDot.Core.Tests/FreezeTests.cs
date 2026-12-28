using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using HintDotSdk.Core;
using NUnit.Framework;

namespace HintDotSdk.Core.Tests
{
    /* Freezes the game came back from. A freeze that killed the session is in HintDotClientTests and HangWatchTests. */
    public class FreezeTests
    {
        private TempDir temp;
        private FakeClock clock;
        private FakeTransport transport;

        [SetUp]
        public void SetUp()
        {
            temp = new TempDir();
            clock = new FakeClock();
            transport = new FakeTransport { Deferred = true };
        }

        [TearDown]
        public void TearDown()
        {
            temp.Dispose();
        }

        private HintDotClient Client(HintDotMode mode = HintDotMode.Anonymous)
        {
            return TestClients.Create(temp, clock, new ListLog(), transport, mode, watchHangs: true);
        }

        /* A client that has started and ticked once. */
        private HintDotClient Playing()
        {
            HintDotClient client = Client();
            client.Start();
            client.Tick();
            return client;
        }

        /* Time passes with the watch checking every half a second and the main thread silent. */
        private void Silence(HintDotClient client, double seconds)
        {
            for (int i = 0; i < seconds * 2; i++)
            {
                clock.Advance(TimeSpan.FromMilliseconds(500));
                client.Hangs?.Check();
            }
        }

        private static List<Dictionary<string, object>> Freezes(HintDotClient client)
        {
            client.Queue.Persist();
            return QueueFiles.Read(Path.Combine(client.Directory, "queue"))
                .Where(e => (string)e["name"] == HintDotClient.FreezeEvent).ToList();
        }

        private static Dictionary<string, object> Props(Dictionary<string, object> e)
        {
            return (Dictionary<string, object>)e["props"];
        }

        /* Scenario K5. */
        [Test]
        public void AFreezeThatEndsIsReportedFromItsLastTick()
        {
            HintDotClient client = Playing();
            DateTime lastTick = clock.UtcNow;

            Silence(client, 6);
            client.Tick();
            Silence(client, 0.5);
            client.Tick();

            Dictionary<string, object> freeze = Freezes(client).Single();
            Assert.That(freeze["client_timestamp"], Is.EqualTo(HintDotEvent.Iso(lastTick)));
            Assert.That(Props(freeze)["duration_ms"], Is.EqualTo(6000));
            Assert.That(Props(freeze).ContainsKey("loading"), Is.False);
        }

        /* Scenario K5. */
        [TestCase(1.5, 0)]
        [TestCase(2, 1)]
        public void AFreezeCountsFromTwoSeconds(double seconds, int expected)
        {
            HintDotClient client = Playing();

            Silence(client, seconds);
            client.Tick();

            Assert.That(Freezes(client).Count, Is.EqualTo(expected));
        }

        /* Scenario K6: the player clicks another window while the game is frozen. */
        [Test]
        public void AFreezeThatEndsWithAFocusChangeIsReported()
        {
            HintDotClient client = Playing();

            Silence(client, 4);
            client.OnFocus(false);
            client.OnFocus(true);
            client.Tick();

            Assert.That(Props(Freezes(client).Single())["duration_ms"], Is.EqualTo(4000));
        }

        /* Scenario K7: asleep, or the clock set forward. The watch did not run either. */
        [TestCase(3)]
        [TestCase(3600)]
        public void AGapTheWatchSharesIsNotAFreeze(int seconds)
        {
            HintDotClient client = Playing();
            Silence(client, 1);
            clock.Advance(TimeSpan.FromSeconds(seconds));
            client.Tick();
            Assert.That(Freezes(client), Is.Empty, "the main thread was first");

            Silence(client, 1);
            clock.Advance(TimeSpan.FromSeconds(seconds));
            Silence(client, 0.5);
            client.Tick();
            Assert.That(Freezes(client), Is.Empty, "the watch was first");
        }

        /* Scenario K8: a blocking scene load begins and ends between two ticks. */
        [Test]
        public void AFreezeWhileLoadingSaysSo()
        {
            HintDotClient client = Playing();

            client.SetLoading(true);
            Silence(client, 3);
            client.SetLoading(false);
            client.Tick();
            Silence(client, 3);
            client.Tick();

            List<Dictionary<string, object>> freezes = Freezes(client);
            Assert.That(Props(freezes[0])["loading"], Is.EqualTo(true));
            Assert.That(Props(freezes[1]).ContainsKey("loading"), Is.False, "the next one is not");
        }

        /* Scenario K9. */
        [Test]
        public void ASessionReportsTwentyFreezesAndTheNextOneCountsAfresh()
        {
            HintDotClient client = Playing();
            for (int i = 0; i < HintDotClient.MaxFreezesPerSession + 1; i++)
            {
                Silence(client, 2);
                client.Tick();
            }

            Assert.That(Freezes(client).Count, Is.EqualTo(HintDotClient.MaxFreezesPerSession));

            client.OnFocus(false);
            Silence(client, 31 * 60);
            client.OnFocus(true);
            client.Tick();
            Silence(client, 2);
            client.Tick();

            Assert.That(Freezes(client).Count, Is.EqualTo(HintDotClient.MaxFreezesPerSession + 1));
        }

        /* Scenario K10. */
        [Test]
        public void TheTimeBeforeTheFirstTickIsNotAFreeze()
        {
            HintDotClient client = Client();
            client.Start();

            Silence(client, 8);
            client.Tick();

            Assert.That(Freezes(client), Is.Empty);
        }

        /* Scenario K10. */
        [Test]
        public void AnUnfocusedGameReportsNoFreeze()
        {
            HintDotClient client = Playing();
            client.OnFocus(false);

            Silence(client, 8);
            client.OnFocus(true);
            client.Tick();

            Assert.That(Freezes(client), Is.Empty);
        }

        /* Scenario K10: the time the player took to answer, or was opted out, is not a freeze either. */
        [Test]
        public void NothingIsReportedWhileNotCollecting()
        {
            HintDotClient client = Client(HintDotMode.Full);
            client.Start();
            client.Tick();
            Silence(client, 8);
            client.SetConsent(true);
            client.Tick();
            Assert.That(Freezes(client), Is.Empty, "before the answer");

            client.SetOptOut(true);
            Silence(client, 8);
            client.Tick();
            client.SetOptOut(false);
            client.Tick();
            Assert.That(Freezes(client), Is.Empty, "opted out");
        }

        /* Scenario K10: half an hour without a tick ends the session where it began. */
        [Test]
        public void ASilenceThatTimesTheSessionOutIsNotAFreeze()
        {
            HintDotClient client = Playing();

            Silence(client, 31 * 60);
            client.Tick();

            Assert.That(Freezes(client), Is.Empty);
        }
    }
}

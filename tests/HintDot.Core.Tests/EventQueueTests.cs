using System;
using System.IO;
using System.Linq;
using HintDotSdk.Core;
using NUnit.Framework;

namespace HintDotSdk.Core.Tests
{
    public class EventQueueTests
    {
        private TempDir temp;
        private FakeClock clock;
        private ListLog log;
        private string dir;

        [SetUp]
        public void SetUp()
        {
            temp = new TempDir();
            clock = new FakeClock();
            log = new ListLog();
            dir = Path.Combine(temp.Path, "queue");
        }

        [TearDown]
        public void TearDown()
        {
            temp.Dispose();
        }

        private static string Line(int n)
        {
            return "{\"name\":\"e\",\"n\":" + n + "}";
        }

        [Test]
        public void NothingIsWrittenBeforeTheFirstEvent()
        {
            var queue = new EventQueue(dir, clock, log);
            queue.Persist();
            queue.Seal();

            Assert.That(queue.Oldest(), Is.Null);
            Assert.That(Directory.Exists(dir), Is.False);
        }

        [Test]
        public void AFileHoldsAtMostOneServerBatch()
        {
            var queue = new EventQueue(dir, clock, log);
            for (int i = 0; i < EventQueue.MaxEventsPerFile + 1; i++)
            {
                queue.Append(Line(i), false);
            }

            queue.Persist();

            Assert.That(QueueFiles.Sealed(dir), Has.Length.EqualTo(1));
            QueuedFile first = queue.Oldest();
            Assert.That(first.Lines, Has.Count.EqualTo(EventQueue.MaxEventsPerFile));
            Assert.That(File.ReadAllLines(Path.Combine(dir, "current.ndjson")), Is.EqualTo(new[] { Line(100) }));
        }

        [Test]
        public void ASealedBatchIsReadUntilDeletedAndTheNextOneFollows()
        {
            var queue = new EventQueue(dir, clock, log);
            queue.Append(Line(1), false);
            queue.Seal();
            clock.Advance(TimeSpan.FromSeconds(1));
            queue.Append(Line(2), false);
            queue.Seal();

            QueuedFile first = queue.Oldest();
            Assert.That(queue.Oldest().Name, Is.EqualTo(first.Name), "read again until deleted");
            Assert.That(first.Lines, Is.EqualTo(new[] { Line(1) }));
            queue.Delete(first);
            Assert.That(queue.Oldest().Lines, Is.EqualTo(new[] { Line(2) }));
        }

        [Test]
        public void ALineTornByACrashIsSkippedAndTheNextEventStartsAFreshLine()
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "current.ndjson"), Line(1) + "\n{\"name\":\"e\",\"n\":");

            var queue = new EventQueue(dir, clock, log);
            queue.Append(Line(3), false);
            queue.Seal();

            Assert.That(queue.Oldest().Lines, Is.EqualTo(new[] { Line(1), Line(3) }));
            Assert.That(log.Warnings, Has.Some.Contains("unreadable"));
        }

        [Test]
        public void AFileWithNothingReadableIsDeleted()
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, UuidV7.New(clock.UtcNow) + ".ndjson"), "{\"torn");

            var queue = new EventQueue(dir, clock, log);

            Assert.That(queue.Oldest(), Is.Null);
            Assert.That(QueueFiles.Sealed(dir), Is.Empty);
        }

        [Test]
        public void AQueueReopenedAfterAQuitContinuesWhereItStopped()
        {
            var before = new EventQueue(dir, clock, log);
            for (int i = 0; i < 60; i++)
            {
                before.Append(Line(i), false);
            }

            before.Persist();

            var after = new EventQueue(dir, clock, log);
            for (int i = 60; i < 100; i++)
            {
                after.Append(Line(i), false);
            }

            Assert.That(QueueFiles.Sealed(dir), Has.Length.EqualTo(1), "the 100th event closes the batch");
            Assert.That(after.Oldest().Lines, Has.Count.EqualTo(100));
        }

        [Test]
        public void BatchesOlderThanThirtyDaysAreDropped()
        {
            var queue = new EventQueue(dir, clock, log);
            queue.Append(Line(1), false);
            queue.Seal();
            clock.Advance(TimeSpan.FromDays(20));
            queue.Append(Line(2), false);
            queue.Seal();

            clock.Advance(TimeSpan.FromDays(11));

            Assert.That(queue.Oldest().Lines, Is.EqualTo(new[] { Line(2) }));
            Assert.That(QueueFiles.Sealed(dir), Has.Length.EqualTo(1));
            Assert.That(log.Warnings, Has.Some.Contains("older than 30 days"));
        }

        [Test]
        public void WhenFullTheOldestBatchesGoFirstButSessionEventsNeverPushThemOut()
        {
            long lineBytes = Line(0).Length + 1;
            var queue = new EventQueue(dir, clock, log, maxBytes: lineBytes * 3);
            for (int i = 0; i < 3; i++)
            {
                queue.Append(Line(i), false);
                queue.Seal();
                clock.Advance(TimeSpan.FromSeconds(1));
            }

            queue.Append(Line(7), true);
            queue.Seal();
            Assert.That(QueueFiles.Sealed(dir), Has.Length.EqualTo(4), "a session event goes over the cap");

            queue.Append(Line(8), false);
            queue.Persist();

            Assert.That(QueueFiles.Read(dir).Select(e => e["n"]), Is.EqualTo(new object[] { 2L, 7L, 8L }),
                "the two oldest batches made room for the ordinary event");
            Assert.That(log.Warnings, Has.Some.Contains("queue is full"));
        }

        [Test]
        public void ASplitKeepsThePlaceInTheOrder()
        {
            var queue = new EventQueue(dir, clock, log);
            for (int i = 0; i < 5; i++)
            {
                queue.Append(Line(i), false);
            }

            queue.Seal();
            clock.Advance(TimeSpan.FromSeconds(1));
            queue.Append(Line(9), false);
            queue.Seal();

            Assert.That(queue.Split(queue.Oldest()), Is.True);

            QueuedFile first = queue.Oldest();
            Assert.That(first.Lines, Is.EqualTo(new[] { Line(0), Line(1) }));
            queue.Delete(first);
            QueuedFile second = queue.Oldest();
            Assert.That(second.Lines, Is.EqualTo(new[] { Line(2), Line(3), Line(4) }));
            queue.Delete(second);
            Assert.That(queue.Oldest().Lines, Is.EqualTo(new[] { Line(9) }));
        }

        [Test]
        public void ASingleEventCannotBeSplit()
        {
            var queue = new EventQueue(dir, clock, log);
            queue.Append(Line(1), false);
            queue.Seal();

            Assert.That(queue.Split(queue.Oldest()), Is.False);
            Assert.That(queue.Oldest().Lines, Has.Count.EqualTo(1));
        }

        [Test]
        public void ClearDeletesBufferedAndStoredEvents()
        {
            var queue = new EventQueue(dir, clock, log);
            queue.Append(Line(1), false);
            queue.Seal();
            queue.Append(Line(2), false);
            queue.Persist();
            queue.Append(Line(3), false);

            queue.Clear();
            queue.Persist();

            Assert.That(queue.Count(), Is.Zero);
            Assert.That(Directory.GetFiles(dir), Is.Empty);
        }
    }
}

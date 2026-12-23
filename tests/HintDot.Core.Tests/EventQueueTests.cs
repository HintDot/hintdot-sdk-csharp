using System;
using System.Collections.Generic;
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
            held.Clear();
            locked.Clear();
        }

        /* Files another process holds open: deleting them fails, writing other files does not. */
        private readonly HashSet<string> held = new HashSet<string>(StringComparer.Ordinal);

        private void DeleteUnlessHeld(string path)
        {
            if (held.Contains(Path.GetFileName(path)))
            {
                throw new IOException("The file is used by another process.");
            }

            File.Delete(path);
        }

        /* Files another process holds open for writing too: emptying them fails as well. */
        private readonly HashSet<string> locked = new HashSet<string>(StringComparer.Ordinal);

        private void EmptyUnlessLocked(string path)
        {
            if (locked.Contains(Path.GetFileName(path)))
            {
                throw new IOException("The file is used by another process.");
            }

            File.WriteAllText(path, "");
        }

        private EventQueue Queue(long maxBytes = EventQueue.DefaultMaxBytes)
        {
            return new EventQueue(dir, clock, log, maxBytes, DeleteUnlessHeld, EmptyUnlessLocked);
        }

        /* Sends everything the queue holds, the way the dispatcher does, and returns the lines in sending order. */
        private static List<string> Drain(EventQueue queue)
        {
            queue.Seal();
            var sent = new List<string>();
            for (QueuedFile file = queue.Oldest(); file != null; file = queue.Oldest())
            {
                sent.AddRange(file.Lines);
                queue.Delete(file);
                Assert.That(sent, Has.Count.LessThan(1000), "the same batch is sent again and again");
            }

            return sent;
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

        /* Scenario Q3: batches sealed in one millisecond, or after the clock stepped back, still leave in order. */
        [Test]
        public void BatchesSealedInOneMillisecondKeepTheirOrder()
        {
            var queue = new EventQueue(dir, clock, log);
            for (int i = 0; i < 20; i++)
            {
                queue.Append(Line(i), false);
                queue.Seal();
            }

            clock.Advance(TimeSpan.FromHours(-1));
            queue.Append(Line(20), false);
            queue.Seal();

            var read = new List<string>();
            for (QueuedFile file = queue.Oldest(); file != null; file = queue.Oldest())
            {
                read.AddRange(file.Lines);
                queue.Delete(file);
            }

            Assert.That(read, Is.EqualTo(Enumerable.Range(0, 21).Select(Line)));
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

        private const string Start = "{\"name\":\"session_start\",\"n\":0}";
        private const string End = "{\"name\":\"session_end\",\"n\":3}";

        /* A queue with one sealed batch of a start, two ordinary events and an end, and room for two more. */
        private static readonly long FullCap = Start.Length + 1 + End.Length + 1 + 2 * (Line(4).Length + 1);

        private EventQueue FullQueue(out string stem)
        {
            EventQueue queue = Queue(FullCap);
            queue.Append(Start, true);
            queue.Append(Line(1), false);
            queue.Append(Line(2), false);
            queue.Append(End, true);
            queue.Seal();
            stem = Path.GetFileNameWithoutExtension(QueueFiles.Sealed(dir).Single());
            return queue;
        }

        /* A folder under the name a batch would be written to: the write fails, as on a full or locked disk. */
        private void Block(string name)
        {
            Directory.CreateDirectory(Path.Combine(dir, name));
        }

        /* Scenario Q8: a kept copy that cannot be written leaves the batch whole, over the cap, and throws nothing. */
        [Test]
        public void AKeptCopyThatCannotBeWrittenLeavesTheBatchWhole()
        {
            EventQueue queue = FullQueue(out string stem);
            Block(stem + "-k.ndjson");

            Assert.DoesNotThrow(() => queue.Append(Line(4), false));
            queue.Persist();
            Assert.That(QueueFiles.Read(dir).Select(e => e["n"]), Is.EqualTo(new object[] { 0L, 1L, 2L, 3L, 4L }),
                "nothing dropped, the queue goes past the cap");
            Assert.That(log.Warnings, Has.Some.Contains("Could not write queued batch"));

            Directory.Delete(Path.Combine(dir, stem + "-k.ndjson"));
            queue.Append(Line(5), false);
            queue.Persist();
            Assert.That(QueueFiles.Read(dir).Select(e => e["n"]), Is.EqualTo(new object[] { 0L, 3L, 4L, 5L }),
                "the next event makes room once the disk takes writes again");
        }

        /* Scenario Q8: a batch that cannot be read is not taken for an empty one: it is neither dropped nor lost. */
        [Test]
        public void ABatchThatCannotBeReadIsKept()
        {
            EventQueue queue = FullQueue(out string stem);
            string path = Path.Combine(dir, stem + ".ndjson");
            string content = File.ReadAllText(path);
            File.Delete(path);
            Directory.CreateDirectory(path);

            Assert.DoesNotThrow(() => queue.Append(Line(4), false));
            Assert.That(queue.Oldest(), Is.Null, "nothing to send while it cannot be read");

            Directory.Delete(path);
            File.WriteAllText(path, content);
            QueuedFile oldest = queue.Oldest();
            Assert.That(oldest.Name, Is.EqualTo(stem + ".ndjson"), "still queued, with its session start");
            Assert.That(oldest.Lines, Is.EqualTo(new[] { Start, Line(1), Line(2), End }));
            Assert.That(log.Warnings, Has.Some.Contains("Could not read queued batch"));
        }

        /* Scenario Q8: a half that cannot be written leaves the batch whole and no half beside it. */
        [TestCase("-a")]
        [TestCase("-b")]
        public void ASplitThatCannotWriteAHalfLeavesTheBatchWhole(string half)
        {
            var queue = new EventQueue(dir, clock, log);
            for (int i = 0; i < 4; i++)
            {
                queue.Append(Line(i), false);
            }

            queue.Seal();
            QueuedFile file = queue.Oldest();
            string stem = Path.GetFileNameWithoutExtension(file.Name);
            Block(stem + half + ".ndjson");

            Assert.That(queue.Split(file), Is.EqualTo(SplitOutcome.Failed));
            Assert.That(QueueFiles.Sealed(dir), Is.EqualTo(new[] { file.Name }), "no half is left to be sent twice");
            Assert.That(queue.Oldest().Lines, Is.EqualTo(file.Lines));
            Assert.That(queue.Count(), Is.EqualTo(4));

            Directory.Delete(Path.Combine(dir, stem + half + ".ndjson"));
            Assert.That(queue.Split(queue.Oldest()), Is.EqualTo(SplitOutcome.Split));
            Assert.That(QueueFiles.Sealed(dir), Is.EqualTo(new[] { stem + "-a.ndjson", stem + "-b.ndjson" }));
        }

        /* Scenario Q5: making room keeps the session starts and ends of the batches it empties. */
        [Test]
        public void WhenFullTheOldestBatchesKeepTheirSessionStartsAndEnds()
        {
            string start = "{\"name\":\"session_start\",\"n\":0}";
            string end = "{\"name\":\"session_end\",\"n\":3}";
            /* Room for the start, the end and two ordinary events. */
            long cap = start.Length + 1 + end.Length + 1 + 2 * (Line(4).Length + 1);
            var queue = new EventQueue(dir, clock, log, maxBytes: cap);
            queue.Append(start, true);
            queue.Append(Line(1), false);
            queue.Append(Line(2), false);
            queue.Append(end, true);
            queue.Seal();
            clock.Advance(TimeSpan.FromSeconds(1));

            queue.Append(Line(4), false);
            queue.Append(Line(5), false);
            queue.Persist();

            Assert.That(QueueFiles.Read(dir).Select(e => e["n"]), Is.EqualTo(new object[] { 0L, 3L, 4L, 5L }),
                "the ordinary events of the oldest batch made room, its start and end stay in its place");
            Assert.That(log.Warnings, Has.Some.Contains("kept its session starts and ends"));

            queue.Append(Line(6), false);
            queue.Seal();
            Assert.That(QueueFiles.Read(dir).Select(e => e["n"]), Is.EqualTo(new object[] { 0L, 3L, 4L, 5L, 6L }),
                "only the kept start and end to make room from: the event goes past the cap");

            queue.Append(Line(7), false);
            queue.Persist();
            Assert.That(QueueFiles.Read(dir).Select(e => e["n"]), Is.EqualTo(new object[] { 0L, 3L, 7L }),
                "the kept batch is not read again, the next batch of ordinary events makes room");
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

            Assert.That(queue.Split(queue.Oldest()), Is.EqualTo(SplitOutcome.Split));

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

            Assert.That(queue.Split(queue.Oldest()), Is.EqualTo(SplitOutcome.SingleEvent));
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

        /*
         * Scenario X5: clearing for deleted data keeps the lines asked for, from a refused batch, a sealed one, the batch
         * being filled and the buffer, in that order.
         */
        [Test]
        public void ClearKeepingQueuesTheKeptLinesAgainInTheirOrder()
        {
            var queue = new EventQueue(dir, clock, log);
            queue.Append(Line(2), false);
            queue.Append(Line(3), false);
            queue.Seal();
            queue.Append(Line(4), false);
            queue.Append(Line(5), false);
            queue.Persist();
            queue.Append(Line(6), false);
            queue.Append(Line(7), false);

            queue.ClearKeeping(line => (long)JsonReader.TryParseObject(line)["n"] % 2 == 0, new[] { Line(0), Line(1) });

            Assert.That(Drain(queue), Is.EqualTo(new[] { Line(0), Line(2), Line(4), Line(6) }));
        }

        /* Scenario Q9a: making room from a batch that cannot be deleted leaves it whole and no kept copy beside it. */
        [Test]
        public void MakingRoomFromABatchThatCannotBeDeletedLeavesItWhole()
        {
            EventQueue queue = FullQueue(out string stem);
            held.Add(stem + ".ndjson");

            Assert.DoesNotThrow(() => queue.Append(Line(4), false));
            queue.Persist();

            Assert.That(QueueFiles.Sealed(dir), Is.EqualTo(new[] { stem + ".ndjson" }), "the kept copy was taken back");
            Assert.That(queue.Count(), Is.EqualTo(5));
            Assert.That(Queue(FullCap).Count(), Is.EqualTo(5), "a reopened queue sees the same events");
            Assert.That(Drain(Queue(FullCap)).Count(line => line == Start), Is.EqualTo(1));
        }

        /* Scenario Q9b: a split whose original cannot be deleted leaves it whole and no half beside it. */
        [Test]
        public void ASplitWhoseBatchCannotBeDeletedLeavesItWhole()
        {
            EventQueue queue = Queue();
            for (int i = 0; i < 4; i++)
            {
                queue.Append(Line(i), false);
            }

            queue.Seal();
            QueuedFile file = queue.Oldest();
            held.Add(file.Name);

            Assert.That(queue.Split(file), Is.EqualTo(SplitOutcome.Failed));
            Assert.That(QueueFiles.Sealed(dir), Is.EqualTo(new[] { file.Name }), "the halves were taken back");
            Assert.That(queue.Count(), Is.EqualTo(4));
            Assert.That(Queue().Count(), Is.EqualTo(4), "a reopened queue sees the same events");

            held.Clear();
            Assert.That(queue.Split(queue.Oldest()), Is.EqualTo(SplitOutcome.Split), "split at a later attempt");
            Assert.That(Drain(queue), Is.EqualTo(Enumerable.Range(0, 4).Select(Line)));
        }

        /* Scenario Q9c: a kept copy that cannot be taken back is not sent while its batch is on disk. */
        [Test]
        public void AKeptCopyThatCannotBeTakenBackIsNotSent()
        {
            EventQueue queue = FullQueue(out string stem);
            held.Add(stem + ".ndjson");
            held.Add(stem + "-k.ndjson");

            queue.Append(Line(4), false);
            queue.Persist();

            Assert.That(QueueFiles.Sealed(dir), Is.EqualTo(new[] { stem + "-k.ndjson", stem + ".ndjson" }));
            Assert.That(queue.Count(), Is.EqualTo(5));
            EventQueue reopened = Queue(FullCap);
            Assert.That(reopened.Count(), Is.EqualTo(5), "a reopened queue sees the same events");
            Assert.That(reopened.Oldest().Name, Is.EqualTo(stem + ".ndjson"), "the batch is sent, not its copy");

            List<string> sent = Drain(reopened);
            Assert.That(sent.Count(line => line == Start), Is.EqualTo(1));
            Assert.That(sent, Has.Count.EqualTo(5));
            Assert.That(Drain(Queue(FullCap)), Is.Empty, "nothing comes back after another restart");

            held.Clear();
            Assert.That(Queue(FullCap).Oldest(), Is.Null);
            Assert.That(Directory.GetFiles(dir), Is.Empty, "the files are deleted once they can be");
        }

        /* Scenario Q9c: a split half that cannot be taken back is not sent while its batch is on disk. */
        [Test]
        public void ASplitHalfThatCannotBeTakenBackIsNotSent()
        {
            EventQueue queue = Queue();
            for (int i = 0; i < 4; i++)
            {
                queue.Append(Line(i), false);
            }

            queue.Seal();
            QueuedFile file = queue.Oldest();
            string stem = Path.GetFileNameWithoutExtension(file.Name);
            held.Add(file.Name);
            held.Add(stem + "-a.ndjson");

            Assert.That(queue.Split(file), Is.EqualTo(SplitOutcome.Failed));
            Assert.That(QueueFiles.Sealed(dir), Is.EqualTo(new[] { stem + "-a.ndjson", file.Name }));
            Assert.That(queue.Count(), Is.EqualTo(4));
            EventQueue reopened = Queue();
            Assert.That(reopened.Count(), Is.EqualTo(4), "a reopened queue sees the same events");
            Assert.That(Drain(reopened), Is.EqualTo(Enumerable.Range(0, 4).Select(Line)));
        }

        /* Scenario Q9d: a batch too old or with nothing readable that cannot be deleted is skipped, not read forever. */
        [Test]
        public void AnOldOrEmptyBatchThatCannotBeDeletedIsSkipped()
        {
            EventQueue queue = Queue();
            queue.Append(Line(1), false);
            queue.Seal();
            string old = QueueFiles.Sealed(dir).Single();
            clock.Advance(TimeSpan.FromDays(31));
            File.WriteAllText(Path.Combine(dir, UuidV7.New(clock.UtcNow) + ".ndjson"), "{\"torn");
            string empty = QueueFiles.Sealed(dir).Last();
            clock.Advance(TimeSpan.FromSeconds(1));
            queue.Append(Line(2), false);
            queue.Seal();
            held.Add(old);
            held.Add(empty);

            Assert.That(Queue().Oldest().Lines, Is.EqualTo(new[] { Line(2) }));
            Assert.That(QueueFiles.Sealed(dir), Has.Length.EqualTo(3), "the two are still on disk");

            held.Clear();
            EventQueue later = Queue();
            Assert.That(later.Oldest().Lines, Is.EqualTo(new[] { Line(2) }));
            Assert.That(QueueFiles.Sealed(dir), Has.Length.EqualTo(1), "deleted once they can be");
        }

        /* Scenario Q9e: a sent batch that cannot be deleted is not sent again, also after a restart. */
        [Test]
        public void ASentBatchThatCannotBeDeletedIsNotSentAgain()
        {
            EventQueue queue = Queue();
            queue.Append(Line(1), false);
            queue.Seal();
            QueuedFile file = queue.Oldest();
            held.Add(file.Name);

            queue.Delete(file);

            Assert.That(queue.Oldest(), Is.Null);
            Assert.That(queue.HasSealed(), Is.False);
            Assert.That(queue.Count(), Is.Zero);
            Assert.That(File.Exists(Path.Combine(dir, file.Name)), Is.True, "still on disk");
            EventQueue reopened = Queue();
            Assert.That(reopened.Oldest(), Is.Null, "the marker keeps it out after a restart");
            Assert.That(reopened.Count(), Is.Zero);

            held.Clear();
            Assert.That(reopened.Oldest(), Is.Null);
            Assert.That(Directory.GetFiles(dir), Is.Empty, "the batch and its marker are deleted once they can be");
        }

        /* Scenario Q9e: without its marker a sent batch that cannot be deleted is sent again after a restart, with a warning. */
        [Test]
        public void ASentBatchWithoutItsMarkerIsSentAgainAfterARestart()
        {
            EventQueue queue = Queue();
            queue.Append(Line(1), false);
            queue.Seal();
            QueuedFile file = queue.Oldest();
            held.Add(file.Name);
            Block(Path.GetFileNameWithoutExtension(file.Name) + ".done");

            queue.Delete(file);

            Assert.That(queue.Oldest(), Is.Null, "not again in this run");
            Assert.That(log.Warnings, Has.Some.Contains("will be sent again after a restart"));
            Assert.That(Queue().Oldest().Lines, Is.EqualTo(new[] { Line(1) }));
        }

        /* Scenario Q9f: a crash between writing the copies and deleting the batch leaves the batch the one to send. */
        [Test]
        public void ACrashBeforeTheBatchWentLeavesItTheOneToSend()
        {
            EventQueue queue = Queue();
            queue.Append(Start, true);
            queue.Append(Line(1), false);
            queue.Append(Line(2), false);
            queue.Append(End, true);
            queue.Seal();
            string stem = Path.GetFileNameWithoutExtension(QueueFiles.Sealed(dir).Single());
            File.WriteAllText(Path.Combine(dir, stem + "-k.ndjson"), Start + "\n" + End + "\n");
            File.WriteAllText(Path.Combine(dir, stem + "-a.ndjson"), Start + "\n" + Line(1) + "\n");
            File.WriteAllText(Path.Combine(dir, stem + "-b.ndjson"), Line(2) + "\n" + End + "\n");

            EventQueue reopened = Queue();

            Assert.That(reopened.Count(), Is.EqualTo(4));
            Assert.That(Drain(reopened), Is.EqualTo(new[] { Start, Line(1), Line(2), End }));
            Assert.That(QueueFiles.Sealed(dir), Is.Empty);
        }

        /* Scenario Q9g: files that cannot be deleted on a "no" are never sent. */
        [Test]
        public void ClearedFilesThatCannotBeDeletedAreNeverSent()
        {
            EventQueue queue = Queue();
            queue.Append(Line(1), false);
            queue.Seal();
            queue.Append(Line(2), false);
            queue.Persist();
            held.Add(QueueFiles.Sealed(dir).Single());
            held.Add("current.ndjson");

            queue.Clear();

            Assert.That(queue.Count(), Is.Zero);
            Assert.That(Drain(queue), Is.Empty);
            EventQueue reopened = Queue();
            Assert.That(reopened.Count(), Is.Zero, "a reopened queue sends nothing either");
            Assert.That(Drain(reopened), Is.Empty);
        }

        /* Scenario Q9g: a batch being filled that a "no" can neither delete nor empty is never sent. */
        [Test]
        public void AClearedBatchBeingFilledThatCannotBeEmptiedIsNeverSent()
        {
            EventQueue queue = Queue();
            queue.Append(Line(1), false);
            queue.Persist();
            held.Add("current.ndjson");
            locked.Add("current.ndjson");

            queue.Clear();

            Assert.That(queue.Count(), Is.Zero);
            Assert.That(Drain(queue), Is.Empty, "never sealed");
            queue.Append(Line(2), false);
            Assert.That(Drain(queue), Is.Empty, "a new event is not written after the old ones");
            Assert.That(queue.Count(), Is.EqualTo(1), "it waits in memory");

            held.Clear();
            locked.Clear();
            Assert.That(Drain(queue), Is.EqualTo(new[] { Line(2) }), "the file is emptied first, then written");
            Assert.That(File.Exists(Path.Combine(dir, "current.cleared")), Is.False, "the marker goes with the old events");
        }

        /* Scenario Q2: events that waited in memory past a batch are written as several batches. */
        [Test]
        public void EventsKeptInMemoryPastABatchAreWrittenAsSeveralBatches()
        {
            EventQueue queue = Queue();
            queue.Append(Line(0), false);
            queue.Persist();
            held.Add("current.ndjson");
            locked.Add("current.ndjson");
            queue.Clear();
            for (int i = 1; i <= EventQueue.MaxEventsPerFile + 50; i++)
            {
                queue.Append(Line(i), false);
            }

            held.Clear();
            locked.Clear();
            queue.Seal();

            string[] files = QueueFiles.Sealed(dir);
            Assert.That(files, Has.Length.EqualTo(2));
            Assert.That(File.ReadAllLines(Path.Combine(dir, files[0])), Has.Length.EqualTo(EventQueue.MaxEventsPerFile));
            Assert.That(File.ReadAllLines(Path.Combine(dir, files[1])), Has.Length.EqualTo(50));
            Assert.That(Drain(queue), Is.EqualTo(Enumerable.Range(1, EventQueue.MaxEventsPerFile + 50).Select(Line)));
        }

        /* Scenario Q9g: nothing is written after the cleared events while their marker cannot be deleted. */
        [Test]
        public void NothingIsWrittenWhileTheClearedMarkerStays()
        {
            EventQueue queue = Queue();
            queue.Append(Line(1), false);
            queue.Persist();
            held.Add("current.ndjson");
            locked.Add("current.ndjson");
            queue.Clear();
            held.Clear();
            locked.Clear();
            held.Add("current.cleared");

            queue.Append(Line(2), false);
            queue.Persist();

            Assert.That(File.ReadAllText(Path.Combine(dir, "current.ndjson")), Is.Empty,
                "a restart would take what is written now for cleared events");
            Assert.That(queue.Count(), Is.EqualTo(1), "it waits in memory");
            held.Clear();
            Assert.That(Drain(queue), Is.EqualTo(new[] { Line(2) }));
        }

        /* Scenario Q9g: the marker keeps the batch being filled out of sending after a restart. */
        [Test]
        public void AClearedBatchBeingFilledStaysOutAfterARestart()
        {
            EventQueue queue = Queue();
            queue.Append(Line(1), false);
            queue.Persist();
            held.Add("current.ndjson");
            locked.Add("current.ndjson");
            queue.Clear();

            EventQueue reopened = Queue();
            Assert.That(reopened.Count(), Is.Zero);
            Assert.That(Drain(reopened), Is.Empty, "still neither deleted nor emptied: never sent");

            held.Clear();
            locked.Clear();
            EventQueue later = Queue();
            later.Append(Line(2), false);
            Assert.That(Drain(later), Is.EqualTo(new[] { Line(2) }));
            Assert.That(File.Exists(Path.Combine(dir, "current.cleared")), Is.False, "the marker goes with the old events");
        }
    }
}

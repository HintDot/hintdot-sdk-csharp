using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using HintDotSdk.Core;
using NUnit.Framework;

namespace HintDotSdk.Core.Tests
{
    /* Writes the parts of a minidump Minidump reads: header, stream directory, exception, module list. */
    internal static class DumpFile
    {
        public const ulong D3dBase = 0x7FF810000000;

        public static void Write(string path, DateTime at, uint code, ulong address, ulong[] parameters)
        {
            var modules = new[]
            {
                ("C:\\Program Files\\Game\\UnityPlayer.dll", 0x7FF800000000UL, 0x2000000U),
                ("C:\\Windows\\System32\\d3d11.dll", D3dBase, 0x400000U),
            };
            using (var stream = new MemoryStream())
            using (var w = new BinaryWriter(stream))
            {
                const uint directoryAt = 32;
                const uint exceptionAt = directoryAt + 3 * 12;
                const uint modulesAt = exceptionAt + 168;
                uint namesAt = modulesAt + 4 + (uint)modules.Length * 108;

                w.Write(0x504D444DU);
                w.Write(0xA793U);
                w.Write(3U);
                w.Write(directoryAt);
                w.Write(0U);
                w.Write((uint)new DateTimeOffset(at).ToUnixTimeSeconds());
                w.Write(0UL);

                w.Write(3U); w.Write(0U); w.Write(0U); /* a thread list, not read */
                w.Write(6U); w.Write(168U); w.Write(exceptionAt);
                w.Write(4U); w.Write(4U + (uint)modules.Length * 108); w.Write(modulesAt);

                w.Write(1234U);
                w.Write(0U);
                w.Write(code);
                w.Write(0U);
                w.Write(0UL);
                w.Write(address);
                w.Write((uint)parameters.Length);
                w.Write(0U);
                for (int i = 0; i < 15; i++)
                {
                    w.Write(i < parameters.Length ? parameters[i] : 0UL);
                }

                w.Write(0UL); /* ThreadContext */

                w.Write((uint)modules.Length);
                uint nameAt = namesAt;
                var names = new List<byte[]>();
                foreach ((string name, ulong baseOfImage, uint size) in modules)
                {
                    byte[] bytes = Encoding.Unicode.GetBytes(name);
                    names.Add(bytes);
                    w.Write(baseOfImage);
                    w.Write(size);
                    w.Write(0U);
                    w.Write(0U);
                    w.Write(nameAt);
                    w.Write(new byte[52 + 8 + 8 + 16]);
                    nameAt += 4 + (uint)bytes.Length + 2;
                }

                foreach (byte[] bytes in names)
                {
                    w.Write((uint)bytes.Length);
                    w.Write(bytes);
                    w.Write((ushort)0);
                }

                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllBytes(path, stream.ToArray());
            }
        }
    }

    public class MinidumpTests
    {
        private TempDir temp;

        [SetUp]
        public void SetUp()
        {
            temp = new TempDir();
        }

        [TearDown]
        public void TearDown()
        {
            temp.Dispose();
        }

        [Test]
        public void AnAccessViolationNamesTheModuleTheOffsetAndWhatWasAccessed()
        {
            string dump = Path.Combine(temp.Path, "crash.dmp");
            var at = new DateTime(2026, 11, 22, 19, 57, 9, DateTimeKind.Utc);
            DumpFile.Write(dump, at, Minidump.AccessViolation, DumpFile.D3dBase + 0x2F41A, new[] { 0UL, 0x18UL });

            CrashInfo crash = Minidump.TryRead(dump);

            Assert.That(crash.At, Is.EqualTo(at));
            Assert.That(crash.Code, Is.EqualTo(0xC0000005));
            Assert.That(crash.Module, Is.EqualTo("d3d11.dll"), "the file name only: the folder may hold the user's name");
            Assert.That(crash.Offset, Is.EqualTo(0x2F41AUL));
            Assert.That(crash.Access, Is.EqualTo("read"));
            Assert.That(crash.Target, Is.EqualTo(0x18UL));
        }

        [Test]
        public void AnAddressOutsideEveryModuleKeepsTheAbsoluteAddress()
        {
            string dump = Path.Combine(temp.Path, "crash.dmp");
            DumpFile.Write(dump, DateTime.UtcNow, 0xC00000FD, 0x1234, new ulong[0]);

            CrashInfo crash = Minidump.TryRead(dump);

            Assert.That(crash.Code, Is.EqualTo(0xC00000FD));
            Assert.That(crash.Module, Is.Null);
            Assert.That(crash.Offset, Is.EqualTo(0x1234UL));
            Assert.That(crash.Access, Is.Null);
        }

        [Test]
        public void AFileThatIsNotADumpOrIsCutShortReadsAsNothing()
        {
            string text = Path.Combine(temp.Path, "error.log");
            Directory.CreateDirectory(temp.Path);
            File.WriteAllText(text, "not a dump at all, but long enough to have a header");
            string cut = Path.Combine(temp.Path, "cut.dmp");
            DumpFile.Write(cut, DateTime.UtcNow, Minidump.AccessViolation, 1, new ulong[0]);
            File.WriteAllBytes(cut, File.ReadAllBytes(cut).AsSpan(0, 60).ToArray());

            Assert.That(Minidump.TryRead(text), Is.Null);
            Assert.That(Minidump.TryRead(cut), Is.Null);
            Assert.That(Minidump.TryRead(Path.Combine(temp.Path, "missing.dmp")), Is.Null);
        }

        [Test]
        public void TheNewestCrashOfTheSessionIsFoundBesideThisRunsFolder()
        {
            var start = new DateTime(2026, 11, 22, 19, 56, 32, DateTimeKind.Utc);
            string crashes = Path.Combine(temp.Path, "Crashes");
            DumpFile.Write(Path.Combine(crashes, "Crash_2026-11-20_100000000", "crash.dmp"), start.AddDays(-2),
                Minidump.AccessViolation, 1, new ulong[0]);
            DumpFile.Write(Path.Combine(crashes, "Crash_2026-11-22_195709000", "crash.dmp"), start.AddSeconds(37),
                0xC0000409, 2, new ulong[0]);
            string thisRun = Path.Combine(crashes, "Crash_2026-11-22_201000000");

            CrashInfo found = CrashReports.FindBetween(thisRun, start, start.AddMinutes(12));

            Assert.That(found.Code, Is.EqualTo(0xC0000409));
            Assert.That(CrashReports.FindBetween(crashes, start, start.AddMinutes(12)).Code, Is.EqualTo(0xC0000409),
                "the Crashes folder itself works too");
            Assert.That(CrashReports.FindBetween(thisRun, start.AddMinutes(1), start.AddMinutes(12)), Is.Null,
                "a crash before the session is an older run's");
            Assert.That(CrashReports.FindBetween(null, start, start.AddMinutes(12)), Is.Null);
            Assert.That(CrashReports.FindBetween(Path.Combine(temp.Path, "none"), start, start.AddMinutes(12)), Is.Null);
        }
    }

    public class CrashLogTests
    {
        /* The end of a real Player.log from a forced crash (Unity 6000.6.8f1, IL2CPP), shortened, the user renamed. */
        public const string Sample = @"Loading scene Corridor02 (additive)
Unloading 412 unused Assets to reduce memory usage. Loaded Objects now: 9001.

DevFaults: crashing now.
SampleGame.Gameplay.Diagnostics.DevFaults:Crash()

Forcing a crash -- Intentionally Dereferencing NULL pointer
Crash!!!
SymInit: Symbol-SearchPath: '.;C:\Users\Jane Doe\Games\SampleGame;C:/Users/Jane Doe/Games/SampleGame/SampleGame_Data/Plugins\x86_64'
C:\WINDOWS\System32\KERNELBASE.dll:KERNELBASE.dll (00007FFCA57F0000), size: 4231168 (result: 0), SymType: '-deferred-', PDB: ''

========== OUTPUTTING STACK TRACE ==================

0x00007FFCA58B569A (KERNELBASE) RaiseException
SymInit: Symbol-SearchPath: '.;C:\Users\Jane Doe\Games\SampleGame'
C:\Users\Jane Doe\Games\SampleGame\UnityPlayer.dll:UnityPlayer.dll (00007FFB6C930000), size: 99196928 (result: 0)
  ERROR: SymGetSymFromAddr64, GetLastError: 'Attempt to access invalid address.' (Address: 00007FFB6E108CD3)
0x00007FFB6E108CD3 (UnityPlayer) (function-name not available)
0x00007FFB69E27A68 (GameAssembly) [C:\Users\Jane Doe\Projects\Game\Library\Bee\il2cppOutput\cpp\Assembly-CSharp__3.cpp:26223] U3CAfterU3Ed__4_MoveNext_m9A9
0x00007FFB69D15B0D (GameAssembly) [C:\Program Files\Unity\Hub\Editor\6000.6.8f1\Editor\Data\il2cpp\libil2cpp\vm\Runtime.cpp:597] il2cpp::vm::Runtime::InvokeWithThrow
0x00007FFCA8139C5C (ntdll) RtlUserThreadStart

========== END OF STACKTRACE ===========

A crash has been intercepted by the crash handler. For call stack and other details, see the latest crash report generated in:
 * C:/Users/Jane Doe/AppData/Local/Temp/DefaultCompany/sample-game/Crashes";

        private TempDir temp;

        [SetUp]
        public void SetUp()
        {
            temp = new TempDir();
            Directory.CreateDirectory(temp.Path);
        }

        [TearDown]
        public void TearDown()
        {
            temp.Dispose();
        }

        private void Read(string text, out string stack, out string log)
        {
            string path = Path.Combine(temp.Path, "Player.log");
            File.WriteAllText(path, text);
            CrashLog.Read(path, out stack, out log);
        }

        [Test]
        public void TheStackIsUnitysFramesWithoutAddressesOrFolders()
        {
            Read(Sample, out string stack, out string _);

            Assert.That(stack.Split('\n'), Is.EqualTo(new[]
            {
                "KERNELBASE RaiseException",
                "UnityPlayer (function-name not available)",
                "GameAssembly [Assembly-CSharp__3.cpp:26223] U3CAfterU3Ed__4_MoveNext_m9A9",
                "GameAssembly [Runtime.cpp:597] il2cpp::vm::Runtime::InvokeWithThrow",
                "ntdll RtlUserThreadStart",
            }));
        }

        [Test]
        public void TheLogIsTheLinesBeforeTheCrashWithNoUserName()
        {
            Read(Sample, out string _, out string log);

            Assert.That(log.Split('\n'), Is.EqualTo(new[]
            {
                "Loading scene Corridor02 (additive)",
                "Unloading 412 unused Assets to reduce memory usage. Loaded Objects now: 9001.",
                "DevFaults: crashing now.",
                "Forcing a crash -- Intentionally Dereferencing NULL pointer",
            }));
        }

        [Test]
        public void APathWithSpacesLosesEveryFolder()
        {
            Assert.That(CrashLog.Scrub("loaded C:\\Users\\Jane Doe\\Games\\a b\\Game.dll now"), Is.EqualTo("loaded Game.dll now"));
            Assert.That(CrashLog.Scrub("save to /Users/jane/Library/save.json"), Is.EqualTo("save to save.json"));
            Assert.That(CrashLog.Scrub("no path here: 12:30"), Is.EqualTo("no path here: 12:30"));
        }

        /*
         * Scenario P5: every absolute path is cut to its file name, wherever it is mounted. A URL keeps its address
         * without the query and fragment, a file URL is cut as a path. Relative paths, dates and ratios stay. The
         * same table is in the JS and Flutter SDKs.
         */
        [TestCase("/media/alice/backup/game/save.dat", "save.dat")]
        [TestCase("/run/media/alice/SD/game/save.dat", "save.dat")]
        [TestCase("/root/game/save.dat", "save.dat")]
        [TestCase("/opt/games/alice/save.dat", "save.dat")]
        [TestCase("/storage/emulated/0/Android/data/com.game/files/save.dat", "save.dat")]
        [TestCase("/data/user/0/com.game/files/save.dat", "save.dat")]
        [TestCase("/var/mobile/Containers/Data/Application/A1B2/Documents/save.dat", "save.dat")]
        [TestCase("save to /Users/jane/Library/save.json", "save to save.json")]
        [TestCase("open '/mnt/data/alice/save.dat'", "open 'save.dat'")]
        [TestCase("at foo (/home/alice/game/main.js:12:5)", "at foo (main.js:12:5)")]
        [TestCase("loaded C:\\Users\\Jane Doe\\Games\\a b\\Game.dll now", "loaded Game.dll now")]
        [TestCase("D:/Games/alice/save.dat failed", "save.dat failed")]
        [TestCase("\\\\nas\\alice\\game\\save.dat", "save.dat")]
        [TestCase("loaded https://cdn.example.com/assets/level1.json ok", "loaded https://cdn.example.com/assets/level1.json ok")]
        [TestCase("GET http://localhost:8080/api/v1/events failed", "GET http://localhost:8080/api/v1/events failed")]
        [TestCase("url(https://x.com/a/b.png)", "url(https://x.com/a/b.png)")]
        [TestCase("https://api.example.com/v1/save?token=abc123#top done", "https://api.example.com/v1/save done")]
        [TestCase("file:///home/alice/game/index.html", "index.html")]
        [TestCase("file:///C:/Users/alice/game/index.html?x=1", "index.html")]
        [TestCase("GET /api/v1/events 404", "GET events 404")]
        [TestCase("relative assets/levels/1.json and ../levels/2.json", "relative assets/levels/1.json and ../levels/2.json")]
        [TestCase("date 12/18/2026, ratio 1/2, and/or", "date 12/18/2026, ratio 1/2, and/or")]
        [TestCase("the root / and /tmp alone, //comment", "the root / and /tmp alone, //comment")]
        [TestCase("no path here: 12:30", "no path here: 12:30")]
        [TestCase("https://[::1]:5173/api?token=demo", "https://[::1]:5173/api")]
        [TestCase("https://example.com/api?filter[]=a&token=demo", "https://example.com/api")]
        [TestCase("url(https://x.test/a?token=demo),next()", "url(https://x.test/a),next()")]
        [TestCase("https://x.test/a?filter=)&token=demo", "https://x.test/a")]
        [TestCase("https://x.test/a?filter=]&token=demo", "https://x.test/a")]
        [TestCase("(see https://x.com/a?token=1)", "(see https://x.com/a)")]
        [TestCase("open 'https://x.com/a?t=1' now", "open 'https://x.com/a' now")]
        [TestCase("https://x.com/a?filter='x'&token=1 done", "https://x.com/a done")]
        [TestCase("fetch https://x.com/a?t=1 from /home/alice/x.txt", "fetch https://x.com/a from x.txt")]
        [TestCase("copy /home/alice/source.txt to /mnt/backup/dest.txt", "copy source.txt to dest.txt")]
        [TestCase("copy C:\\a\\src.txt to D:\\b\\dest.txt", "copy src.txt to dest.txt")]
        [TestCase("/mnt/save:alice/slot.dat", "slot.dat")]
        [TestCase("/Volumes/Untitled 1/game/save.dat", "save.dat")]
        public void EveryAbsolutePathIsCutAndUrlsLoseOnlyTheirQuery(string line, string kept)
        {
            Assert.That(CrashLog.Scrub(line), Is.EqualTo(kept));
        }

        [Test]
        public void ALogWithoutACrashOrNoLogGivesNothing()
        {
            Read("Loading scene\nQuit\n", out string stack, out string log);
            Assert.That(stack, Is.Empty);
            Assert.That(log, Is.Empty);

            CrashLog.Read(Path.Combine(temp.Path, "missing.log"), out stack, out log);
            Assert.That(stack, Is.Empty);
            Assert.That(log, Is.Empty);
        }

        [Test]
        public void TheLogKeepsItsLastLines()
        {
            var text = new System.Text.StringBuilder();
            for (int i = 0; i < 100; i++)
            {
                text.Append("line ").Append(i).Append('\n');
            }

            text.Append("Crash!!!\n========== OUTPUTTING STACK TRACE ==================\n0x1 (ntdll) X\n");
            Read(text.ToString(), out string _, out string log);

            string[] lines = log.Split('\n');
            Assert.That(lines.Length, Is.EqualTo(CrashLog.MaxLines));
            Assert.That(lines[lines.Length - 1], Is.EqualTo("line 99"));
        }
    }

    public class HangWatchTests
    {
        private FakeClock clock;
        private List<DateTime> stalls;
        private HangWatch watch;

        [SetUp]
        public void SetUp()
        {
            clock = new FakeClock();
            stalls = new List<DateTime>();
            watch = new HangWatch(clock, since =>
            {
                stalls.Add(since);
                return true;
            });
        }

        private void CheckEverySecond(int seconds)
        {
            for (int i = 0; i < seconds; i++)
            {
                clock.Advance(TimeSpan.FromSeconds(1));
                watch.Check();
            }
        }

        [Test]
        public void FiveSecondsWithoutATickIsOneStallFromTheLastTick()
        {
            DateTime lastTick = clock.UtcNow;
            watch.Beat(lastTick, true);

            CheckEverySecond(4);
            Assert.That(stalls, Is.Empty);
            CheckEverySecond(6);

            Assert.That(stalls, Is.EqualTo(new[] { lastTick }), "once per freeze");
            watch.Beat(clock.UtcNow, true);
            CheckEverySecond(5);
            Assert.That(stalls.Count, Is.EqualTo(2), "a new freeze after a tick is reported again");
        }

        [Test]
        public void AnUnfocusedGameIsNotWatched()
        {
            watch.Beat(clock.UtcNow, false);

            CheckEverySecond(20);

            Assert.That(stalls, Is.Empty);
        }

        [Test]
        public void ASuspendedMachineIsNotAFreeze()
        {
            watch.Beat(clock.UtcNow, true);
            CheckEverySecond(2);

            clock.Advance(TimeSpan.FromHours(1));
            watch.Check();
            CheckEverySecond(3);

            Assert.That(stalls, Is.Empty, "the count starts again after the gap");
        }

        [Test]
        public void AStallThatCouldNotBeRecordedIsOfferedAgain()
        {
            int offers = 0;
            var refusing = new HangWatch(clock, _ => ++offers > 1);
            refusing.Beat(clock.UtcNow, true);

            for (int i = 0; i < 7; i++)
            {
                clock.Advance(TimeSpan.FromSeconds(1));
                refusing.Check();
            }

            Assert.That(offers, Is.EqualTo(2));
        }
    }
}

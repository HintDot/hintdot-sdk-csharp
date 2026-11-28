using System.Collections.Generic;
using System.Linq;
using HintDotSdk.Core;
using NUnit.Framework;

namespace HintDotSdk.Core.Tests
{
    /* StackParser's frames and ErrorKey's rule. The key cases match the server's own tests of the rule. */
    public class ErrorKeyTests
    {
        [Test]
        public void AUnityStackBecomesFramesWithTheGameMarkedInApp()
        {
            List<StackFrame> frames = StackParser.Parse("UnityEngine.Debug.LogException (System.Exception exception)\n"
                + "Game.Inventory.Equip (Game.Item item) (at Assets/Scripts/Inventory.cs:118)\n"
                + "UnityEngine.Events.InvokableCall.Invoke () (at <00000000000000000000000000000000>:0)\n");
            Assert.That(frames.Select(f => (f.Function, f.InApp)), Is.EqualTo(new[]
            {
                ("UnityEngine.Debug.LogException", false), ("Game.Inventory.Equip", true),
                ("UnityEngine.Events.InvokableCall.Invoke", false),
            }));
            Assert.That(frames[1].File, Is.EqualTo("Inventory.cs"));
            Assert.That(frames[1].Line, Is.EqualTo(118));
            Assert.That(frames[2].File, Is.Null, "IL2CPP's frame without a source");
            Assert.That(ErrorKey.Frame(frames), Is.EqualTo("Game.Inventory.Equip"));
        }

        [Test]
        public void ADotNetStackAndUnitysLogFormGiveTheSameKey()
        {
            List<StackFrame> dotNet = StackParser.Parse(
                "   at Game.Inventory.Equip(Item item) in C:\\src\\Inventory.cs:line 118\r\n");
            Assert.That(ErrorKey.Frame(dotNet), Is.EqualTo("Game.Inventory.Equip"));
            Assert.That(dotNet[0].File, Is.EqualTo("Inventory.cs"), "the folder is left out");
            Assert.That(dotNet[0].Line, Is.EqualTo(118));
            Assert.That(ErrorKey.Frame(StackParser.Parse(
                    "UnityEngine.StackTraceUtility:ExtractStringFromExceptionInternal (object)\n"
                    + "Game.Inventory:Equip (Game.Item)")),
                Is.EqualTo("Game.Inventory.Equip"), "Unity's log form");
        }

        [Test]
        public void AStackOfOnlyEngineFramesOrNoneHasNoKey()
        {
            Assert.That(ErrorKey.Frame(StackParser.Parse("System.Linq.Enumerable.First ()\nUnityEngine.Object.Instantiate ()")),
                Is.Empty);
            Assert.That(StackParser.Parse(""), Is.Empty);
            Assert.That(StackParser.Parse(null), Is.Empty);
            Assert.That(ErrorKey.Frame(null), Is.Empty);
        }

        [Test]
        public void ALongFunctionIsCutAndADeepStackStopsAtTheLimit()
        {
            string method = "Game." + new string('A', 400);
            Assert.That(StackParser.Parse(method + " ()")[0].Function, Has.Length.EqualTo(EventRules.MaxValueLength));
            string deep = string.Concat(Enumerable.Repeat("Game.Loop.Step ()\n", 300));
            Assert.That(StackParser.Parse(deep), Has.Count.EqualTo(StackParser.MaxFrames));
        }

        [Test]
        public void TheMessageKeyMasksQuotedTextIdsAndNumbers()
        {
            Assert.That(ErrorKey.Message("The given key 'shop.bundle_offer' was not present"),
                Is.EqualTo("The given key '*' was not present"));
            Assert.That(ErrorKey.Message("Request \"load\" failed after 45.5 s, id 0x1F"),
                Is.EqualTo("Request '*' failed after # s, id *"));
            Assert.That(ErrorKey.Message("Session 0190a1b2-c3d4-7e5f-8a9b-0c1d2e3f4a5b ended, hash deadbeefdeadbeef01"),
                Is.EqualTo("Session * ended, hash *"));
            Assert.That(ErrorKey.Message("Index 4 out of range 0..3"), Is.EqualTo("Index # out of range #..#"));
            Assert.That(ErrorKey.Message(new string('x', 250)), Has.Length.EqualTo(ErrorKey.MaxMessage));
            Assert.That(ErrorKey.Message(null), Is.Empty);
        }

        [Test]
        public void AFrameIsWrittenAsTheServerReadsIt()
        {
            var frame = new StackFrame { Function = "Game.Inventory.Equip", File = "Inventory.cs", Line = 118, InApp = true };
            Assert.That(JsonWriter.Write(frame.ToJson()),
                Is.EqualTo("{\"function\":\"Game.Inventory.Equip\",\"file\":\"Inventory.cs\",\"line\":118,\"in_app\":true}"));
            Assert.That(JsonWriter.Write(new StackFrame { Function = "System.X" }.ToJson()),
                Is.EqualTo("{\"function\":\"System.X\",\"in_app\":false}"));
        }
    }
}

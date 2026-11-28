using System;
using System.Collections.Generic;
using HintDotSdk.Core;
using NUnit.Framework;

namespace HintDotSdk.Core.Tests
{
    public class JsonAndRulesTests
    {
        [Test]
        public void ValuesSurviveAWriteAndARead()
        {
            var value = new Dictionary<string, object>
            {
                ["text"] = "quote \" slash \\ tab \t line\nend",
                ["whole"] = 42L,
                ["real"] = 1.5,
                ["yes"] = true,
                ["none"] = null,
                ["list"] = new List<object> { 1L, "two" },
            };

            var back = (Dictionary<string, object>)JsonReader.Parse(JsonWriter.Write(value));

            Assert.That(back["text"], Is.EqualTo(value["text"]));
            Assert.That(back["whole"], Is.EqualTo(42L));
            Assert.That(back["real"], Is.EqualTo(1.5));
            Assert.That(back["yes"], Is.EqualTo(true));
            Assert.That(back["none"], Is.Null);
            Assert.That(back["list"], Is.EqualTo(new List<object> { 1L, "two" }));
        }

        [Test]
        public void AnEventIsAlwaysOneLine()
        {
            string separators = "a" + (char)0x2028 + "b" + (char)0x2029 + "c\r\nd";
            string json = JsonWriter.Write(new Dictionary<string, object> { ["s"] = separators });

            Assert.That(json, Does.Not.Contain("\n").And.Not.Contain("\r").And.Not.Contain(((char)0x2028).ToString()));
            Assert.That(((Dictionary<string, object>)JsonReader.Parse(json))["s"], Is.EqualTo(separators));
        }

        [Test]
        public void NumbersAreWrittenTheSameInEveryCulture()
        {
            System.Globalization.CultureInfo before = System.Globalization.CultureInfo.CurrentCulture;
            System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("de-DE");
            try
            {
                Assert.That(JsonWriter.Write(1.25), Is.EqualTo("1.25"));
                Assert.That(JsonWriter.Write(double.NaN), Is.EqualTo("null"));
            }
            finally
            {
                System.Globalization.CultureInfo.CurrentCulture = before;
            }
        }

        [TestCase("{\"a\":1")]
        [TestCase("{\"event_id\":\"01")]
        [TestCase("[1,2]")]
        [TestCase("")]
        [TestCase("{\"a\":1}x")]
        public void ATornOrForeignLineIsNotAnObject(string line)
        {
            Assert.That(JsonReader.TryParseObject(line), Is.Null);
        }

        [Test]
        public void TheServersNameRulesAreCheckedBeforeQueueing()
        {
            Assert.That(EventRules.TryPrepare("level_complete", null, out _, out _), Is.True);
            Assert.That(EventRules.TryPrepare("level complete", null, out _, out string badName), Is.False);
            Assert.That(badName, Does.Contain("level complete"));
            Assert.That(EventRules.TryPrepare(new string('a', 65), null, out _, out _), Is.False);
            Assert.That(EventRules.TryPrepare("ok", new Dictionary<string, object> { ["bad key"] = 1 }, out _,
                out string badKey), Is.False);
            Assert.That(badKey, Does.Contain("bad key"));

            var many = new Dictionary<string, object>();
            for (int i = 0; i < 31; i++)
            {
                many["p" + i] = i;
            }

            Assert.That(EventRules.TryPrepare("ok", many, out _, out _), Is.False);
        }

        [Test]
        public void LongTextIsCutAndNestedValuesBecomeText()
        {
            var props = new Dictionary<string, object>
            {
                ["long"] = new string('x', 300),
                ["nested"] = new Dictionary<string, object> { ["a"] = 1 },
                ["number"] = 7,
            };

            Assert.That(EventRules.TryPrepare("ok", props, out Dictionary<string, object> clean, out _), Is.True);
            Assert.That(((string)clean["long"]).Length, Is.EqualTo(256));
            Assert.That(clean["nested"], Is.EqualTo("{\"a\":1}"));
            Assert.That(clean["number"], Is.EqualTo(7));
        }

        [Test]
        public void UuidV7CarriesItsTimeAndSortsByIt()
        {
            var early = new DateTime(2026, 11, 21, 12, 0, 0, 123, DateTimeKind.Utc);
            string first = UuidV7.New(early);
            string second = UuidV7.New(early.AddMilliseconds(5));

            Assert.That(first[14], Is.EqualTo('7'), "version nibble");
            Assert.That(Guid.TryParse(first, out _), Is.True);
            Assert.That(UuidV7.TimeOf(first), Is.EqualTo(early));
            Assert.That(string.CompareOrdinal(first, second), Is.LessThan(0));
        }
    }
}

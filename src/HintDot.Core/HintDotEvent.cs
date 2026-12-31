using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace HintDotSdk.Core
{
    /// <summary>
    /// One event as the SDK queues and sends it: an object of the server's
    /// <c>POST /v1/events</c> <c>events</c> array.
    /// </summary>
    public sealed class HintDotEvent
    {
        /// <summary>A UUID v7 chosen here, so the server can drop a resent copy.</summary>
        public string EventId;

        /// <summary>The event name, already checked by <see cref="EventRules"/>.</summary>
        public string Name;

        /// <summary>The device time the event happened at, UTC.</summary>
        public DateTime ClientTime;

        /// <summary>The install id in full mode. <c>null</c> in anonymous mode.</summary>
        public string InstallId;

        /// <summary>
        /// The device's random id for the week, sent instead of <see cref="InstallId"/> when there is none.
        /// <c>null</c> otherwise, and then not sent.
        /// </summary>
        public string AnonId;

        /// <summary>
        /// The SDK session the event belongs to. <c>null</c> only for a player's message sent without consent, and then
        /// neither it nor <see cref="Seq"/> is sent.
        /// </summary>
        public string SessionId;

        /// <summary>The event's number within its session, from 0.</summary>
        public long Seq;

        /// <summary>The game's version. Empty when unknown. <c>null</c> is not sent.</summary>
        public string AppVersion;

        /// <summary>The platform tag (<c>windows</c>, <c>macos</c>, <c>linux</c>). <c>null</c> is not sent.</summary>
        public string Platform;

        /// <summary>The game engine's name (<c>unity</c>). Empty when unknown, and then not sent.</summary>
        public string Engine;

        /// <summary>The engine's version. Empty when unknown, and then not sent.</summary>
        public string EngineVersion;

        /// <summary>
        /// The install's number of the session the event belongs to, from 1, in full mode. 0 in anonymous
        /// mode, and then not sent.
        /// </summary>
        public long SessionNum;

        /// <summary>Custom properties, already checked by <see cref="EventRules"/>. May be empty, never null.</summary>
        public IDictionary<string, object> Props = new Dictionary<string, object>();

        /// <summary>
        /// The stack trace of an <c>error</c> or <c>crash</c> event, at most <see cref="EventRules.MaxStackLength"/>
        /// characters. <c>null</c> or empty for every other event, and then not sent.
        /// </summary>
        public string Stack;

        /// <summary>
        /// The frames of an <c>error</c> event's stack (<see cref="StackParser"/>), which the server groups
        /// it by. <c>null</c> or empty for every other event, and then not sent.
        /// </summary>
        public IList<StackFrame> Frames;

        /// <summary>
        /// The log lines a <c>crash</c> event's run wrote before it crashed, at most
        /// <see cref="CrashLog.MaxLogLength"/> characters. <c>null</c> or empty otherwise, and then not sent.
        /// </summary>
        public string Log;

        /// <summary>
        /// The app's data epoch the event's level counts were made for (<see cref="SdkState.DataEpoch"/>): the server
        /// drops the counts when the app's data was deleted since. <c>null</c> for an event without them, or before the
        /// SDK learned one, and then not sent.
        /// </summary>
        public long? DataEpoch;

        /// <summary>
        /// What the player wrote, for a <see cref="FeedbackRules.EventName"/> message only, at most
        /// <see cref="FeedbackRules.MaxTextLength"/> characters. Its presence makes the event a message on the server.
        /// <c>null</c> for every other event, and then not sent.
        /// </summary>
        public string Text;

        /// <summary>
        /// The <see cref="EventId"/> of the error that came again, for a <see cref="HintDotClient.ErrorRepeatEvent"/> only.
        /// <c>null</c> for every other event, and then neither it nor <see cref="Repeats"/> is sent.
        /// </summary>
        public string ErrorEventId;

        /// <summary>How many times that error came after the first, in the whole session so far.</summary>
        public long Repeats;

        /// <summary>The event as one line of JSON, without a line break.</summary>
        public string ToJson()
        {
            var text = new StringBuilder(256);
            text.Append("{\"event_id\":");
            JsonWriter.AppendString(text, EventId);
            text.Append(",\"name\":");
            JsonWriter.AppendString(text, Name);
            text.Append(",\"client_timestamp\":");
            JsonWriter.AppendString(text, Iso(ClientTime));
            if (!string.IsNullOrEmpty(InstallId))
            {
                text.Append(",\"install_id\":");
                JsonWriter.AppendString(text, InstallId);
            }
            else if (!string.IsNullOrEmpty(AnonId))
            {
                text.Append(",\"anon_id\":");
                JsonWriter.AppendString(text, AnonId);
            }

            if (SessionId != null)
            {
                text.Append(",\"session_id\":");
                JsonWriter.AppendString(text, SessionId);
                text.Append(",\"seq\":").Append(Seq.ToString(CultureInfo.InvariantCulture));
            }

            if (AppVersion != null)
            {
                text.Append(",\"app_version\":");
                JsonWriter.AppendString(text, AppVersion);
            }

            if (Platform != null)
            {
                text.Append(",\"platform\":");
                JsonWriter.AppendString(text, Platform);
            }
            if (!string.IsNullOrEmpty(Engine))
            {
                text.Append(",\"engine\":");
                JsonWriter.AppendString(text, Engine);
            }

            if (!string.IsNullOrEmpty(EngineVersion))
            {
                text.Append(",\"engine_version\":");
                JsonWriter.AppendString(text, EngineVersion);
            }

            if (SessionNum > 0)
            {
                text.Append(",\"session_num\":").Append(SessionNum.ToString(CultureInfo.InvariantCulture));
            }

            if (DataEpoch.HasValue)
            {
                text.Append(",\"data_epoch\":").Append(DataEpoch.Value.ToString(CultureInfo.InvariantCulture));
            }

            text.Append(",\"props\":");
            JsonWriter.Append(text, Props);
            if (!string.IsNullOrEmpty(Stack))
            {
                text.Append(",\"stack\":");
                JsonWriter.AppendString(text, Stack);
            }

            if (Frames != null && Frames.Count > 0)
            {
                text.Append(",\"frames\":[");
                for (int i = 0; i < Frames.Count; i++)
                {
                    if (i > 0)
                    {
                        text.Append(',');
                    }

                    JsonWriter.Append(text, Frames[i].ToJson());
                }

                text.Append(']');
            }

            if (!string.IsNullOrEmpty(Log))
            {
                text.Append(",\"log\":");
                JsonWriter.AppendString(text, Log);
            }

            if (Text != null)
            {
                text.Append(",\"text\":");
                JsonWriter.AppendString(text, Text);
            }

            if (ErrorEventId != null)
            {
                text.Append(",\"error_event_id\":");
                JsonWriter.AppendString(text, ErrorEventId);
                text.Append(",\"repeats\":").Append(Repeats.ToString(CultureInfo.InvariantCulture));
            }

            text.Append('}');
            return text.ToString();
        }

        /// <summary>A UTC time as the server reads it: ISO-8601 with milliseconds and <c>Z</c>.</summary>
        public static string Iso(DateTime utc)
        {
            return DateTime.SpecifyKind(utc, DateTimeKind.Utc)
                .ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
        }
    }
}

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace HintDotSdk.Core
{
    /// <summary>
    /// Reads and writes <see cref="SdkState"/> as <c>state.json</c>. The write goes to a temporary
    /// file that then replaces the old one, so a crash mid-write leaves the previous state.
    /// </summary>
    /// <remarks>Not thread-safe: <see cref="HintDotClient"/> calls it under its own lock.</remarks>
    public sealed class StateStore
    {
        private const string FileName = "state.json";

        private readonly string directory;
        private readonly ILog log;

        /// <param name="directory">the SDK's folder for this app key. Created on the first save</param>
        /// <param name="log">told about an unreadable or unwritable state file</param>
        public StateStore(string directory, ILog log)
        {
            this.directory = directory;
            this.log = log;
        }

        /// <summary>
        /// The stored state. A fresh one (consent unknown, no install id) when there is no file or it
        /// cannot be read.
        /// </summary>
        public SdkState Load()
        {
            string path = Path.Combine(directory, FileName);
            if (!File.Exists(path))
            {
                return new SdkState();
            }

            try
            {
                Dictionary<string, object> json = JsonReader.TryParseObject(File.ReadAllText(path, Encoding.UTF8));
                if (json == null)
                {
                    log.Warn("The SDK state file is unreadable and was reset.");
                    return new SdkState();
                }

                return FromJson(json);
            }
            catch (IOException e)
            {
                log.Warn("Could not read the SDK state file: " + e.Message);
                return new SdkState();
            }
        }

        /// <summary>Writes <paramref name="state"/>. An I/O error is logged, not thrown: analytics never breaks the game.</summary>
        public void Save(SdkState state)
        {
            string path = Path.Combine(directory, FileName);
            string temp = path + ".tmp";
            try
            {
                Directory.CreateDirectory(directory);
                File.WriteAllText(temp, ToJson(state), new UTF8Encoding(false));
                if (File.Exists(path))
                {
                    File.Replace(temp, path, null);
                }
                else
                {
                    File.Move(temp, path);
                }
            }
            catch (IOException e)
            {
                log.Warn("Could not write the SDK state file: " + e.Message);
            }
            catch (UnauthorizedAccessException e)
            {
                log.Warn("Could not write the SDK state file: " + e.Message);
            }
        }

        private static string ToJson(SdkState state)
        {
            var json = new Dictionary<string, object>
            {
                ["consent"] = state.Consent.ToString().ToLowerInvariant(),
                ["install_id"] = state.InstallId,
                ["anon_id"] = state.AnonId,
                ["anon_week"] = state.AnonWeek,
                ["first_launch_sent"] = state.FirstLaunchSent,
                ["version"] = state.Version,
                ["build"] = state.Build,
                ["session_count"] = state.SessionCount,
                ["opted_out"] = state.OptedOut,
            };
            if (state.Session != null)
            {
                var session = new Dictionary<string, object>
                {
                    ["id"] = state.Session.Id,
                    ["started_at"] = HintDotEvent.Iso(state.Session.StartedAt),
                    ["last_activity"] = HintDotEvent.Iso(state.Session.LastActivity),
                    ["engaged_ms"] = state.Session.EngagedMs,
                    ["next_seq"] = state.Session.NextSeq,
                };
                if (state.Session.StalledSince.HasValue)
                {
                    session["stalled_since"] = HintDotEvent.Iso(state.Session.StalledSince.Value);
                }

                if (state.Session.FrameSeconds != null)
                {
                    session["frame_seconds"] = state.Session.FrameSeconds;
                }

                if (state.Session.Quality != null)
                {
                    session["quality"] = state.Session.Quality;
                }

                json["session"] = session;
            }

            if (state.DataEpoch.HasValue)
            {
                json["data_epoch"] = state.DataEpoch.Value;
            }

            if (state.Levels.Count > 0)
            {
                var levels = new Dictionary<string, object>();
                foreach (KeyValuePair<string, LevelCount> level in state.Levels)
                {
                    levels[level.Key] = new[] { level.Value.Starts, level.Value.Passes };
                }

                json["levels"] = levels;
            }

            return JsonWriter.Write(json);
        }

        private static SdkState FromJson(Dictionary<string, object> json)
        {
            var state = new SdkState
            {
                Consent = Consent(Text(json, "consent")),
                InstallId = Text(json, "install_id"),
                AnonId = Text(json, "anon_id"),
                AnonWeek = Text(json, "anon_week"),
                FirstLaunchSent = json.TryGetValue("first_launch_sent", out object sent) && sent is bool b && b,
                Version = Text(json, "version"),
                Build = Text(json, "build"),
                SessionCount = Number(json, "session_count"),
                OptedOut = json.TryGetValue("opted_out", out object optedOut) && optedOut is bool o && o,
            };
            if (json.TryGetValue("session", out object raw) && raw is Dictionary<string, object> session)
            {
                DateTime? started = Time(Text(session, "started_at"));
                DateTime? last = Time(Text(session, "last_activity"));
                string id = Text(session, "id");
                if (id != null && started.HasValue && last.HasValue)
                {
                    state.Session = new SessionSnapshot
                    {
                        Id = id,
                        StartedAt = started.Value,
                        LastActivity = last.Value,
                        EngagedMs = Number(session, "engaged_ms"),
                        NextSeq = Number(session, "next_seq"),
                        StalledSince = Time(Text(session, "stalled_since")),
                        FrameSeconds = Counts(session, "frame_seconds"),
                        Quality = Text(session, "quality"),
                    };
                }
            }

            state.Levels = Levels(json);
            state.DataEpoch = json.TryGetValue("data_epoch", out object epoch) && epoch is long e ? e : (long?)null;
            return state;
        }

        /*
         * The level counts as saved: each a pair of whole numbers no lower than zero, at most
         * HintDotClient.MaxCountedLevels of them. A pair that is not is left out.
         */
        private static Dictionary<string, LevelCount> Levels(Dictionary<string, object> json)
        {
            var levels = new Dictionary<string, LevelCount>();
            if (!json.TryGetValue("levels", out object value) || !(value is Dictionary<string, object> saved))
            {
                return levels;
            }

            foreach (KeyValuePair<string, object> level in saved)
            {
                if (levels.Count >= HintDotClient.MaxCountedLevels)
                {
                    break;
                }

                if (level.Value is List<object> pair && pair.Count == 2 && pair[0] is long starts && starts >= 0
                    && pair[1] is long passes && passes >= 0)
                {
                    levels[level.Key] = new LevelCount { Starts = starts, Passes = passes };
                }
            }

            return levels;
        }

        private static HintDotConsent Consent(string text)
        {
            switch (text)
            {
                case "granted":
                    return HintDotConsent.Granted;
                case "denied":
                    return HintDotConsent.Denied;
                default:
                    return HintDotConsent.Unknown;
            }
        }

        private static string Text(Dictionary<string, object> json, string key)
        {
            return json.TryGetValue(key, out object value) ? value as string : null;
        }

        private static long Number(Dictionary<string, object> json, string key)
        {
            return json.TryGetValue(key, out object value) && value is long number ? number : 0;
        }

        /* A histogram as saved: whole numbers no lower than zero, at most FrameStats.MaxFps + 1. Null otherwise. */
        private static long[] Counts(Dictionary<string, object> json, string key)
        {
            if (!json.TryGetValue(key, out object value) || !(value is List<object> items)
                || items.Count == 0 || items.Count > FrameStats.MaxFps + 1)
            {
                return null;
            }

            var counts = new long[items.Count];
            for (int i = 0; i < items.Count; i++)
            {
                if (!(items[i] is long count) || count < 0)
                {
                    return null;
                }

                counts[i] = count;
            }

            return counts;
        }

        private static DateTime? Time(string text)
        {
            if (text != null && DateTime.TryParseExact(text, "yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out DateTime time))
            {
                return time;
            }

            return null;
        }
    }
}

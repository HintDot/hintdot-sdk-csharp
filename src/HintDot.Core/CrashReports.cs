using System;
using System.IO;

namespace HintDotSdk.Core
{
    /// <summary>
    /// Finds the crash Unity's crash handler recorded for an earlier run of the game: a
    /// <c>Crash_&lt;date&gt;_&lt;time&gt;</c> folder with a minidump, under the folder
    /// <c>UnityEngine.Windows.CrashReporting.crashReportFolder</c> names.
    /// </summary>
    /// <remarks>Thread-safe: no shared state.</remarks>
    public static class CrashReports
    {
        /*
         * The dump's own time is written by the crash handler after the crash, which may lag the last
         * saved activity by a few seconds. A dump from before the session started is an older run's.
         */
        private static readonly TimeSpan Slack = TimeSpan.FromSeconds(5);

        /// <summary>
        /// The newest crash written between <paramref name="from"/> and <paramref name="to"/> (UTC), or
        /// <c>null</c> when there is none or the folder cannot be read. Never throws for I/O.
        /// </summary>
        /// <param name="folder">this run's crash report folder, or the folder holding the
        /// <c>Crash_*</c> folders. <c>null</c> or empty when the platform has none</param>
        /// <param name="from">when the session that did not close started</param>
        /// <param name="to">now: a dump stamped later belongs to no earlier run</param>
        public static CrashInfo FindBetween(string folder, DateTime from, DateTime to)
        {
            if (string.IsNullOrEmpty(folder))
            {
                return null;
            }

            try
            {
                string root = Path.GetFileName(folder.TrimEnd('\\', '/')).StartsWith("Crash_", StringComparison.Ordinal)
                    ? Path.GetDirectoryName(folder.TrimEnd('\\', '/'))
                    : folder;
                if (root == null || !Directory.Exists(root))
                {
                    return null;
                }

                CrashInfo newest = null;
                foreach (string report in Directory.GetDirectories(root, "Crash_*"))
                {
                    foreach (string dump in Directory.GetFiles(report, "*.dmp"))
                    {
                        CrashInfo crash = Minidump.TryRead(dump);
                        if (crash != null && crash.At >= from - Slack && crash.At <= to
                            && (newest == null || crash.At > newest.At))
                        {
                            crash.Folder = report;
                            newest = crash;
                        }
                    }
                }

                return newest;
            }
            catch (IOException)
            {
                return null;
            }
            catch (UnauthorizedAccessException)
            {
                return null;
            }
            catch (ArgumentException)
            {
                return null;
            }
        }
    }
}

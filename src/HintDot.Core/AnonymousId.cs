using System;
using System.Globalization;

namespace HintDotSdk.Core
{
    /*
     * The week an anonymous id belongs to: the UTC calendar week from Monday, the period by which the
     * server renews its anonymisation salt by default. An id that changed at another moment would split one
     * player in two inside a period.
     */
    internal static class AnonymousId
    {
        /* The Monday of the UTC week holding `utc`, as yyyy-MM-dd (ordinal order is time order). */
        internal static string WeekOf(DateTime utc)
        {
            DateTime day = utc.Date;
            int sinceMonday = ((int)day.DayOfWeek + 6) % 7;
            return day.AddDays(-sinceMonday).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }
    }
}

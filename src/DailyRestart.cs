using System;

namespace VideoDisplayChecker
{
    internal sealed class DailyRestart
    {
        private readonly int? minute;
        private DateTime previous;
        private DateTime lastRestartDate = DateTime.MinValue;

        public DailyRestart(int? minute, DateTime now)
        {
            this.minute = minute;
            previous = now;
        }

        public void AfterLaunch(DateTime now) { previous = now; }

        public bool TakeDue(DateTime now)
        {
            DateTime before = previous;
            previous = now;
            if (!minute.HasValue) return false;
            DateTime due = now.Date.AddMinutes(minute.Value);
            // A missed night restart must not interrupt a daytime show after sleep
            // or a clock adjustment. A repeated local hour must not run it twice.
            if (before >= due || now < due || now >= due.AddMinutes(5) || now.Date <= lastRestartDate)
                return false;
            lastRestartDate = now.Date;
            return true;
        }
    }
}

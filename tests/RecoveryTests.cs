using System;
using System.Threading;
using System.Threading.Tasks;
using VideoDisplayChecker;

internal static partial class Tests
{
    private static void StopDuringCooldown()
    {
        int created = 0;
        using (var cooling = new ManualResetEvent(false))
        {
            var options = FastOptions();
            options.CooldownMilliseconds = 60000;
            var watchdog = new Watchdog(r =>
            {
                Interlocked.Increment(ref created);
                return new FakeSession { FreezeAfterRead = 3 };
            }, options);
            watchdog.Updated += (s, e) => { if (e.Message.StartsWith("Частые сбои.")) cooling.Set(); };
            Task<RunResult> task = watchdog.Start(FakeRequest(10));
            try
            {
                Assert(cooling.WaitOne(3000), "cooldown entered");
                Stop(watchdog, task);
                Assert(created == 3, "no extra launch after cancelling cooldown");
            }
            finally { watchdog.RequestStop(); task.Wait(3000); }
        }
    }

    private static void CloseFailures()
    {
        var first = new FakeSession { FreezeAfterRead = 3, CloseFailures = 2, CloseExceptions = 1 };
        var second = new FakeSession();
        int created = 0, healthy = 0;
        var watchdog = new Watchdog(r =>
        {
            if (Interlocked.Increment(ref created) == 1) return first;
            Assert(first.Disposed, "old process disposed before new launch");
            return second;
        }, FastOptions());
        watchdog.Updated += (s, e) => { if (e.Healthy) Interlocked.Increment(ref healthy); };
        Task<RunResult> task = watchdog.Start(FakeRequest(50));
        try
        {
            Eventually(() => Volatile.Read(ref healthy) > 0, 3000, "shutdown retry followed by playback");
            Stop(watchdog, task);
            Assert(created == 2 && first.CloseAttempts == 4 && second.Disposed, "all close retries use the same process");
        }
        finally { watchdog.RequestStop(); task.Wait(3000); }
    }

    private static void StopDuringClose()
    {
        using (var closing = new ManualResetEvent(false))
        {
            var session = new FakeSession { FreezeAfterRead = 3 };
            session.Closing = token =>
            {
                if (!token.CanBeCanceled) return;
                closing.Set();
                token.WaitHandle.WaitOne();
                token.ThrowIfCancellationRequested();
            };
            int created = 0;
            var watchdog = new Watchdog(r => { Interlocked.Increment(ref created); return session; }, FastOptions());
            Task<RunResult> task = watchdog.Start(FakeRequest(50));
            try
            {
                Assert(closing.WaitOne(3000), "close in flight");
                Stop(watchdog, task);
                Assert(created == 1 && session.Disposed, "bounded final cleanup without restart");
            }
            finally { watchdog.RequestStop(); task.Wait(3000); }
        }
    }

    private static void RetainedProcess()
    {
        var first = new FakeSession { FreezeAfterRead = 3, CannotClose = true };
        var second = new FakeSession();
        int created = 0, healthy = 0;
        var options = FastOptions();
        options.CloseRetryMilliseconds = 60000;
        using (var waiting = new ManualResetEvent(false))
        {
            var watchdog = new Watchdog(r =>
            {
                if (Interlocked.Increment(ref created) == 1) return first;
                Assert(first.Disposed, "prior run retains the handle until it can close");
                return second;
            }, options);
            watchdog.Updated += (s, e) =>
            {
                if (e.Message.StartsWith("Ожидание завершения")) waiting.Set();
                if (e.Healthy) Interlocked.Increment(ref healthy);
            };
            Task<RunResult> task = watchdog.Start(FakeRequest(50));
            try
            {
                Assert(waiting.WaitOne(3000), "waiting for unkillable process");
                watchdog.RequestStop();
                Assert(task.Wait(3000) && task.Result.Error != null, "STOP reports surviving process promptly");
                Assert(created == 1 && !first.Disposed, "handle is retained");
                first.CannotClose = false;
                task = watchdog.Start(FakeRequest(50));
                Eventually(() => Volatile.Read(ref healthy) > 0, 3000, "next START cleans up retained process");
                Stop(watchdog, task);
                Assert(created == 2 && first.Disposed && second.Disposed, "no duplicate after next START");
            }
            finally { watchdog.RequestStop(); task.Wait(3000); }
        }
    }

    private static void ScheduleDates()
    {
        DateTime day = new DateTime(2026, 12, 21);
        var schedule = new DailyRestart(60, day.AddMinutes(59));
        Assert(!schedule.TakeDue(day.AddMinutes(59.5)), "not before scheduled time");
        Assert(schedule.TakeDue(day.AddHours(1)), "due at 01:00");
        Assert(!schedule.TakeDue(day.AddHours(1).AddSeconds(1)), "only once per day");
        Assert(!schedule.TakeDue(day.AddMinutes(59)), "clock moved back");
        Assert(!schedule.TakeDue(day.AddHours(1)), "no repeat after moving clock back");
        Assert(schedule.TakeDue(day.AddDays(1).AddHours(1)), "next day");
        schedule = new DailyRestart(0, day.AddSeconds(-1));
        Assert(schedule.TakeDue(day), "midnight boundary");
        schedule = new DailyRestart(null, day);
        Assert(!schedule.TakeDue(day.AddDays(1)), "disabled schedule");
        schedule = new DailyRestart(60, day.AddHours(1).AddSeconds(30));
        Assert(!schedule.TakeDue(day.AddHours(1).AddMinutes(1)), "manual START inside window is already a fresh launch");
        schedule = new DailyRestart(60, day);
        Assert(!schedule.TakeDue(day.AddHours(12)), "missed night never restarts at noon");
        Assert(schedule.TakeDue(day.AddDays(1).AddHours(1)), "next night after a missed restart");
        schedule = new DailyRestart(60, day);
        Assert(schedule.TakeDue(day.AddMinutes(64)), "short scheduling delay allowed");
        schedule = new DailyRestart(60, day);
        Assert(!schedule.TakeDue(day.AddMinutes(65)), "five-minute cutoff");
        schedule = new DailyRestart(60, day);
        schedule.AfterLaunch(day.AddMinutes(61));
        Assert(!schedule.TakeDue(day.AddMinutes(62)), "crash recovery at night does not cause a second restart");
    }

    private static void ScheduledRestart()
    {
        var time = new TestClock(new DateTime(2026, 12, 21, 0, 59, 50));
        var first = new FakeSession();
        var second = new FakeSession();
        int created = 0, healthy = 0, planned = 0;
        var options = FastOptions();
        options.RetryMilliseconds = 60000;
        var watchdog = new Watchdog(r =>
        {
            if (Interlocked.Increment(ref created) == 1) return first;
            Assert(first.Disposed, "planned shutdown precedes replacement");
            return second;
        }, options, time.Now);
        watchdog.Updated += (s, e) =>
        {
            if (e.Healthy) Interlocked.Increment(ref healthy);
            if (e.Message.StartsWith("Плановый")) Interlocked.Increment(ref planned);
        };
        PlaybackRequest original = FakeRequest(600000);
        Task<RunResult> task = watchdog.Start(new PlaybackRequest(original.VlcPath, original.Videos, 600000, 60));
        try
        {
            Eventually(() => Volatile.Read(ref healthy) == 1, 2000, "initial scheduled playback");
            time.Set(new DateTime(2026, 12, 21, 1, 0, 0));
            Eventually(() => Volatile.Read(ref healthy) == 2, 2000, "restart without waiting ten-minute check interval or error backoff");
            Stop(watchdog, task);
            Assert(created == 2 && planned == 1 && second.Disposed, "single scheduled replacement");
        }
        finally { watchdog.RequestStop(); task.Wait(3000); }
    }

    private static void StopDuringSchedule()
    {
        var time = new TestClock(new DateTime(2026, 12, 21, 0, 59, 50));
        var session = new FakeSession();
        int created = 0, healthy = 0;
        var watchdog = new Watchdog(r => { Interlocked.Increment(ref created); return session; }, FastOptions(), time.Now);
        watchdog.Updated += (s, e) =>
        {
            if (e.Healthy) Interlocked.Increment(ref healthy);
            if (e.Message.StartsWith("Плановый")) watchdog.RequestStop();
        };
        PlaybackRequest original = FakeRequest(600000);
        Task<RunResult> task = watchdog.Start(new PlaybackRequest(original.VlcPath, original.Videos, 600000, 60));
        try
        {
            Eventually(() => Volatile.Read(ref healthy) > 0, 2000, "playing before scheduled STOP");
            time.Set(new DateTime(2026, 12, 21, 1, 0, 0));
            Assert(task.Wait(3000) && task.Result.Error == null, "STOP wins against scheduled restart");
            Assert(created == 1 && session.Disposed, "no resurrection");
        }
        finally { watchdog.RequestStop(); task.Wait(3000); }
    }

    private static void DiagnosticSampling()
    {
        var session = new FakeSession();
        int created = 0;
        var options = FastOptions();
        options.DiagnosticsMilliseconds = 80;
        var watchdog = new Watchdog(r => { Interlocked.Increment(ref created); return session; }, options);
        Task<RunResult> task = watchdog.Start(FakeRequest(10));
        try
        {
            Eventually(() => Volatile.Read(ref session.DiagnosticCalls) >= 3, 2000, "periodic resource samples");
            Stop(watchdog, task);
            Assert(created == 1, "sampling does not restart healthy playback");
        }
        finally { watchdog.RequestStop(); task.Wait(3000); }
    }

    internal sealed class TestClock
    {
        private long ticks;
        public TestClock(DateTime value) { Set(value); }
        public DateTime Now() { return new DateTime(Interlocked.Read(ref ticks)); }
        public void Set(DateTime value) { Interlocked.Exchange(ref ticks, value.Ticks); }
    }
}

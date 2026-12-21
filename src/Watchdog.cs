using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace VideoDisplayChecker
{
    internal sealed class MonitorOptions
    {
        public int StartupMilliseconds = 90000;
        public int StartupPollMilliseconds = 1000;
        public int ProbeMilliseconds = 5000;
        public int ConfirmationMilliseconds = 10000;
        public int RetryMilliseconds = 5000;
        public int MaxRetryMilliseconds = 60000;
        public int RestartWindowMilliseconds = 600000;
        public int MaxRestarts = 5;
        public int CooldownMilliseconds = 300000;
        public int CloseRetryMilliseconds = 60000;
        public int SchedulePollMilliseconds = 1000;
        public int DiagnosticsMilliseconds = 3600000;
    }

    internal sealed class MonitorUpdate : EventArgs
    {
        public readonly string Message;
        public readonly bool Healthy;
        public MonitorUpdate(string message, bool healthy) { Message = message; Healthy = healthy; }
    }

    internal sealed class RunResult
    {
        public readonly string Error;
        public RunResult(string error) { Error = error; }
    }

    internal sealed class Watchdog
    {
        private readonly object gate = new object();
        private readonly Func<PlaybackRequest, IPlayerSession> createSession;
        private readonly MonitorOptions options;
        private readonly Func<DateTime> localNow;
        // Retained across STOP/START if Windows has not finished terminating VLC.
        private IPlayerSession ownedSession;
        private CancellationTokenSource cancellation;
        private Task<RunResult> worker;
        public event EventHandler<MonitorUpdate> Updated;

        public Watchdog() : this(r => new VlcSession(r, 10000), new MonitorOptions()) { }

        internal Watchdog(Func<PlaybackRequest, IPlayerSession> factory, MonitorOptions options, Func<DateTime> localNow = null)
        {
            createSession = factory;
            this.options = options;
            this.localNow = localNow ?? (() => DateTime.Now);
        }

        public Task<RunResult> Start(PlaybackRequest request)
        {
            request.Validate();
            lock (gate)
            {
                if (worker != null && !worker.IsCompleted) throw new InvalidOperationException("Показ уже запущен.");
                var source = new CancellationTokenSource();
                cancellation = source;
                // One sleeping background thread; no polling timers on the UI thread.
                worker = Task.Factory.StartNew(() => Run(request, source), CancellationToken.None,
                    TaskCreationOptions.LongRunning, TaskScheduler.Default);
                return worker;
            }
        }

        public void RequestStop()
        {
            lock (gate)
                if (cancellation != null) cancellation.Cancel();
        }

        private RunResult Run(PlaybackRequest request, CancellationTokenSource source)
        {
            CancellationToken token = source.Token;
            var restarts = new Queue<long>();
            var clock = Stopwatch.StartNew();
            var schedule = new DailyRestart(request.DailyRestartMinute, localNow());
            string finalError = null;
            try
            {
                SetThreadExecutionState(0x80000003); // System + display, for this worker only.
                Log.Write("VideoLoop " + typeof(Watchdog).Assembly.GetName().Version + ". Показ запущен. Видео: " + request.Videos.Length
                    + "; ежедневный перезапуск=" + (request.DailyRestartMinute.HasValue
                        ? TimeSpan.FromMinutes(request.DailyRestartMinute.Value).ToString(@"hh\:mm") : "отключён"));
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    CloseOwned(token);
                    Exception failure = null;
                    try
                    {
                        request.Validate();
                        Publish("Запуск VLC…", false);
                        ownedSession = createSession(request);
                        // STOP may have arrived while Process.Start was running.
                        token.ThrowIfCancellationRequested();
                        WaitForReady(ownedSession, token);
                        schedule.AfterLaunch(localNow());
                        ownedSession.LogDiagnostics("запуск");
                        long nextDiagnostics = clock.ElapsedMilliseconds + options.DiagnosticsMilliseconds;
                        while (true)
                        {
                            if (schedule.TakeDue(localNow())) break;
                            Check(ownedSession, token);
                            if (clock.ElapsedMilliseconds >= nextDiagnostics)
                            {
                                ownedSession.LogDiagnostics("часовой замер");
                                nextDiagnostics = clock.ElapsedMilliseconds + options.DiagnosticsMilliseconds;
                            }
                            if (WaitForCheck(ownedSession, request, schedule, token)) break;
                        }
                        Publish("Плановый перезапуск VLC…", false);
                        Log.Write("Плановый ежедневный перезапуск VLC.");
                        ownedSession.LogDiagnostics("плановый перезапуск");
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (UnsupportedVlcException) { throw; }
                    catch (Exception ex)
                    {
                        failure = ex;
                        // Record the primary failure before cleanup, which can fail independently.
                        Log.Write("Восстановление VLC: " + ex);
                        if (ownedSession != null) ownedSession.LogDiagnostics("сбой");
                    }

                    token.ThrowIfCancellationRequested();
                    CloseOwned(token);
                    if (failure == null) continue;

                    long now = clock.ElapsedMilliseconds;
                    while (restarts.Count > 0 && now - restarts.Peek() > options.RestartWindowMilliseconds) restarts.Dequeue();
                    int delay;
                    if (restarts.Count >= options.MaxRestarts)
                    {
                        delay = options.CooldownMilliseconds;
                        restarts.Clear();
                        Log.Write("Частые сбои: перерыв перед повторной попыткой, " + delay / 1000 + " сек.");
                        Publish("Частые сбои. Повторная попытка через " + Math.Max(1, delay / 1000)
                            + " сек.\r\n" + failure.Message, false);
                    }
                    else
                    {
                        restarts.Enqueue(now);
                        delay = (int)Math.Min((long)options.MaxRetryMilliseconds, (long)options.RetryMilliseconds << Math.Min(restarts.Count - 1, 8));
                        Publish("Восстановление через " + Math.Max(1, delay / 1000) + " сек. " + failure.Message, false);
                    }
                    if (token.WaitHandle.WaitOne(delay)) token.ThrowIfCancellationRequested();
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                finalError = ex.Message;
                Log.Write("Показ остановлен с ошибкой: " + ex);
            }
            finally
            {
                // STOP is bounded, even if Windows cannot terminate a stuck driver/process.
                // Keep ownership on failure so a subsequent START cannot launch a duplicate.
                if (!TryCloseOwned(CancellationToken.None))
                {
                    finalError = "Контроль отключён, но VLC пока не завершился. Следующий СТАРТ повторит завершение; "
                        + "при необходимости закройте VLC в диспетчере задач или перезагрузите компьютер.";
                    Log.Write(finalError);
                }
                SetThreadExecutionState(0x80000000);
                lock (gate)
                {
                    if (ReferenceEquals(cancellation, source)) cancellation = null;
                    source.Dispose();
                }
                Log.Write("Контроль остановлен.");
            }
            return new RunResult(finalError);
        }

        private bool TryCloseOwned(CancellationToken token)
        {
            if (ownedSession == null) return true;
            try
            {
                if (!ownedSession.TryClose(token)) return false;
                ownedSession.Dispose();
                ownedSession = null;
                return true;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                Log.Write("Ошибка завершения VLC, процесс остаётся под контролем: " + ex);
                return false;
            }
        }

        private void CloseOwned(CancellationToken token)
        {
            while (!TryCloseOwned(token))
            {
                Log.Write("VLC ещё не завершился. Новый экземпляр ожидает завершения предыдущего.");
                Publish("Ожидание завершения VLC. Повторная попытка через "
                    + Math.Max(1, options.CloseRetryMilliseconds / 1000) + " сек.", false);
                if (token.WaitHandle.WaitOne(options.CloseRetryMilliseconds)) token.ThrowIfCancellationRequested();
            }
        }

        private bool WaitForCheck(IPlayerSession session, PlaybackRequest request, DailyRestart schedule, CancellationToken token)
        {
            var wait = Stopwatch.StartNew();
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (schedule.TakeDue(localNow())) return true;
                long remaining = request.IntervalMilliseconds - wait.ElapsedMilliseconds;
                if (remaining <= 0) return false;
                int sleep = (int)Math.Min(remaining, request.DailyRestartMinute.HasValue
                    ? options.SchedulePollMilliseconds : request.IntervalMilliseconds);
                // Schedule wake-ups do not send HTTP requests to VLC.
                WaitAlive(session, sleep, token);
            }
        }

        private void WaitForReady(IPlayerSession session, CancellationToken token)
        {
            var clock = Stopwatch.StartNew();
            Exception last = null;
            PlayerStatus previous = null;
            do
            {
                token.ThrowIfCancellationRequested();
                if (session.HasExited) throw new IOException("VLC закрылся во время запуска.");
                try
                {
                    PlayerStatus status = session.Read(token);
                    last = null;
                    if (!status.Version.StartsWith("3.", StringComparison.Ordinal))
                        throw new UnsupportedVlcException("Для этой версии программы требуется VLC 3.x. Установите VLC 3.x и повторите запуск.");
                    // The HTTP endpoint can become ready before VLC has parsed the
                    // M3U8. pl_play during that window can interrupt playlist loading.
                    // Give decoding its own startup grace period as well.
                    if ((status.State == "paused" && status.ItemId != "-1")
                        || (previous != null && PlayerStatus.HasProgress(previous, status)))
                    {
                        Log.Write("VLC готов. Версия=" + status.Version + "; " + status.Describe());
                        return;
                    }
                    previous = status;
                }
                catch (OperationCanceledException) { throw; }
                catch (UnsupportedVlcException) { throw; }
                catch (Exception ex) { last = ex; }
                if (session.Wait(options.StartupPollMilliseconds, token)) throw new IOException("VLC закрылся во время запуска.");
            } while (clock.ElapsedMilliseconds < options.StartupMilliseconds);
            throw new IOException(last == null ? "VLC не начал воспроизведение. Проверьте видео."
                : "VLC не отвечает на команды. Проверьте установку VLC. " + last.Message);
        }

        private void Check(IPlayerSession session, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (session.HasExited) throw new IOException("VLC завершился.");
            PlayerStatus before = ReadWithRetry(session, token);
            // These commands toggle flags: issue only when the reported flag needs changing.
            if (!before.Loop) before = session.Command("pl_loop", token);
            if (before.Repeat) before = session.Command("pl_repeat", token);
            if (before.Random) before = session.Command("pl_random", token);
            int stagnant = 0;
            int corrections = 0;
            for (int attempt = 0; attempt < 12; attempt++)
            {
                // The state may change while a probe is sleeping. In particular, a
                // user pause between samples must be resumed, not treated as a hang.
                if (before.State == "paused")
                {
                    if (++corrections > 3) break;
                    stagnant = 0;
                    Publish("Возобновление после паузы…", false);
                    Log.Write("Снятие паузы.");
                    before = session.Command("pl_forceresume", token);
                }
                else if (before.State == "stopped")
                {
                    // Allow a normal track transition to finish before issuing play.
                    WaitAlive(session, options.StartupPollMilliseconds, token);
                    before = ReadWithRetry(session, token);
                    if (before.State == "stopped")
                    {
                        if (++corrections > 3) break;
                        stagnant = 0;
                        Publish("Возобновление воспроизведения…", false);
                        Log.Write("Запуск остановленного воспроизведения.");
                        before = session.Command("pl_play", token);
                    }
                }
                WaitAlive(session, attempt == 0 ? options.ProbeMilliseconds : options.ConfirmationMilliseconds, token);
                PlayerStatus after = ReadWithRetry(session, token);
                if (PlayerStatus.HasProgress(before, after))
                {
                    Publish("Воспроизведение" + (string.IsNullOrEmpty(after.Name) ? "." : ": " + after.Name)
                        + "\r\nПоследняя проверка: " + DateTime.Now.ToString("HH:mm:ss"), true);
                    return;
                }
                // Commands are asynchronous in VLC. A stopped -> playing response
                // establishes a fresh baseline, rather than consuming the stall budget.
                if (before.State == "playing" && after.State == "playing") stagnant++;
                else stagnant = 0;
                if (stagnant >= 3) break;
                before = after;
                Publish("Проверка продвижения видео…", false);
            }
            throw new IOException("Воспроизведение не продвигается. " + before.Describe());
        }

        private PlayerStatus ReadWithRetry(IPlayerSession session, CancellationToken token)
        {
            try { return session.Read(token); }
            catch (OperationCanceledException) { throw; }
            catch (Exception)
            {
                Publish("Нет ответа VLC. Повторная проверка…", false);
                WaitAlive(session, options.ConfirmationMilliseconds, token);
                return session.Read(token);
            }
        }

        private static void WaitAlive(IPlayerSession session, int milliseconds, CancellationToken token)
        {
            if (session.Wait(milliseconds, token)) throw new IOException("VLC завершился.");
        }

        private void Publish(string message, bool healthy)
        {
            EventHandler<MonitorUpdate> handler = Updated;
            if (handler != null) handler(this, new MonitorUpdate(message, healthy));
        }

        [DllImport("kernel32.dll")]
        private static extern uint SetThreadExecutionState(uint flags);

        private sealed class UnsupportedVlcException : Exception
        {
            public UnsupportedVlcException(string message) : base(message) { }
        }
    }
}

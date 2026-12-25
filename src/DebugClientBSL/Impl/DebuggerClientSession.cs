using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using com.github.yukon39.DebugBSL.Client.Data;
using com.github.yukon39.DebugBSL.Client.Internal;
using com.github.yukon39.DebugBSL.debugger.debugBaseData;
using com.github.yukon39.DebugBSL.debugger.debugDBGUICommands;
using com.github.yukon39.DebugBSL.debugger.debugRDBGRequestResponse;

namespace com.github.yukon39.DebugBSL.Client.Impl
{
    public class DebuggerClientSession : IDebuggerClientSession, IDisposable
    {
        private readonly SessionContext Context;
        private readonly DebuggerClientExecutor Executor;
        private readonly DebuggerClientTargetsManager TargetsManager;
        private readonly DebuggerClientMeasureManager MeasureManager;
        private volatile bool Attached = false;
        private volatile bool PollingEnabled;
        private int PollTimeouts;
        private bool Stopping = false;
        private bool Disposed = false;
        private Exception BackgroundPollError;
        private readonly object StateSync = new object();
        private readonly Timer PingTimer;
        private readonly SemaphoreSlim PingSemaphore = new SemaphoreSlim(1, 1);

        public event TargetStartedHandler TargetStarted;
        public event TargetQuitHandler TargetQuit;
        public event MeasureProcessingHandler MeasureProcessing;

        private DebuggerClientSession(DebuggerClientExecutor executor, string infobaseAlias, Guid debugSession)
        {
            Executor = executor;
            Context = SessionContext.NewInstance(infobaseAlias, debugSession);
            PingTimer = new Timer(PingTimerCallback);

            TargetsManager = NewEntityManager<DebuggerClientTargetsManager>(Executor, Context);
            MeasureManager = NewEntityManager<DebuggerClientMeasureManager>(Executor, Context);
        }

        private T NewEntityManager<T>(DebuggerClientExecutor executor, SessionContext context) where T : DebuggerClientEntityManager
        {
            var manager = Activator.CreateInstance(typeof(T), new object[] { executor, context }) as T;
            manager.SubscribeSessionEvents(this);
            return manager;
        }

        public static DebuggerClientSession NewInstance(DebuggerClientExecutor executor, string infobaseAlias) =>
            new DebuggerClientSession(executor, infobaseAlias, Guid.NewGuid());

        public static DebuggerClientSession NewInstance(DebuggerClientExecutor executor, string infobaseAlias, Guid debugSession) =>
            new DebuggerClientSession(executor, infobaseAlias, debugSession);

        public bool IsAttached() => Attached;

        public IDebuggerClientTargets GetTargetsManager() => TargetsManager;

        public IDebuggerClientMeasure GetMeasureManager() => MeasureManager;

        public async Task<AttachDebugUIResult> AttachAsync(char[] Password, DebuggerOptions Options)
        {
            var requestParameters = new RequestParameters("attachDebugUI");

            var request = Context.NewSessionRequest<RDBGAttachDebugUIRequest>();

            //if (password.length > 0)
            //{
            //    var credentials = StringUtils.toByteArray(password);
            //    request.setCredentials(credentials);
            //}
            request.Options = Options;

            var response = await Executor.ExecuteAsync<RDBGAttachDebugUIResponse>(request, requestParameters);
            var result = response.Result;

            //Logger.LogDebug("Debug attach result is {result}", Result);

            lock (StateSync)
            {
                if (Disposed)
                {
                    throw new ObjectDisposedException(nameof(DebuggerClientSession));
                }

                Attached = result.Equals(AttachDebugUIResult.Registered);

                if (Attached)
                {
                    Stopping = false;
                    BackgroundPollError = null;
                    Interlocked.Exchange(ref PollTimeouts, 0);
                    StartTimer();
                }
            }

            CoverageTrace.Write($"session={Context.DebugSession} attach-ui={result}");
            return result;
        }

        public async Task<bool> DetachAsync()
        {
            var requestParameters = new RequestParameters("detachDebugUI");

            var request = Context.NewSessionRequest<RDBGDetachDebugUIRequest>();

            var finishedMeasurement = StopSession();
            await PingSemaphore.WaitAsync();
            try
            {
                var response = await Executor.ExecuteAsync<RDBGDetachDebugUIResponse>(request, requestParameters);
                var result = response.Result;

                //Logger.LogDebug("Debug detach result is {result}", Result);

                return result;
            }
            catch (OperationCanceledException) when (finishedMeasurement)
            {
                CoverageTrace.Write($"session={Context.DebugSession} detach-ui-timeout-after-measurement");
                return false;
            }
            finally
            {
                PingSemaphore.Release();
            }
        }

        public async Task PingAsync()
        {
            await PingSemaphore.WaitAsync();
            try
            {
                await InvokeByPingAsync(tolerateTimeout: false, CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                PingSemaphore.Release();
            }
        }

        public async Task<bool> PingAsync(TimeSpan timeSpan)
        {
            var result = await PingSemaphore.WaitAsync(timeSpan);
            if (result)
            {
                try
                {
                    await InvokeByPingAsync(tolerateTimeout: false, CancellationToken.None).ConfigureAwait(false);
                }
                finally
                {
                    PingSemaphore.Release();
                }
            }
            return result;
        }

        internal int PollTimeoutCount => Volatile.Read(ref PollTimeouts);

        internal void ResumeMeasurementPolling()
        {
            lock (StateSync)
            {
                if (Attached && !Stopping && !Disposed && !PollingEnabled)
                    StartTimer();
            }
        }

        internal async Task<T> CompleteMeasurementAsync<T>(Func<Func<CancellationToken, Task<bool>>, Task<T>> complete)
        {
            lock (StateSync)
                StopTimer();

            await PingSemaphore.WaitAsync().ConfigureAwait(false);
            try
            {
                var result = await complete(token => InvokeByPingAsync(tolerateTimeout: true, token)).ConfigureAwait(false);
                lock (StateSync)
                {
                    if (BackgroundPollError != null)
                    {
                        throw new InvalidOperationException(
                            "Coverage may be incomplete because a background debugger poll failed.",
                            BackgroundPollError);
                    }
                }

                return result;
            }
            finally
            {
                PingSemaphore.Release();
            }
        }

        private async Task<List<DBGUIExtCmdInfoBase>> PingInternalAsync(CancellationToken cancellationToken)
        {
            var requestParameters = new RequestParameters("pingDebugUIParams")
            {
                DebugID = Context.DebugSession
            };

            var request = Context.NewSessionRequest<RDBGPingDebugUIRequest>();

            var response = await Executor.ExecutePollAsync<RDBGPingDebugUIResponse>(request, requestParameters, cancellationToken).ConfigureAwait(false);
            var result = response.Result;

            //Logger.LogDebug("Ping result size is {size}", Result.Count);

            return result;
        }

        private async Task Loop()
        {
            var result = await PingSemaphore.WaitAsync(TimeSpan.FromMilliseconds(500));
            if (!result)
            {
                return;
            }

            try
            {
                if (Attached && PollingEnabled)
                {
                    try
                    {
                        await InvokeByPingAsync(tolerateTimeout: true, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception exception)
                    {
                        HandlePingTimerException(exception);
                    }
                }
            }
            finally
            {
                PingSemaphore.Release();
            }
        }

        private async void PingTimerCallback(object state)
        {
            try
            {
                await Loop();
            }
            catch (Exception exception)
            {
                HandlePingTimerException(exception);
            }
        }

        private void HandlePingTimerException(Exception exception)
        {
            lock (StateSync)
            {
                if (Stopping || Disposed)
                {
                    return;
                }

                // Keep polling on the next timer tick. The failed
                // request may already have consumed events, so invalidate the capture.
                BackgroundPollError ??= exception;
            }

            CoverageTrace.Write($"session={Context.DebugSession} background-poll-failed error={exception.GetType().Name}");
            Trace.TraceError("Background debugger ping failed: {0}", exception.GetType().Name);
        }

        private async Task<bool> InvokeByPingAsync(bool tolerateTimeout, CancellationToken cancellationToken)
        {
            List<DBGUIExtCmdInfoBase> commands;
            try
            {
                commands = await PingInternalAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (tolerateTimeout)
            {
                if (!cancellationToken.IsCancellationRequested)
                {
                    var count = Interlocked.Increment(ref PollTimeouts);
                    CoverageTrace.Write($"session={Context.DebugSession} poll-timeout count={count}");
                }

                return false;
            }
            foreach (var command in commands)
            {
                switch (command)
                {
                    case DBGUIExtCmdInfoStarted started:
                        CoverageTrace.Write($"session={Context.DebugSession} target-started id={started.TargetID?.ID} type={started.TargetID?.TargetType}");
                        await DispatchAsync(TargetStarted, handler => handler(this, started.TargetID)).ConfigureAwait(false);
                        break;

                    case DBGUIExtCmdInfoQuit quit:
                        CoverageTrace.Write($"session={Context.DebugSession} target-quit id={quit.TargetID?.ID} type={quit.TargetID?.TargetType}");
                        await DispatchAsync(TargetQuit, handler => handler(this, quit.TargetID)).ConfigureAwait(false);
                        break;

                    case DBGUIExtCmdInfoMeasure measure:
                        await DispatchAsync(MeasureProcessing, handler => handler(this, measure.Measure)).ConfigureAwait(false);
                        break;
                }
            }

            return true;
        }

        private static async Task DispatchAsync<THandler>(THandler handlers, Func<THandler, Task> invoke)
            where THandler : Delegate
        {
            if (handlers == null)
                return;

            foreach (THandler handler in handlers.GetInvocationList())
                await invoke(handler).ConfigureAwait(false);
        }

        private void StartTimer()
        {
            PollingEnabled = true;
            PingTimer.Change(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        }

        private void StopTimer()
        {
            PollingEnabled = false;
            PingTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }

        private bool StopSession()
        {
            lock (StateSync)
            {
                if (Disposed)
                {
                    throw new ObjectDisposedException(nameof(DebuggerClientSession));
                }

                var finishedMeasurement = Attached && !PollingEnabled;
                Stopping = true;
                Attached = false;
                StopTimer();
                return finishedMeasurement;
            }
        }

        public void Dispose()
        {
            lock (StateSync)
            {
                if (Disposed)
                {
                    return;
                }

                Disposed = true;
                Stopping = true;
                Attached = false;
                StopTimer();
                PingTimer.Dispose();
            }

            PingSemaphore.Dispose();
        }
    }
}

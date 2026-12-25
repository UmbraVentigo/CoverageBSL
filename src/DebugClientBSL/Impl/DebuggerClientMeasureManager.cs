using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using com.github.yukon39.DebugBSL.Client.Data;
using com.github.yukon39.DebugBSL.Client.Internal;
using com.github.yukon39.DebugBSL.debugger.debugMeasure;
using com.github.yukon39.DebugBSL.debugger.debugRDBGRequestResponse;

namespace com.github.yukon39.DebugBSL.Client.Impl
{
    public class DebuggerClientMeasureManager : DebuggerClientEntityManager, IDebuggerClientMeasure
    {
        private static readonly TimeSpan DrainInterval = TimeSpan.FromMilliseconds(250);
        private static readonly TimeSpan DrainQuietPeriod = TimeSpan.FromSeconds(1);
        private static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(150);

        private IDebuggerClientSession Session;
        private readonly SemaphoreSlim Lifecycle = new SemaphoreSlim(1, 1);
        private readonly List<PerformanceInfoMain> PerformanceInfo = new List<PerformanceInfoMain>();
        private Guid MeasureId = Guid.Empty;
        private int InitialPollTimeouts;

        public DebuggerClientMeasureManager(DebuggerClientExecutor executor, SessionContext context)
            : base(executor, context) { }

        public async Task StartMeasureModeAsync(Guid measureId)
        {
            if (measureId == Guid.Empty)
                throw new ArgumentException("A measurement ID is required.", nameof(measureId));

            await Lifecycle.WaitAsync().ConfigureAwait(false);
            try
            {
                if (MeasureId != Guid.Empty)
                    throw new InvalidOperationException("A coverage measurement is already active.");

                lock (PerformanceInfo)
                    PerformanceInfo.Clear();

                var debuggerSession = Session as DebuggerClientSession;
                InitialPollTimeouts = debuggerSession?.PollTimeoutCount ?? 0;
                await SetMeasureModeAsync(measureId).ConfigureAwait(false);
                MeasureId = measureId;
                debuggerSession?.ResumeMeasurementPolling();
                CoverageTrace.Write($"session={Context.DebugSession} measurement={measureId} started");
            }
            finally
            {
                Lifecycle.Release();
            }
        }

        public async Task<Guid> StartMeasureModeAsync()
        {
            var measureId = Guid.NewGuid();
            await StartMeasureModeAsync(measureId).ConfigureAwait(false);
            return measureId;
        }

        public async Task<List<PerformanceInfoMain>> StopMeasureModeAsync()
        {
            await Lifecycle.WaitAsync().ConfigureAwait(false);
            try
            {
                if (MeasureId == Guid.Empty)
                    throw new InvalidOperationException("There is no active coverage measurement.");

                if (Session is DebuggerClientSession debuggerSession)
                    return await debuggerSession.CompleteMeasurementAsync(FinishMeasurementAsync).ConfigureAwait(false);

                return await FinishMeasurementAsync(PollOtherSessionAsync).ConfigureAwait(false);
            }
            finally
            {
                Lifecycle.Release();
            }
        }

        private async Task<bool> PollOtherSessionAsync(CancellationToken cancellationToken)
        {
            try
            {
                await Session.PingAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
                return true;
            }
            catch (OperationCanceledException)
            {
                return false;
            }
        }

        private async Task<List<PerformanceInfoMain>> FinishMeasurementAsync(Func<CancellationToken, Task<bool>> ping)
        {
            var measureId = MeasureId;
            var stopAcknowledged = await TryStopMeasurementAsync(measureId).ConfigureAwait(false);
            MeasureId = Guid.Empty;
            CoverageTrace.Write($"session={Context.DebugSession} measurement={measureId} stop-acknowledged={stopAcknowledged} packets={PacketCount()}");

            var drained = await DrainPendingMeasurementsAsync(ping, measureId).ConfigureAwait(false);

            List<PerformanceInfoMain> result;
            lock (PerformanceInfo)
            {
                result = new List<PerformanceInfoMain>(PerformanceInfo);
                PerformanceInfo.Clear();
            }

            var missedPoll = Session is DebuggerClientSession session && session.PollTimeoutCount != InitialPollTimeouts;
            if (!stopAcknowledged || !drained || missedPoll)
                Console.WriteLine("CoverageBSL: The coverage report may be incomplete. Using the available measurements.");

            CoverageTrace.Write($"session={Context.DebugSession} measurement={measureId} received packets={result.Count}");
            return result;
        }

        private async Task<bool> TryStopMeasurementAsync(Guid measureId)
        {
            // Setting measure mode to zero is safe to repeat if the reply was lost.
            for (var attempt = 1; attempt <= 2; attempt++)
            {
                try
                {
                    await SetMeasureModeAsync(Guid.Empty).ConfigureAwait(false);
                    return true;
                }
                catch (OperationCanceledException)
                {
                    CoverageTrace.Write($"session={Context.DebugSession} measurement={measureId} stop-timeout attempt={attempt}");
                }
            }

            return false;
        }

        private async Task<bool> DrainPendingMeasurementsAsync(Func<CancellationToken, Task<bool>> ping, Guid measureId)
        {
            // The stop reply carries no completion marker. Keep polling until
            // there has been a quiet period, and bound the wait for busy sessions.
            using var deadline = new CancellationTokenSource(DrainTimeout);
            var elapsed = Stopwatch.StartNew();
            var quiet = Stopwatch.StartNew();
            var packets = PacketCount();
            var polls = 0;
            var quietPolls = 0;
            while (!deadline.IsCancellationRequested)
            {
                var pollSucceeded = await ping(deadline.Token).ConfigureAwait(false);
                polls++;
                var currentPackets = PacketCount();
                if (!pollSucceeded || currentPackets != packets)
                {
                    packets = currentPackets;
                    quiet.Restart();
                    quietPolls = 0;
                }
                else if (++quietPolls >= 2 && quiet.Elapsed >= DrainQuietPeriod)
                {
                    CoverageTrace.Write($"session={Context.DebugSession} measurement={measureId} queue-quiet polls={polls} packets={packets} elapsed-ms={elapsed.ElapsedMilliseconds}");
                    return true;
                }

                try
                {
                    await Task.Delay(DrainInterval, deadline.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }

            CoverageTrace.Write($"session={Context.DebugSession} measurement={measureId} queue-timeout polls={polls} packets={packets} elapsed-ms={elapsed.ElapsedMilliseconds}");
            return false;
        }

        private int PacketCount()
        {
            lock (PerformanceInfo)
                return PerformanceInfo.Count;
        }

        private async Task SetMeasureModeAsync(Guid measureModeSeanceID)
        {
            var requestParameters = new RequestParameters("setMeasureMode");
            var request = Context.NewSessionRequest<RDBGSetMeasureModeRequest>();
            request.MeasureModeSeanceID = measureModeSeanceID;
            await Executor.ExecuteAsync<RDBGEmptyResponse>(request, requestParameters).ConfigureAwait(false);
        }

        public override void SubscribeSessionEvents(IDebuggerClientSession session)
        {
            Session = session;
            Session.MeasureProcessing += MeasureProcessingHandler;
        }

        public Task MeasureProcessingHandler(IDebuggerClientSession sender, PerformanceInfoMain performanceInfo)
        {
            if (performanceInfo == null)
                throw new InvalidOperationException("The debugger returned an empty coverage measurement event.");

            if (CoverageTrace.Enabled)
            {
                var lines = performanceInfo.ModuleData.Sum(module => (long)module.LineInfo.Count);
                CoverageTrace.Write(
                    $"session={Context.DebugSession} packet-session={performanceInfo.SessionID} " +
                    $"target={performanceInfo.TargetID?.ID} type={performanceInfo.TargetID?.TargetType} " +
                    $"modules={performanceInfo.ModuleData.Count} lines={lines}");
            }

            lock (PerformanceInfo)
                PerformanceInfo.Add(performanceInfo);

            return Task.CompletedTask;
        }
    }
}

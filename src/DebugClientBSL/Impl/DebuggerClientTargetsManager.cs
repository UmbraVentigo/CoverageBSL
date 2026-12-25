using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using com.github.yukon39.DebugBSL.Client.Data;
using com.github.yukon39.DebugBSL.Client.Internal;
using com.github.yukon39.DebugBSL.debugger.debugAutoAttach;
using com.github.yukon39.DebugBSL.debugger.debugBaseData;
using com.github.yukon39.DebugBSL.debugger.debugRDBGRequestResponse;

namespace com.github.yukon39.DebugBSL.Client.Impl
{
    public class DebuggerClientTargetsManager : DebuggerClientEntityManager, IDebuggerClientTargets
    {
        public DebuggerClientTargetsManager(DebuggerClientExecutor executor, SessionContext context)
            : base(executor, context) { }

        public override void SubscribeSessionEvents(IDebuggerClientSession session)
        {
            session.TargetStarted += TargetStartedHandler;
            // TargetQuit means dbgs has already removed the target. An explicit
            // detach at this point can fail and interrupt the rest of the batch.
        }

        public async Task TargetStartedHandler(IDebuggerClientSession sender, DebugTargetId targetID) =>
            await AttachDebugTargetAsync(targetID.TargetIdLight);

        public async Task TargetQuitHandler(IDebuggerClientSession sender, DebugTargetId targetID) =>
            await DetachDebugTargetAsync(targetID.TargetIdLight);

        public async Task AttachDebugTargetAsync(DebugTargetIdLight target) =>
           await AttachDetachDebugTargetsAsync(new List<DebugTargetIdLight>() { target }, true);

        public async Task DetachDebugTargetAsync(DebugTargetIdLight target) =>
            await AttachDetachDebugTargetsAsync(new List<DebugTargetIdLight>() { target }, false);

        private async Task AttachDetachDebugTargetsAsync(List<DebugTargetIdLight> targets, bool Attach)
        {
            var requestParameters = new RequestParameters("attachDetachDbgTargets");

            var request = Context.NewSessionRequest<RDBGAttachDetachDebugTargetsRequest>();
            request.Attach = Attach;
            request.ID.AddRange(targets);

            var operation = Attach ? "attach" : "detach";
            var ids = CoverageTrace.Enabled ? string.Join(",", targets.ConvertAll(target => target.ID)) : null;
            CoverageTrace.Write($"session={Context.DebugSession} target-operation={operation} ids={ids} state=requested");
            try
            {
                await Executor.ExecuteAsync<RDBGEmptyResponse>(request, requestParameters).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                CoverageTrace.Write($"session={Context.DebugSession} target-operation={operation} ids={ids} state=failed error={exception.GetType().Name}");
                throw;
            }

            CoverageTrace.Write($"session={Context.DebugSession} target-operation={operation} ids={ids} state=confirmed");
        }

        public async Task InitSettingsAsync(HTTPServerInitialDebugSettingsData data)
        {
            var requestParameters = new RequestParameters("initSettings");

            var request = Context.NewSessionRequest<RDBGSetInitialDebugSettingsRequest>();
            request.Data = data;

            await Executor.ExecuteAsync<RDBGEmptyResponse>(request, requestParameters);

            //Logger.LogDebug("InitSettings successful");
        }

        public async Task SetAutoAttachSettingsAsync(DebugAutoAttachSettings autoAttachSettings)
        {
            var requestParameters = new RequestParameters("setAutoAttachSettings");

            var request = Context.NewSessionRequest<RDBGSetAutoAttachSettingsRequest>();
            request.AutoAttachSettings = autoAttachSettings;

            await Executor.ExecuteAsync<RDBGEmptyResponse>(request, requestParameters);

            //Logger.LogDebug("SetAutoAttachSettings successful");
        }

        public async Task<List<DbgTargetStateInfo>> AttachedTargetsStatesAsync(string areaName)
        {
            var requestParameters = new RequestParameters("getDbgAllTargetStates");

            var request = Context.NewSessionRequest<RDBGGetDbgAllTargetStatesRequest>();

            if (!string.IsNullOrEmpty(areaName))
            {
                request.DebugAreaName = areaName;
            }

            var response = await Executor.ExecuteAsync<RDBGGetDbgAllTargetStatesResponse>(request, requestParameters);
            var items = response.Item;

            return items;
        }
    }
}

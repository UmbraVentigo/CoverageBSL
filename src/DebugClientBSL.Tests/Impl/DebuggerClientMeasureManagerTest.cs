using com.github.yukon39.DebugBSL;
using com.github.yukon39.DebugBSL.Client.Data;
using com.github.yukon39.DebugBSL.Client.Impl;
using com.github.yukon39.DebugBSL.Client.Internal;
using com.github.yukon39.DebugBSL.Client.Tests;
using com.github.yukon39.DebugBSL.debugger.debugRDBGRequestResponse;
using com.github.yukon39.DebugBSL.debugger.debugBaseData;
using com.github.yukon39.DebugBSL.debugger.debugDBGUICommands;
using com.github.yukon39.DebugBSL.debugger.debugMeasure;
using NUnit.Framework;
using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace com.github.yukon39.DebugClientBSL.Impl.Tests
{
    class DebuggerClientMeasureManagerTest
    {
        [Test]
        public async Task TestStartMeasureModeAsync()
        {
            // given
            var response = new RDBGEmptyResponse();

            var messageHandler = new MockHttpMessageHandler();
            messageHandler.Enqueue(HttpStatusCode.OK, response);

            var manager = Create(messageHandler);

            // when
            var measureId = await manager.StartMeasureModeAsync();

            // then
            Assert.That(measureId, Is.InstanceOf<Guid>());
            Assert.That(measureId, Is.Not.EqualTo(Guid.Empty));

            var request = messageHandler.Dequeue();
            Assert.That(request.RequestUri.ToString(), Is.EqualTo("http://localhost/e1crdbg/rdbg?cmd=setMeasureMode"));
        }

        [Test]
        public async Task TestStartMeasureModeWitGuidAsync()
        {
            // given
            var response = new RDBGEmptyResponse();

            var messageHandler = new MockHttpMessageHandler();
            messageHandler.Enqueue(HttpStatusCode.OK, response);

            var manager = Create(messageHandler);
            var measureId = Guid.NewGuid();

            // when
            await manager.StartMeasureModeAsync(measureId);

            // then
            var request = messageHandler.Dequeue();
            Assert.That(request.RequestUri.ToString(), Is.EqualTo("http://localhost/e1crdbg/rdbg?cmd=setMeasureMode"));
        }

        [Test]
        public async Task TestStopCollectsServerPacketAfterEmptyReply()
        {
            var messageHandler = new MockHttpMessageHandler();
            messageHandler.Enqueue(HttpStatusCode.OK, new RDBGEmptyResponse());
            messageHandler.Enqueue(HttpStatusCode.OK, new RDBGEmptyResponse());
            messageHandler.Enqueue(HttpStatusCode.OK, new RDBGPingDebugUIResponse());

            var serverPacket = new RDBGPingDebugUIResponse();
            serverPacket.Result.Add(new DBGUIExtCmdInfoMeasure
            {
                Measure = new PerformanceInfoMain { TotalDurability = 42 }
            });
            messageHandler.Enqueue(HttpStatusCode.OK, serverPacket);
            QueueEmptyPolls(messageHandler);

            using var session = DebuggerClientSession.NewInstance(messageHandler.CreateExecutor(), "testAlias");
            var manager = session.GetMeasureManager();
            await manager.StartMeasureModeAsync();
            var packets = await manager.StopMeasureModeAsync();

            Assert.That(packets, Has.Count.EqualTo(1));
            Assert.That(packets[0].TotalDurability, Is.EqualTo(42));
        }

        [Test]
        public async Task TestStopKeepsPacketsAfterBackgroundPollTimeoutAndPausesPolling()
        {
            var messageHandler = new MockHttpMessageHandler();
            messageHandler.Enqueue(HttpStatusCode.OK, new RDBGAttachDebugUIResponse { Result = AttachDebugUIResult.Registered });
            messageHandler.Enqueue(HttpStatusCode.OK, new RDBGEmptyResponse());
            messageHandler.EnqueueCanceled();
            QueuePacket(messageHandler, 42);
            messageHandler.Enqueue(HttpStatusCode.OK, new RDBGEmptyResponse());
            QueueEmptyPolls(messageHandler);

            using var session = DebuggerClientSession.NewInstance(messageHandler.CreateExecutor(), "testAlias");
            await session.AttachAsync(Array.Empty<char>(), new DebuggerOptions());
            var manager = session.GetMeasureManager();
            await manager.StartMeasureModeAsync();

            Assert.That(await messageHandler.WaitForRequestCountAsync(4, TimeSpan.FromSeconds(8)), Is.True);
            var packets = await manager.StopMeasureModeAsync();

            Assert.That(packets, Has.Count.EqualTo(1));
            Assert.That(packets[0].TotalDurability, Is.EqualTo(42));
            Assert.That(session.IsAttached(), Is.True);
            var requestCountAfterStop = messageHandler.RequestCount;
            Assert.That(await messageHandler.WaitForRequestCountAsync(requestCountAfterStop + 1, TimeSpan.FromMilliseconds(1250)), Is.False);
        }

        [Test]
        public async Task TestStopRetriesTimeoutsAndCollectsRemainingPackets()
        {
            var messageHandler = new MockHttpMessageHandler();
            messageHandler.Enqueue(HttpStatusCode.OK, new RDBGEmptyResponse());
            messageHandler.EnqueueCanceled(); // The first stop command gets no reply.
            messageHandler.Enqueue(HttpStatusCode.OK, new RDBGEmptyResponse());
            messageHandler.EnqueueCanceled(); // The first poll after stop times out.
            QueuePacket(messageHandler, 43);
            QueueEmptyPolls(messageHandler);

            using var session = DebuggerClientSession.NewInstance(messageHandler.CreateExecutor(), "testAlias");
            var manager = session.GetMeasureManager();
            await manager.StartMeasureModeAsync();
            var packets = await manager.StopMeasureModeAsync();

            Assert.That(packets, Has.Count.EqualTo(1));
            Assert.That(packets[0].TotalDurability, Is.EqualTo(43));
            Assert.That(messageHandler.Dequeue().RequestUri.Query, Is.EqualTo("?cmd=setMeasureMode"));
            Assert.That(messageHandler.Dequeue().RequestUri.Query, Is.EqualTo("?cmd=setMeasureMode"));
            Assert.That(messageHandler.Dequeue().RequestUri.Query, Is.EqualTo("?cmd=setMeasureMode"));
        }

        [Test]
        public async Task TestDetachTimeoutDoesNotRejectFinishedMeasurement()
        {
            using var client = new HttpClient(new DetachTimeoutHandler());
            var executor = DebuggerClientExecutor.Create(new Uri("http://localhost"), client);
            using var session = DebuggerClientSession.NewInstance(executor, "testAlias");
            await session.AttachAsync(Array.Empty<char>(), new DebuggerOptions());
            var manager = session.GetMeasureManager();
            await manager.StartMeasureModeAsync();
            await manager.StopMeasureModeAsync();

            Assert.That(await session.DetachAsync(), Is.False);
        }

        private sealed class DetachTimeoutHandler : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                return request.RequestUri.Query switch
                {
                    "?cmd=attachDebugUI" => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(DebuggerXmlSerializer.Serialize(
                            new RDBGAttachDebugUIResponse { Result = AttachDebugUIResult.Registered }))
                    }),
                    "?cmd=detachDebugUI" => Task.FromCanceled<HttpResponseMessage>(new CancellationToken(true)),
                    _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent))
                };
            }
        }

        private static void QueuePacket(MockHttpMessageHandler handler, long totalDurability)
        {
            var reply = new RDBGPingDebugUIResponse();
            reply.Result.Add(new DBGUIExtCmdInfoMeasure
            {
                Measure = new PerformanceInfoMain { TotalDurability = totalDurability }
            });
            handler.Enqueue(HttpStatusCode.OK, reply);
        }

        private static void QueueEmptyPolls(MockHttpMessageHandler handler)
        {
            for (var index = 0; index < 12; index++)
                handler.Enqueue(HttpStatusCode.OK, new RDBGPingDebugUIResponse());
        }

        private static DebuggerClientMeasureManager Create(MockHttpMessageHandler messageHandler)
        {

            var executor = messageHandler.CreateExecutor();
            var context = SessionContext.NewInstance("testAlias");

            return new DebuggerClientMeasureManager(executor, context);
        }
    }
}

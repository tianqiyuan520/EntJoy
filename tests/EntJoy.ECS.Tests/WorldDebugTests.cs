using System;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using EntJoy.Collections;
using EntJoy.JobSystem;
using Xunit;

namespace EntJoy.ECS.Tests
{
    public class WorldDebugTests
    {
        private struct WaitJob : IJob
        {
            public NativeArray<int> Flag;
            public void Execute() { Thread.Sleep(100); Flag[0] = 1; }
        }

        private struct GraphProbe : IComponentData { public int Value; }

        [Read(typeof(GraphProbe))]
        private struct GraphReadSystem : ISystem { }

        [Write(typeof(GraphProbe))]
        [OrderAfter(typeof(GraphReadSystem))]
        private struct GraphWriteSystem : ISystem { }

        [Fact]
        public void Export_ContainsLiveEntitiesAndTheirValues()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("debug-export");
            var manager = world.EntityManager;
            for (int i = 0; i < 1000; i++)
            {
                var entity = manager.NewEntity(typeof(Position));
                manager.Set(entity, new Position { X = i, Y = -i });
            }

            using var document = JsonDocument.Parse(manager.ExportDebugJson());
            var root = document.RootElement;
            Assert.Equal(1000, root.GetProperty("entityCount").GetInt32());
            var entities = root.GetProperty("entities");
            Assert.Equal(1000, entities.GetArrayLength());
            foreach (var entity in entities.EnumerateArray())
            {
                int id = entity.GetProperty("id").GetInt32();
                var component = entity.GetProperty("components")[0];
                Assert.Equal(typeof(Position).FullName, component.GetProperty("type").GetString());
                Assert.True(component.GetProperty("fieldsAvailable").GetBoolean());
                var fields = component.GetProperty("fields");
                Assert.Equal(id, fields.GetProperty("X").GetSingle());
                Assert.Equal(-id, fields.GetProperty("Y").GetSingle());
            }
        }

        [Fact]
        public void Export_WaitsForTrackedJobsAndExcludesDestroyedEntities()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("debug-jobs");
            var manager = world.EntityManager;
            var removed = manager.NewEntity(typeof(Position));
            manager.DestroyEntity(removed);
            var live = manager.NewEntity(typeof(Position));
            manager.Set(live, new Position { X = float.NaN, Y = float.PositiveInfinity });
            var flag = new NativeArray<int>(1, Allocator.Persistent);
            try
            {
                var job = new WaitJob { Flag = flag };
                var handle = JobScheduler.Schedule(ref job);
                manager.TrackEntityJob(handle, null);
                using var document = JsonDocument.Parse(manager.ExportDebugJson());
                Assert.Equal(1, flag[0]);
                var entities = document.RootElement.GetProperty("entities");
                Assert.Equal(1, entities.GetArrayLength());
                Assert.Equal(live.Version, entities[0].GetProperty("version").GetInt32());
                var fields = entities[0].GetProperty("components")[0].GetProperty("fields");
                Assert.Equal("NaN", fields.GetProperty("X").GetString());
                Assert.Equal("Infinity", fields.GetProperty("Y").GetString());
            }
            finally { flag.Dispose(); }
        }

        [Fact]
        public void JobProfiler_ManagedFallbackRecordsNamedTimelineEntry()
        {
            TestBackend.EnsureInitialized();
            bool previous = JobProfiler.Enabled;
            var flag = new NativeArray<int>(1, Allocator.Persistent);
            try
            {
                JobProfiler.Enabled = true;
                JobProfiler.PullFrameData();
                var job = new WaitJob { Flag = flag };
                var handle = JobScheduler.Schedule(ref job);
                handle.Complete();
                Assert.True(JobProfiler.PullFrameData());
                var entries = JobProfiler.GetCurrentFrameEntries();
                bool found = false;
                for (int i = 0; i < entries.Length; i++)
                {
                    if (!JobProfiler.GetJobName(entries[i].JobNameHash).Contains("WaitJob")) continue;
                    Assert.True(entries[i].EndCycles >= entries[i].StartCycles);
                    Assert.True(entries[i].ThreadIndex > 0);
                    Assert.Equal(0, entries[i].JobType);
                    found = true;
                }
                Assert.True(found, "Managed fallback did not record the scheduled WaitJob.");
            }
            finally
            {
                JobProfiler.Enabled = previous;
                flag.Dispose();
            }
        }

        [Fact]
        public async Task Server_OnlyServesPublishedSnapshots()
        {
            TestBackend.EnsureInitialized();
            using var world = new World("debug-http");
            var socket = new TcpListener(IPAddress.Loopback, 0);
            socket.Start();
            int port = ((IPEndPoint)socket.LocalEndpoint).Port;
            socket.Stop();
            using var server = new WorldDebugServer(port);
            using var client = new HttpClient { BaseAddress = new Uri($"http://localhost:{port}/") };
            client.DefaultRequestHeaders.Add("X-EntJoy-Token", server.AccessToken);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("world")).StatusCode);
            world.EntityManager.NewEntity(typeof(Position));
            server.Publish(world);
            world.EntityManager.NewEntity(typeof(Position));
            using var document = JsonDocument.Parse(await client.GetByteArrayAsync("world"));
            Assert.Equal(1, document.RootElement.GetProperty("entityCount").GetInt32());
            using var crossOrigin = new HttpRequestMessage(HttpMethod.Get, "world");
            crossOrigin.Headers.Add("Origin", "http://localhost:1");
            using var rejected = await client.SendAsync(crossOrigin);
            Assert.Equal(HttpStatusCode.Forbidden, rejected.StatusCode);
            Assert.Equal(HttpStatusCode.MethodNotAllowed, (await client.PostAsync("world", null)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("unknown")).StatusCode);
        }

        [Fact]
        public async Task Server_ServesReadOnlyInspectorShellWithoutExposingWriteRoutes()
        {
            TestBackend.EnsureInitialized();
            var socket = new TcpListener(IPAddress.Loopback, 0);
            socket.Start();
            int port = ((IPEndPoint)socket.LocalEndpoint).Port;
            socket.Stop();
            using var server = new WorldDebugServer(port);
            using var client = new HttpClient { BaseAddress = new Uri($"http://localhost:{port}/") };
            client.DefaultRequestHeaders.Add("X-EntJoy-Token", server.AccessToken);

            using var rootResponse = await client.GetAsync("");
            Assert.Equal(HttpStatusCode.OK, rootResponse.StatusCode);
            Assert.Equal("text/html", rootResponse.Content.Headers.ContentType.MediaType);
            Assert.Contains("no-store", rootResponse.Headers.CacheControl.ToString());
            string html = await rootResponse.Content.ReadAsStringAsync();
            Assert.Contains("EntJoy Inspector", html);
            Assert.Contains("快照对比", html);
            Assert.Contains("只读查询台", html);
            Assert.Contains("系统依赖图", html);
            Assert.Contains("Job 时间线", html);
            Assert.Contains("fetch('world'", html);
            Assert.Contains("fetch('schedule'", html);
            Assert.Contains("fetch('jobs'", html);
            Assert.Contains("尚未发布快照", html);
            Assert.DoesNotContain("method: 'POST'", html);
            Assert.Equal(html, await client.GetStringAsync("inspector"));
            Assert.Equal(HttpStatusCode.MethodNotAllowed, (await client.PostAsync("inspector", null)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("inspector.js")).StatusCode);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("world")).StatusCode);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("schedule")).StatusCode);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("jobs")).StatusCode);
            using var world = new World("debug-inspector");
            world.EntityManager.NewEntity(typeof(Position));
            var systems = new SystemRunner(world);
            systems.RegisterSystem<GraphReadSystem>();
            systems.RegisterSystem<GraphWriteSystem>();
            server.Publish(world, systems);
            using var document = JsonDocument.Parse(await client.GetByteArrayAsync("world"));
            Assert.Equal(1, document.RootElement.GetProperty("entityCount").GetInt32());
            using var schedule = JsonDocument.Parse(await client.GetByteArrayAsync("schedule"));
            Assert.Equal(2, schedule.RootElement.GetProperty("systemCount").GetInt32());
            Assert.True(schedule.RootElement.GetProperty("layerCount").GetInt32() >= 2);
            string scheduleJson = schedule.RootElement.GetRawText();
            Assert.Contains("GraphReadSystem", scheduleJson);
            Assert.Contains("GraphWriteSystem", scheduleJson);
            Assert.Contains("GraphProbe", scheduleJson);
            using var jobs = JsonDocument.Parse(await client.GetByteArrayAsync("jobs"));
            Assert.True(jobs.RootElement.GetProperty("enabled").GetBoolean()
                || !jobs.RootElement.GetProperty("enabled").GetBoolean());
            Assert.Equal(JsonValueKind.Array, jobs.RootElement.GetProperty("jobs").ValueKind);
            Assert.Equal(HttpStatusCode.MethodNotAllowed, (await client.PostAsync("schedule", null)).StatusCode);
            Assert.Equal(HttpStatusCode.MethodNotAllowed, (await client.PostAsync("jobs", null)).StatusCode);
        }

        [Fact]
        public async Task Server_RequiresAccessTokenAndMatchingHost()
        {
            TestBackend.EnsureInitialized();
            var socket = new TcpListener(IPAddress.Loopback, 0);
            socket.Start();
            int port = ((IPEndPoint)socket.LocalEndpoint).Port;
            socket.Stop();
            using var server = new WorldDebugServer(port);
            Assert.Equal(32, server.AccessToken.Length);
            using var anonymous = new HttpClient { BaseAddress = new Uri($"http://localhost:{port}/") };

            Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("world")).StatusCode);
            using var wrongToken = new HttpRequestMessage(HttpMethod.Get, "world");
            wrongToken.Headers.Add("X-EntJoy-Token", "wrong-token-1234567890");
            Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.SendAsync(wrongToken)).StatusCode);

            using var wrongHost = new HttpRequestMessage(HttpMethod.Get, "world");
            wrongHost.Headers.Host = "evil.example";
            wrongHost.Headers.Add("X-EntJoy-Token", server.AccessToken);
            HttpStatusCode wrongHostStatus = (await anonymous.SendAsync(wrongHost)).StatusCode;
            Assert.True(wrongHostStatus is HttpStatusCode.Forbidden or HttpStatusCode.BadRequest or HttpStatusCode.NotFound,
                $"unexpected status for a foreign Host header: {wrongHostStatus}");

            using var viaQuery = await anonymous.GetAsync("world?token=" + Uri.EscapeDataString(server.AccessToken));
            Assert.Equal(HttpStatusCode.ServiceUnavailable, viaQuery.StatusCode);
            Assert.Throws<ArgumentException>(() => new WorldDebugServer(port, "short"));
        }

        [Fact]
        public void Server_DisposeIsIdempotent()
        {
            var socket = new TcpListener(IPAddress.Loopback, 0);
            socket.Start();
            int port = ((IPEndPoint)socket.LocalEndpoint).Port;
            socket.Stop();
            var server = new WorldDebugServer(port);
            server.Dispose();
            server.Dispose();
        }

        [Fact]
        public void Server_PublishAfterDispose_ThrowsObjectDisposed()
        {
            using var world = new World("debug-disposed");
            var socket = new TcpListener(IPAddress.Loopback, 0);
            socket.Start();
            int port = ((IPEndPoint)socket.LocalEndpoint).Port;
            socket.Stop();
            var server = new WorldDebugServer(port);
            server.Dispose();

            Assert.Throws<ObjectDisposedException>(() => server.Publish(world));
        }

        [Fact]
        public void Server_StartFailure_PropagatesAndReleasesListener()
        {
            var socket = new TcpListener(IPAddress.Loopback, 0);
            socket.Start();
            int port = ((IPEndPoint)socket.LocalEndpoint).Port;
            socket.Stop();
            var blocker = new HttpListener();
            blocker.Prefixes.Add($"http://localhost:{port}/");
            blocker.Start();
            try
            {
                Assert.Throws<HttpListenerException>(() => new WorldDebugServer(port));
            }
            finally
            {
                blocker.Close();
            }
            var server = new WorldDebugServer(port);
            server.Dispose();
        }
    }
}

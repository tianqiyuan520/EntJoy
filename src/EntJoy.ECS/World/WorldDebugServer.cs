using System;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using EntJoy.JobSystem;

namespace EntJoy.ECS
{
    /// <summary>只在宿主显式启动时监听本机，返回宿主发布的只读快照。</summary>
    public sealed class WorldDebugServer : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly Task _worker;
        private readonly CancellationTokenSource _shutdown = new();
        private readonly string _origin;
        private readonly string _token;
        private readonly byte[] _tokenBytes;
        private int _disposed;
        private byte[] _snapshot;
        private byte[] _schedule;
        private byte[] _jobs;

        public WorldDebugServer(int port, string accessToken = null)
        {
            if (port < 1 || port > 65535) throw new ArgumentOutOfRangeException(nameof(port));
            if (accessToken == null)
                accessToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
            else if (accessToken.Length < 16 || string.IsNullOrWhiteSpace(accessToken))
                throw new ArgumentException("Access token must contain at least 16 non-whitespace characters.", nameof(accessToken));
            _token = accessToken;
            _tokenBytes = Encoding.UTF8.GetBytes(accessToken);
            _origin = $"http://localhost:{port}";
            try
            {
                _listener.Prefixes.Add(_origin + "/");
                _listener.Start();
            }
            catch
            {
                _listener.Close();
                _shutdown.Dispose();
                throw;
            }
            _worker = Task.Run(ServeAsync);
        }

        /// <summary>访问本机调试面时必须提供的令牌；通过 <c>X-EntJoy-Token</c> 头或 <c>?token=</c> 传递。</summary>
        public string AccessToken => _token;

        private bool IsAuthorized(HttpListenerRequest request)
        {
            string candidate = request.Headers["X-EntJoy-Token"];
            if (string.IsNullOrEmpty(candidate)) candidate = request.QueryString["token"];
            if (string.IsNullOrEmpty(candidate)) return false;
            byte[] candidateBytes = Encoding.UTF8.GetBytes(candidate);
            return candidateBytes.Length == _tokenBytes.Length
                && CryptographicOperations.FixedTimeEquals(candidateBytes, _tokenBytes);
        }

        /// <summary>由 World 宿主线程在安全点调用；快照发布后才可通过 HTTP 读取。</summary>
        public void Publish(World world, SystemRunner systems = null)
        {
            if (world == null) throw new ArgumentNullException(nameof(world));
            if (Volatile.Read(ref _disposed) != 0)
                throw new ObjectDisposedException(nameof(WorldDebugServer));
            byte[] worldJson = world.EntityManager.ExportDebugJson();
            byte[] scheduleJson = systems == null
                ? WorldInspectorDiagnostics.EmptySchedule
                : WorldInspectorDiagnostics.BuildSchedule(systems.InspectorLayers());
            JobProfiler.PullFrameData();
            byte[] jobsJson = WorldInspectorDiagnostics.BuildTimeline(JobProfiler.GetCurrentFrameEntries());
            Volatile.Write(ref _schedule, scheduleJson);
            Volatile.Write(ref _jobs, jobsJson);
            Volatile.Write(ref _snapshot, worldJson);
        }

        private async Task ServeAsync()
        {
            CancellationToken shutdown = _shutdown.Token;
            while (Volatile.Read(ref _disposed) == 0)
            {
                HttpListenerContext context;
                // 关闭时 Close() 会中断挂起的 accept；_disposed 是唯一的关闭状态，
                // 因此这条路径命中过滤器而不是冒泡。
                try { context = await _listener.GetContextAsync().ConfigureAwait(false); }
                catch (Exception) when (Volatile.Read(ref _disposed) != 0) { return; }
                try
                {
                    var response = context.Response;
                    string origin = context.Request.Headers["Origin"];
                    response.Headers["Cross-Origin-Resource-Policy"] = "same-origin";
                    response.Headers["X-Content-Type-Options"] = "nosniff";
                    response.Headers["Cache-Control"] = "no-store";
                    bool hostMatches = string.Equals(context.Request.Headers["Host"], $"localhost:{context.Request.Url.Port}",
                        StringComparison.OrdinalIgnoreCase);
                    if (!context.Request.IsLocal || !hostMatches
                        || (origin != null && !string.Equals(origin, _origin, StringComparison.OrdinalIgnoreCase)))
                        response.StatusCode = 403;
                    else if (!IsAuthorized(context.Request)) response.StatusCode = 401;
                    else if (context.Request.HttpMethod != "GET") response.StatusCode = 405;
                    else if (context.Request.Url.AbsolutePath is "/" or "/inspector")
                    {
                        response.ContentType = "text/html; charset=utf-8";
                        response.ContentLength64 = WorldInspectorPage.Html.Length;
                        await response.OutputStream.WriteAsync(WorldInspectorPage.Html, 0, WorldInspectorPage.Html.Length, shutdown).ConfigureAwait(false);
                    }
                    else if (context.Request.Url.AbsolutePath is "/schedule" or "/jobs")
                    {
                        byte[] data = Volatile.Read(ref (context.Request.Url.AbsolutePath == "/schedule" ? ref _schedule : ref _jobs));
                        if (data == null) response.StatusCode = 503;
                        else
                        {
                            response.ContentType = "application/json; charset=utf-8";
                            response.ContentLength64 = data.Length;
                            await response.OutputStream.WriteAsync(data, 0, data.Length, shutdown).ConfigureAwait(false);
                        }
                    }
                    else if (context.Request.Url.AbsolutePath != "/world") response.StatusCode = 404;
                    else
                    {
                        byte[] snapshot = Volatile.Read(ref _snapshot);
                        if (snapshot == null) response.StatusCode = 503;
                        else
                        {
                            response.ContentType = "application/json; charset=utf-8";
                            response.ContentLength64 = snapshot.Length;
                            await response.OutputStream.WriteAsync(snapshot, 0, snapshot.Length, shutdown).ConfigureAwait(false);
                        }
                    }
                    response.Close();
                }
                catch (OperationCanceledException) when (Volatile.Read(ref _disposed) != 0) { context.Response.Abort(); return; }
                catch (HttpListenerException) { context.Response.Abort(); }
                catch (System.IO.IOException) { context.Response.Abort(); }
                catch (ObjectDisposedException) { }
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _shutdown.Cancel();
            _listener.Close();
            _worker.GetAwaiter().GetResult();
            _shutdown.Dispose();
        }
    }
}

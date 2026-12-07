using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

namespace EntJoy.ECS
{
    /// <summary>只在宿主显式启动时监听本机，返回宿主发布的只读快照。</summary>
    public sealed class WorldDebugServer : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly Task _worker;
        private readonly CancellationTokenSource _shutdown = new();
        private readonly string _origin;
        private int _disposed;
        private byte[] _snapshot;

        public WorldDebugServer(int port)
        {
            if (port < 1 || port > 65535) throw new ArgumentOutOfRangeException(nameof(port));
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

        /// <summary>由 World 宿主线程在安全点调用；快照发布后才可通过 HTTP 读取。</summary>
        public void Publish(World world)
        {
            if (world == null) throw new ArgumentNullException(nameof(world));
            if (Volatile.Read(ref _disposed) != 0)
                throw new ObjectDisposedException(nameof(WorldDebugServer));
            Volatile.Write(ref _snapshot, world.EntityManager.ExportDebugJson());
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
                    if (!context.Request.IsLocal || (origin != null && !string.Equals(origin, _origin, StringComparison.OrdinalIgnoreCase)))
                        response.StatusCode = 403;
                    else if (context.Request.HttpMethod != "GET") response.StatusCode = 405;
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
